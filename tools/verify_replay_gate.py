"""Pure Python 3.12 stdlib offline replay and golden parity CI gate for HAA-engine.

Verifies fail-closed:
1. tests/golden/manifest.json schema, commit SHA format, and SHA-256 digests.
2. Every registered native handler in src/Haa.Engine.NativeAgent/ has an active
   golden fixture entry in tests/golden/manifest.json.
3. tests/golden/support_rules_golden.json (rule_bc.v1.golden).
4. tests/golden/support_replay_v1.json (support_replay.v1) across scoring,
   filtering, OCR fallback, and multi-step action trace episodes.
5. All active Wave 1 action golden fixtures (Counter, Debug, DungeonFail,
   InfoShareAction, MissionLogic, ResourceRecord).
6. Optional fail-closed cross-check against a local HAA-wt-exp-lite checkout
   configured via HAA_LEGACY_REPO_DIR / --legacy-repo (required when
   HAA_STRICT_LEGACY=1 or --strict-legacy is enabled).
"""

from __future__ import annotations

import argparse
import ast
from dataclasses import dataclass, field
from datetime import datetime, timezone
import difflib
import hashlib
import importlib.util
import json
import math
import operator
import os
from pathlib import Path
import re
import re._parser as _re_parser
import sys
from typing import Any
import unicodedata

MANIFEST_SCHEMA = "golden_manifest.v1"
SUPPORT_RULES_SCHEMA = "rule_bc.v1.golden"
SUPPORT_REPLAY_SCHEMA = "support_replay.v1"
SUPPORT_REPLAY_JSONL_SCHEMA = "support_replay_dump.v1.jsonl"
WAVE1_ACTION_SCHEMA = "wave1_action_golden.v1"
WAVE2_ACTION_SCHEMA = "wave2_action_golden.v1"
WAVE2B_RECOGNIZER_SCHEMA = "wave2b_recognizer_golden.v1"
WAVE2_VALID_FRAMES = frozenset({"small", "homepage_yellow", "blank_720p"})

SANITIZED_JSONL_CARD_FIELDS = frozenset(
    {
        "character_id",
        "ar_id",
        "element",
        "Level",
        "HP",
        "ATK",
        "S.A.Lv",
        "Skill",
        "AR_Lv",
        "is_friend",
        "page_index",
        "slot_index",
    }
)
REQUIRED_REPLAY_CATEGORIES = frozenset({"scoring", "filtering", "ocr_fallback", "action_trace"})
_COMMIT_SHA_RE = re.compile(r"^[0-9a-f]{40}$")
_SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
_DECORATOR_RE = re.compile(r"""@AgentServer\.custom_(?:action|recognition)\(\s*["']([^"']+)["']\s*\)""")
_HANDLER_NAME_CONST_RE = re.compile(r'public\s+const\s+string\s+HandlerName\s*=\s*"([^"]+)"\s*;')
_CLASS_DEF_RE = re.compile(r'\bclass\s+([A-Za-z_][A-Za-z0-9_]*)\b')
_REG_HANDLER_REF_RE = re.compile(r'\b([A-Za-z_][A-Za-z0-9_]*)\.HandlerName\b')
_DESCRIPTOR_LITERAL_RE = re.compile(r'\bnew(?:\s+NativeHandlerDescriptor)?\s*\(\s*"([^"]+)"\s*,\s*NativeHandlerKind\.(?:Action|Recognizer)')

MAX_EXPRESSION_LENGTH = 4096
MAX_RECURSION_DEPTH = 64
MAX_REGEX_PATTERN_LENGTH = 128

_VAR_ALIASES: dict[str, str] = {
    "hp": "HP",
    "atk": "ATK",
    "lv": "Level",
    "level": "Level",
    "skl": "Skill",
    "skill": "Skill",
    "sa": "S.A.Lv",
    "sal": "S.A.Lv",
    "salv": "S.A.Lv",
    "sa_lv": "S.A.Lv",
    "s_a_lv": "S.A.Lv",
    "arlv": "AR_Lv",
    "ar_lv": "AR_Lv",
    "slv": "SLevel",
    "slevel": "SLevel",
    "sskl": "SSkill",
    "sskill": "SSkill",
    "shp": "SHP",
    "satk": "SATK",
    "frd": "is_friend",
    "friend": "is_friend",
    "isfriend": "is_friend",
    "is_friend": "is_friend",
}

_STR_VARS: dict[str, str] = {
    "char": "character",
    "character": "character",
    "ar": "ar",
    "areff": "ar_effect",
    "elem": "element",
    "element": "element",
}

_SCORE_WS_RE = re.compile(r"\s+")
_SCORE_TRAILING_COMMA_RE = re.compile(r",\s*\)")
_SCORE_SCI_NOTATION_RE = re.compile(r"\b\d+(?:\.\d*)?[eE][+-]?\d+")
_PURE_INT_RE = re.compile(r"^\d+$")
_AP_PAIR_RE = re.compile(r"^(\d+)\s*/\s*(\d+)$")
_ANY_DIGITS_RE = re.compile(r"\d+")


def is_truthy_env(name: str) -> bool:
    raw = os.environ.get(name, "").strip().lower()
    return raw in {"1", "true", "yes", "on"}


def sha256_file(path: Path) -> str:
    raw = path.read_bytes().replace(b"\r\n", b"\n")
    h = hashlib.sha256()
    h.update(raw)
    return h.hexdigest()


def _to_number(value: Any, default: float = 0.0) -> float:
    if value is None or value == "" or value is False:
        return default
    if value is True:
        return 1.0
    if isinstance(value, (int, float)):
        return float(value)
    try:
        return float(str(value).strip())
    except (TypeError, ValueError):
        return default


def _safe_div(a: float, b: float) -> float:
    if b == 0.0:
        raise ValueError("Division by zero")
    return a / b


def _safe_mod(a: float, b: float) -> float:
    if b == 0.0:
        raise ValueError("Modulo by zero")
    res = a % b
    return 0.0 if res == 0.0 else res


_BIN_OPS = {
    ast.Add: operator.add,
    ast.Sub: operator.sub,
    ast.Mult: operator.mul,
    ast.Div: _safe_div,
    ast.Mod: _safe_mod,
}


def ref_eval_score(expression: str, candidate: dict[str, Any]) -> float:
    expr = str(expression or "").strip()
    if not expr:
        raise ValueError("Empty formula")
    if len(expr) > MAX_EXPRESSION_LENGTH:
        raise ValueError("Too long")
    normalized = _SCORE_WS_RE.sub(" ", expr)
    paren_depth = 0
    for ch in normalized:
        if ch == "(":
            paren_depth += 1
            if 1 + paren_depth > MAX_RECURSION_DEPTH:
                raise ValueError("Max depth exceeded")
        elif ch == ")":
            paren_depth = max(0, paren_depth - 1)
    if _SCORE_TRAILING_COMMA_RE.search(normalized):
        raise ValueError("Trailing comma")
    if _SCORE_SCI_NOTATION_RE.search(normalized):
        raise ValueError("Scientific notation forbidden")
    tree = ast.parse(normalized, mode="eval")

    def _eval(node: ast.AST, depth: int = 0) -> float:
        if depth > MAX_RECURSION_DEPTH:
            raise ValueError("Max depth exceeded")
        if isinstance(node, ast.Expression):
            return _eval(node.body, depth + 1)
        if isinstance(node, ast.Constant):
            if isinstance(node.value, (int, float)) and not isinstance(node.value, bool):
                return float(node.value)
            raise ValueError("Numeric constants only")
        if isinstance(node, ast.Name):
            canonical = _VAR_ALIASES.get(node.id.lower())
            if canonical is None:
                raise ValueError(f"Unknown var: {node.id}")
            if canonical == "is_friend":
                return 1.0 if candidate.get("is_friend") else 0.0
            val = _to_number(candidate.get(canonical))
            if val == 0.0 and canonical in ("ATK", "HP", "Level", "Skill"):
                val = _to_number(candidate.get("S" + canonical))
            return val
        if isinstance(node, ast.UnaryOp):
            cur: ast.AST = node
            ud = depth
            neg = False
            while isinstance(cur, ast.UnaryOp):
                if type(cur.op) not in (ast.UAdd, ast.USub):
                    raise ValueError("Unsupported unary op")
                ud += 1
                if ud > MAX_RECURSION_DEPTH:
                    raise ValueError("Max depth exceeded")
                if isinstance(cur.op, ast.USub):
                    neg = not neg
                cur = cur.operand
            val = _eval(cur, ud)
            return float(-val if neg else val)
        if isinstance(node, ast.BinOp):
            fn = _BIN_OPS.get(type(node.op))
            if fn is None:
                raise ValueError("Unsupported binary op")
            return float(fn(_eval(node.left, depth + 1), _eval(node.right, depth + 1)))
        if isinstance(node, ast.Call):
            if not isinstance(node.func, ast.Name) or node.keywords:
                raise ValueError("Unsupported call")
            fn_name = node.func.id.lower()
            args = [_eval(a, depth + 1) for a in node.args]
            if fn_name == "min" and len(args) >= 2:
                return float(min(args))
            if fn_name == "max" and len(args) >= 2:
                return float(max(args))
            if fn_name == "abs" and len(args) == 1:
                return float(abs(args[0]))
            raise ValueError(f"Invalid call {fn_name}")
        raise ValueError(f"Unsupported node {type(node).__name__}")

    result = _eval(tree)
    if not math.isfinite(result):
        raise ValueError("Non-finite result")
    return 0.0 if result == 0.0 else float(result)


_RE_REPEAT_OPS = frozenset(
    op
    for op in (
        getattr(_re_parser, "MAX_REPEAT", None),
        getattr(_re_parser, "MIN_REPEAT", None),
        getattr(_re_parser, "POSSESSIVE_REPEAT", None),
    )
    if op is not None
)
_RE_UNSAFE_OPS = frozenset(
    op
    for op in (
        getattr(_re_parser, "GROUPREF", None),
        getattr(_re_parser, "GROUPREF_EXISTS", None),
        getattr(_re_parser, "GROUPREF_IGNORE", None),
        getattr(_re_parser, "GROUPREF_LOC_IGNORE", None),
        getattr(_re_parser, "GROUPREF_UNI_IGNORE", None),
        getattr(_re_parser, "ASSERT", None),
        getattr(_re_parser, "ASSERT_NOT", None),
        getattr(_re_parser, "ATOMIC_GROUP", None),
    )
    if op is not None
)


def _walk_regex(nodes: Any, in_repeat: bool = False) -> None:
    for op, av in nodes:
        if op in _RE_UNSAFE_OPS:
            raise ValueError("Unsafe regex op")
        if op in _RE_REPEAT_OPS:
            min_c, max_c, sub = av
            is_rep = max_c == _re_parser.MAXREPEAT or max_c > 1
            is_var = is_rep or min_c != max_c
            if in_repeat and is_var:
                raise ValueError("Nested quantifier")
            _walk_regex(sub, in_repeat=in_repeat or is_rep)
        elif op == getattr(_re_parser, "SUBPATTERN", None):
            _walk_regex(av[3], in_repeat=in_repeat)
        elif op == getattr(_re_parser, "BRANCH", None):
            if in_repeat:
                raise ValueError("Alternation inside repeat")
            for br in av[1]:
                _walk_regex(br, in_repeat=in_repeat)


def _compile_safe_regex(pattern: str) -> re.Pattern[str]:
    if len(pattern) > MAX_REGEX_PATTERN_LENGTH:
        raise ValueError("Regex too long")
    parsed = _re_parser.parse(pattern, re.IGNORECASE)
    _walk_regex(parsed)
    return re.compile(pattern, re.IGNORECASE)


def _tokenize_filter(expr: str) -> list[tuple[str, str]]:
    if len(expr) > MAX_EXPRESSION_LENGTH:
        raise ValueError("Too long")
    tokens: list[tuple[str, str]] = []
    i = 0
    n = len(expr)
    while i < n:
        ch = expr[i]
        if ch.isspace():
            i += 1
            continue
        if ch == "(":
            tokens.append(("LPAREN", "("))
            i += 1
            continue
        if ch == ")":
            tokens.append(("RPAREN", ")"))
            i += 1
            continue
        if ch == "&":
            i += 2 if i + 1 < n and expr[i + 1] == "&" else 1
            tokens.append(("AND", "&&"))
            continue
        if ch == "|":
            i += 2 if i + 1 < n and expr[i + 1] == "|" else 1
            tokens.append(("OR", "||"))
            continue
        if ch == "!":
            if i + 1 < n and expr[i + 1] == "=":
                tokens.append(("OP", "!="))
                i += 2
            elif i + 1 < n and expr[i + 1] == "~":
                tokens.append(("OP", "!~"))
                i += 2
            else:
                tokens.append(("NOT", "!"))
                i += 1
            continue
        if ch == "~":
            if i + 1 < n and expr[i + 1] == "=":
                tokens.append(("OP", "~="))
                i += 2
                continue
            raise ValueError("Bad regex op")
        if ch in (">", "<", "="):
            if i + 1 < n and expr[i + 1] == "=":
                tokens.append(("OP", expr[i : i + 2]))
                i += 2
            elif ch == "=":
                tokens.append(("OP", "=="))
                i += 1
            else:
                tokens.append(("OP", ch))
                i += 1
            continue
        if ch in ('"', "'"):
            q = ch
            i += 1
            buf: list[str] = []
            closed = False
            while i < n:
                if expr[i] == "\\" and i + 1 < n:
                    buf.append(expr[i + 1])
                    i += 2
                    continue
                if expr[i] == q:
                    closed = True
                    i += 1
                    break
                buf.append(expr[i])
                i += 1
            if not closed:
                raise ValueError("Unclosed string")
            tokens.append(("STRING", "".join(buf)))
            continue
        if ch.isdigit():
            start = i
            has_dot = False
            while i < n and (expr[i].isdigit() or (expr[i] == "." and not has_dot)):
                if expr[i] == ".":
                    has_dot = True
                i += 1
            tokens.append(("NUMBER", expr[start:i]))
            continue
        if ch.isalpha() or ch == "_":
            start = i
            while i < n and (expr[i].isalnum() or expr[i] == "_"):
                i += 1
            if i < n and expr[i] == ".":
                raise ValueError("Dotted identifier forbidden")
            word = expr[start:i]
            low = word.lower()
            if low == "and":
                tokens.append(("AND", word))
            elif low == "or":
                tokens.append(("OR", word))
            elif low == "not":
                tokens.append(("NOT", word))
            else:
                tokens.append(("IDENT", word))
            continue
        raise ValueError(f"Unexpected char {ch!r}")
    tokens.append(("EOF", ""))
    return tokens


def _candidate_strs(fld: str, cand: dict[str, Any], ar_data: dict[str, Any]) -> list[str]:
    if fld == "character":
        c = str(cand.get("character_name") or "").strip().lower()
        return [c] if c else [""]
    if fld == "ar":
        names: list[str] = []
        ar_info = cand.get("AR")
        if isinstance(ar_info, dict):
            if ar_info.get("matched") and ar_info.get("name"):
                names.append(str(ar_info["name"]))
            for n in ar_info.get("matched_names") or []:
                if str(n) not in names:
                    names.append(str(n))
        return names or [""]
    if fld == "ar_effect":
        effs: list[str] = []
        for aid in _candidate_strs("ar", cand, ar_data):
            if not aid:
                continue
            em = (ar_data.get(aid) or {}).get("effect") or {}
            for k in em:
                sk = str(k).strip().lower()
                if sk and sk not in effs:
                    effs.append(sk)
        return effs or [""]
    if fld == "element":
        e = str(cand.get("element") or "").strip().lower()
        return ["default" if e == "god" else e]
    return [""]


def ref_eval_filter(expression: str, candidate: dict[str, Any], ar_data: dict[str, Any]) -> bool:
    expr = str(expression or "").strip()
    if not expr:
        return True
    tokens = _tokenize_filter(expr)
    pos = 0

    def cur() -> tuple[str, str]:
        return tokens[pos]

    def adv() -> tuple[str, str]:
        nonlocal pos
        t = tokens[pos]
        pos += 1
        return t

    def p_or() -> bool:
        val = p_and()
        while cur()[0] == "OR":
            adv()
            rhs = p_and()
            val = val or rhs
        return val

    def p_and() -> bool:
        val = p_not()
        while cur()[0] == "AND":
            adv()
            rhs = p_not()
            val = val and rhs
        return val

    def p_not() -> bool:
        neg = False
        while cur()[0] == "NOT":
            adv()
            neg = not neg
        val = p_primary()
        return (not val) if neg else val

    def p_primary() -> bool:
        if cur()[0] == "LPAREN":
            adv()
            val = p_or()
            if cur()[0] != "RPAREN":
                raise ValueError("Missing )")
            adv()
            return val
        if cur()[0] != "IDENT":
            raise ValueError("Expected ident")
        ident = adv()[1]
        low = ident.lower()
        if low in _STR_VARS:
            fld = _STR_VARS[low]
            if cur()[0] != "OP":
                raise ValueError("Missing op")
            op = adv()[1]
            if op not in ("~=", "!~", "==", "!="):
                raise ValueError("Invalid op")
            if cur()[0] not in ("STRING", "IDENT"):
                raise ValueError("Missing value")
            pat = adv()[1]
            vals = _candidate_strs(fld, candidate, ar_data)
            if op in ("~=", "!~"):
                rx = _compile_safe_regex(pat)
                hit = any(bool(rx.search(v)) for v in vals if v)
                return (not hit) if op == "!~" else hit
            hit = any(v.lower() == pat.lower() for v in vals if v)
            return (not hit) if op == "!=" else hit
        if low in _VAR_ALIASES:
            fld = _VAR_ALIASES[low]
            if fld == "is_friend" and cur()[0] != "OP":
                return bool(candidate.get("is_friend"))
            if cur()[0] != "OP":
                raise ValueError("Missing op")
            op = adv()[1]
            if op not in (">=", ">", "<=", "<", "==", "!="):
                raise ValueError("Invalid op")
            if cur()[0] != "NUMBER":
                raise ValueError("Missing number")
            target = _to_number(adv()[1])
            if fld == "is_friend":
                actual = 1.0 if candidate.get("is_friend") else 0.0
            else:
                actual = _to_number(candidate.get(fld))
                if actual == 0.0 and fld in ("ATK", "HP", "Level", "Skill"):
                    actual = _to_number(candidate.get("S" + fld))
            return {
                ">=": actual >= target,
                ">": actual > target,
                "<=": actual <= target,
                "<": actual < target,
                "==": actual == target,
                "!=": actual != target,
            }[op]
        raise ValueError(f"Unknown field {ident}")

    out = p_or()
    if cur()[0] != "EOF":
        raise ValueError("Trailing token")
    return out


# ---------------------------------------------------------------------------
# Pure Python reference models for Wave 1 native actions
# ---------------------------------------------------------------------------


@dataclass
class RefSessionState:
    is_first_run: bool = False
    combat_set: bool = False
    select_support_fast: bool = False
    auto_combat_mode: bool = False
    current_lang: str = ""
    current_quest_name: str = ""
    show_support: bool = False
    counter: int = 1
    completed_runs: int = 0
    stage_ap_cost: int = 0
    consumed_ap: int = 0
    remaining_ap: int | None = None
    ap_upper_limit: int = 0
    last_loot_summary: str = ""
    last_loot_run_index: int = 0
    challenge_goal_mode: str = ""
    challenge_goal_value: int = 0
    leader_pos: list[int] = field(default_factory=list)
    drink_times: dict[str, int] = field(
        default_factory=lambda: {"All": 0, "Half": 0, "Mini": 0, "Ranpoil": 0}
    )

    def reset_battle_state(self) -> None:
        self.combat_set = False
        self.auto_combat_mode = False
        self.leader_pos = []
        self.counter = 1
        self.completed_runs = 0
        self.stage_ap_cost = 0
        self.consumed_ap = 0
        self.ap_upper_limit = 0
        self.last_loot_summary = ""
        self.last_loot_run_index = 0
        self.challenge_goal_mode = ""
        self.challenge_goal_value = 0
        self.drink_times = {"All": 0, "Half": 0, "Mini": 0, "Ranpoil": 0}

    def apply_overrides(self, data: dict[str, Any]) -> None:
        for k, v in data.items():
            if hasattr(self, k):
                if isinstance(v, list):
                    setattr(self, k, list(v))
                elif isinstance(v, dict):
                    setattr(self, k, dict(v))
                else:
                    setattr(self, k, v)


@dataclass
class RefActionEnv:
    session: RefSessionState = field(default_factory=RefSessionState)
    node_data: dict[str, Any] = field(default_factory=dict)
    run_tasks: list[str] = field(default_factory=list)
    touch_trace: list[str] = field(default_factory=list)
    sleeps: list[int] = field(default_factory=list)
    logs: list[str] = field(default_factory=list)
    ocr_debug_log: str = ""
    state_root: dict[str, Any] = field(default_factory=dict)
    tiny_ocr_called: bool = False


def _read_non_neg_int(val: Any) -> int:
    if isinstance(val, bool) or val is None:
        return 0
    if isinstance(val, int):
        return val if val >= 0 else 0
    if isinstance(val, float):
        iv = int(val)
        return iv if iv >= 0 else 0
    if isinstance(val, str):
        try:
            iv = int(val.strip())
            return iv if iv >= 0 else 0
        except ValueError:
            return 0
    return 0


def _ref_run_dungeon_fail(env: RefActionEnv, step: dict[str, Any]) -> bool:
    is_stopping = bool(step.get("is_stopping", False))
    throw_on_run_task = bool(step.get("throw_on_run_task", False))
    try:
        if not is_stopping:
            if throw_on_run_task:
                raise RuntimeError("Simulated RunTask error.")
            env.run_tasks.append("Global.GoBackToHomePage")
    except Exception:
        pass
    return False


def _ref_run_debug(env: RefActionEnv, step: dict[str, Any]) -> bool:
    node = str(step.get("node_name") or "")
    reco = step.get("recognition_detail") or {}
    raw_detail = str(reco.get("raw_detail_json") or "")
    if node == "Debug.OCR":
        env.ocr_debug_log += f"[ref]\n{node}:\n{raw_detail.strip()}\n"
        env.logs.append(f"[Debug.OCR] wrote ocr_detail.log ({len(raw_detail)} chars)")
    elif node == "Debug.Match":
        env.logs.append(f"[Debug.Match] {raw_detail}")
    elif node == "Debug.Do":
        env.touch_trace.append("down:0:330,550")
        env.sleeps.append(500)
        env.touch_trace.append("move:0:330,15")
        env.sleeps.append(1000)
        env.touch_trace.append("up:0")
    else:
        env.logs.append(f"[Debug] node={node}")
    return True


def _ref_run_mission_logic(env: RefActionEnv, step: dict[str, Any]) -> bool:
    raw = str(step.get("custom_action_param") or "")
    node = str(step.get("node_name") or "")
    op = ""
    if raw.strip():
        try:
            parsed = json.loads(raw)
            if isinstance(parsed, dict) and isinstance(parsed.get("op"), str) and parsed["op"].strip():
                op = parsed["op"].strip()
        except Exception:
            pass
    if not op:
        op = {
            "Dungeon.Entry": "reset_battle",
            "CheckWeeklyMissions.Stop": "check_weekly_stop",
            "ShowSupporterScreen.SetRun": "mark_run_complete",
        }.get(node, "")

    if op == "reset_battle":
        env.session.reset_battle_state()
        return True
    if op == "check_weekly_stop":
        if env.session.is_first_run:
            env.session.show_support = False
        return env.session.show_support
    if op == "mark_run_complete":
        env.session.is_first_run = False
        return True
    return True


def _extract_goal_from_obj(obj: dict[str, Any], require_explicit_value: bool) -> tuple[str, int] | None:
    mode = str(obj.get("challenge_goal_mode") or "").strip().lower()
    if mode == "consume_ap":
        has_val = "challenge_goal_value" in obj or "target_ap" in obj
        if require_explicit_value and not has_val:
            return None
        raw_val = obj.get("challenge_goal_value", obj.get("target_ap"))
        return ("consume_ap", _read_non_neg_int(raw_val))
    if mode == "challenge_count":
        if require_explicit_value and "challenge_goal_value" not in obj:
            return None
        return ("challenge_count", _read_non_neg_int(obj.get("challenge_goal_value")))
    if "target_ap" in obj:
        return ("consume_ap", _read_non_neg_int(obj.get("target_ap")))
    return None


def _extract_goal_from_json(raw: str, require_explicit_value: bool) -> tuple[str, int] | None:
    if not raw.strip():
        return None
    try:
        parsed = json.loads(raw)
    except Exception:
        return None
    if isinstance(parsed, dict):
        return _extract_goal_from_obj(parsed, require_explicit_value)
    return None


def _ref_run_counter(env: RefActionEnv, step: dict[str, Any]) -> bool:
    raw = str(step.get("custom_action_param") or "")
    node = str(step.get("node_name") or "")

    target = 0
    should_reset = True
    if raw.strip():
        try:
            parsed = json.loads(raw)
        except Exception:
            try:
                int_val = int(raw.strip())
                target = int_val
                should_reset = node == "Global.AutoCombat.CountClear" or int_val == 0
            except ValueError:
                target, should_reset = 0, True
        else:
            if isinstance(parsed, dict):
                mode = str(parsed.get("challenge_goal_mode") or "").strip().lower()
                if "target" in parsed:
                    target = _read_non_neg_int(parsed.get("target"))
                elif mode == "consume_ap":
                    target = 999
                elif mode == "challenge_count":
                    target = _read_non_neg_int(parsed.get("challenge_goal_value"))
                else:
                    target = 0
                explicit_reset = parsed.get("reset") is True
                should_reset = explicit_reset or (target == 0 and mode != "consume_ap")
            elif isinstance(parsed, (int, float)) and not isinstance(parsed, bool):
                num = int(parsed)
                target = num
                should_reset = node == "Global.AutoCombat.CountClear" or num == 0
            else:
                target, should_reset = 0, True

    if should_reset:
        env.session.counter = 1
        return True

    goal = _extract_goal_from_json(raw, require_explicit_value=True)
    if goal is None:
        for nd_name in ("Global.AutoCombat.Drink1", "Global.AutoCombat.PreDrink"):
            nd_val = env.node_data.get(nd_name)
            if not nd_val:
                continue
            nd_obj = json.loads(nd_val) if isinstance(nd_val, str) else nd_val
            if isinstance(nd_obj, dict):
                cp = ((nd_obj.get("action") or {}).get("param") or {}).get("custom_action_param")
                if isinstance(cp, dict):
                    goal = _extract_goal_from_obj(cp, require_explicit_value=False)
                elif isinstance(cp, str):
                    goal = _extract_goal_from_json(cp, require_explicit_value=False)
                if goal is not None:
                    break
    if goal is None:
        sm = (env.session.challenge_goal_mode or "").strip().lower()
        if sm in ("consume_ap", "challenge_count"):
            goal = (sm, max(0, env.session.challenge_goal_value))
    if goal is None:
        goal = _extract_goal_from_json(raw, require_explicit_value=False) or ("", 0)

    goal_mode, goal_value = goal
    if goal_mode == "consume_ap":
        consumed_ap = max(0, env.session.consumed_ap)
        completed_runs = max(0, env.session.completed_runs)
        stage_ap_cost = max(0, env.session.stage_ap_cost)
        effective_consumed = max(consumed_ap, completed_runs * stage_ap_cost)
        stop = (
            goal_value <= 0
            or effective_consumed >= goal_value
            or (stage_ap_cost > 0 and (effective_consumed + stage_ap_cost) > goal_value)
        )
        if stop:
            env.session.reset_battle_state()
            return False

    if env.session.counter < target:
        env.session.counter += 1
        return True

    env.session.reset_battle_state()
    return False


def _ref_run_info_share(env: RefActionEnv, step: dict[str, Any]) -> bool:
    raw = str(step.get("custom_action_param") or "").strip()
    if not raw or raw == '""' or raw.lower() in ("null", "none"):
        return True
    try:
        parsed = json.loads(raw)
    except Exception:
        return True
    if not isinstance(parsed, dict):
        return True

    bool_fields = {
        "is_first_run",
        "combat_set",
        "select_support_fast",
        "auto_combat_mode",
        "show_support",
    }
    str_fields = {
        "current_lang",
        "current_quest_name",
        "last_loot_summary",
        "challenge_goal_mode",
    }
    int_fields = {
        "counter",
        "completed_runs",
        "stage_ap_cost",
        "consumed_ap",
        "ap_upper_limit",
        "last_loot_run_index",
        "challenge_goal_value",
    }

    for key, val in parsed.items():
        if val is None:
            continue
        if key in bool_fields and isinstance(val, bool):
            setattr(env.session, key, val)
        elif key in str_fields and isinstance(val, str):
            setattr(env.session, key, val)
        elif key in int_fields and isinstance(val, int) and not isinstance(val, bool):
            setattr(env.session, key, val)
        elif key == "leader_pos" and isinstance(val, list):
            env.session.leader_pos = [x for x in val if isinstance(x, int) and not isinstance(x, bool)]
        elif key == "drink_times" and isinstance(val, dict):
            env.session.drink_times = {
                str(k): v for k, v in val.items() if isinstance(v, int) and not isinstance(v, bool)
            }
    return True


def _ref_run_resource_record(
    env: RefActionEnv,
    step: dict[str, Any],
    tiny_ocr_cfg: dict[str, Any] | None,
) -> bool:
    raw = str(step.get("custom_action_param") or "")
    node = str(step.get("node_name") or "")
    metric = ""
    if raw.strip():
        try:
            parsed = json.loads(raw)
            if isinstance(parsed, dict) and isinstance(parsed.get("metric"), str) and parsed["metric"].strip():
                metric = parsed["metric"].strip()
        except Exception:
            pass
    if not metric and node.startswith("ResourceRecord."):
        metric = node[len("ResourceRecord.") :]

    stone = rf = coin = ap_val = ap_upper = dp_val = None
    tiny_hits: set[str] = set()

    if metric in ("Stone", "RF", "AP", "Coin", "Batch", "All") and tiny_ocr_cfg:
        if tiny_ocr_cfg.get("available") and tiny_ocr_cfg.get("frame_valid_720p", True):
            env.tiny_ocr_called = True
            batch = tiny_ocr_cfg.get("batch_results") or []
            min_conf = float(tiny_ocr_cfg.get("min_confidence", 0.70))
            if len(batch) == 4:
                fields = ("Stone", "RF", "Coin", "AP")
                for fld, item in zip(fields, batch):
                    if float(item.get("confidence", 0.0)) < min_conf:
                        continue
                    cleaned = str(item.get("text") or "").replace(",", "").strip()
                    if not cleaned:
                        continue
                    if fld == "AP":
                        m = _AP_PAIR_RE.match(cleaned)
                        if m:
                            v, u = int(m.group(1)), int(m.group(2))
                            if u > 0:
                                ap_val, ap_upper = v, u
                                tiny_hits.add("AP")
                    elif _PURE_INT_RE.match(cleaned):
                        num = int(cleaned)
                        if fld == "Stone":
                            stone = num
                            tiny_hits.add("Stone")
                        elif fld == "RF":
                            rf = num
                            tiny_hits.add("RF")
                        elif fld == "Coin":
                            coin = num
                            tiny_hits.add("Coin")

    if metric not in ("Batch", "All") and metric not in tiny_hits:
        reco = step.get("recognition_detail") or {}
        filtered = reco.get("filtered_results") or []
        if metric == "DP" and filtered:
            dp_val = len(filtered)
        elif metric == "AP" and filtered:
            digits = _ANY_DIGITS_RE.findall(str(filtered[0].get("text") or ""))
            if len(digits) >= 2:
                ap_val, ap_upper = int(digits[0]), int(digits[1])
        elif metric in ("Stone", "RF", "Coin") and filtered:
            cleaned = str(filtered[0].get("text") or "").replace(",", "").strip()
            m = _ANY_DIGITS_RE.search(cleaned)
            if m:
                num = int(m.group(0))
                if metric == "Stone":
                    stone = num
                elif metric == "RF":
                    rf = num
                elif metric == "Coin":
                    coin = num

    changed = any(x is not None for x in (stone, rf, coin, dp_val)) or (
        ap_val is not None and ap_upper is not None
    )
    if changed:
        haa = env.state_root.setdefault("HAA", {})
        res = haa.setdefault("resources", {})
        if stone is not None:
            res["Stone"] = stone
        if rf is not None:
            res["RF"] = rf
        if coin is not None:
            res["Coin"] = coin
        if ap_val is not None and ap_upper is not None:
            res["AP"] = {"value": ap_val, "upper_limit": ap_upper, "last_updated": 1.0}
        if dp_val is not None:
            res["DP"] = {"value": dp_val, "last_updated": 1.0}
    return True


def _dispatch_ref_action(
    action_name: str,
    env: RefActionEnv,
    step: dict[str, Any],
    tiny_ocr_cfg: dict[str, Any] | None = None,
) -> bool:
    if action_name == "Counter":
        return _ref_run_counter(env, step)
    if action_name == "Debug":
        return _ref_run_debug(env, step)
    if action_name == "DungeonFail":
        return _ref_run_dungeon_fail(env, step)
    if action_name == "InfoShareAction":
        return _ref_run_info_share(env, step)
    if action_name == "MissionLogic":
        return _ref_run_mission_logic(env, step)
    if action_name == "ResourceRecord":
        return _ref_run_resource_record(env, step, tiny_ocr_cfg)
    raise ValueError(f"Unsupported Wave 1 action: {action_name}")


def _check_expected_env(prefix: str, env: RefActionEnv, expected: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "session" in expected:
        for k, exp_v in expected["session"].items():
            actual_v = getattr(env.session, k)
            if actual_v != exp_v:
                errors.append(f"{prefix}: session.{k} expected {exp_v!r}, got {actual_v!r}")
    if "run_tasks" in expected and env.run_tasks != expected["run_tasks"]:
        errors.append(f"{prefix}: run_tasks expected {expected['run_tasks']!r}, got {env.run_tasks!r}")
    if "touch_trace" in expected and env.touch_trace != expected["touch_trace"]:
        errors.append(f"{prefix}: touch_trace expected {expected['touch_trace']!r}, got {env.touch_trace!r}")
    if "sleeps" in expected and env.sleeps != expected["sleeps"]:
        errors.append(f"{prefix}: sleeps expected {expected['sleeps']!r}, got {env.sleeps!r}")
    for needle in expected.get("ocr_debug_log_contains", []):
        if needle not in env.ocr_debug_log:
            errors.append(f"{prefix}: ocr_debug_log missing {needle!r}")
    for needle in expected.get("log_contains", []):
        if not any(needle in line for line in env.logs):
            errors.append(f"{prefix}: logs missing {needle!r}")
    if "resources" in expected:
        res = (env.state_root.get("HAA") or {}).get("resources") or {}
        for rk, rv in expected["resources"].items():
            if isinstance(rv, dict):
                actual_obj = res.get(rk) or {}
                for sub_k, sub_v in rv.items():
                    if actual_obj.get(sub_k) != sub_v:
                        errors.append(
                            f"{prefix}: resources.{rk}.{sub_k} expected {sub_v!r}, got {actual_obj.get(sub_k)!r}"
                        )
            else:
                if res.get(rk) != rv:
                    errors.append(f"{prefix}: resources.{rk} expected {rv!r}, got {res.get(rk)!r}")
    for absent_key in expected.get("absent_resources", []):
        res = (env.state_root.get("HAA") or {}).get("resources") or {}
        if absent_key in res:
            errors.append(f"{prefix}: resources.{absent_key} expected absent (sparse update), got {res.get(absent_key)!r}")
    for pk, pv in expected.get("preserved_keys", {}).items():
        actual_pv = (env.state_root.get("HAA") or {}).get(pk)
        if actual_pv != pv:
            errors.append(f"{prefix}: preserved_keys.{pk} expected {pv!r}, got {actual_pv!r}")
    return errors


# ---------------------------------------------------------------------------
# Pure Python reference models for Wave 2A actions and Wave 2B recognizers
# ---------------------------------------------------------------------------

_DEFAULT_WAVE2_TIMESTAMP_UTC = datetime(2026, 12, 25, 14, 30, 0, tzinfo=timezone.utc).timestamp()

_WAVE2_DEFAULT_PROBE_SCHEDULE_MS = [
    100, 100, 100, 100, 100,
    500, 500, 500, 500,
    1000, 1000, 1000,
]

_WAVE2_DEFAULT_IGNORE_WORDS = [
    "ATK", "DEF", "HP", "SP", "CD",
    "Energy", "Shield", "Damage", "Heal", "Buff", "Debuff",
    "进行度", "進行度", "COMPELETED", "x100",
]

_SIMPLIFIED_ONLY_CHARS = frozenset(
    "显组队画计点体敌个务选择关闭继续转弃试炼击斩横无级进时钟领奖励战胜败确认单双属装"
)
_TRADITIONAL_ONLY_CHARS = frozenset(
    "顯協編組隊畫計點體敵個務選擇關閉繼續轉棄試煉擊斬橫無級進時鐘領獎勵戰勝敗確認單雙屬裝週滅"
)

_QUANTITY_ONLY_RE = re.compile(r"[xX\u00d7]?\s*[\d,]+(?:\.\d+)?\s*[xX\u00d7]?$")
_JAPANESE_KANA_RE = re.compile(r"[\u3040-\u309f\u30a0-\u30ff]")
_CJK_HAN_RE = re.compile(r"[\u3400-\u9fff]")
_LATIN_LETTER_RE = re.compile(r"[a-zA-Z]")
_RESTORE_PLUS_RE = re.compile(r"\+\s*(\d+)")
_CJK_STAGE_AP_COST_RE = re.compile(r"(?:消耗体力|体力消耗|消耗體力|體力消耗|消費スタミナ|スタミナ消費)\s*[:：]?\s*(\d+)")
_EN_STAGE_AP_COST_RE1 = re.compile(r"(?:stamina|ap)\s*(?:cost)?\s*[:：]\s*(\d+)\b", re.IGNORECASE)
_EN_STAGE_AP_COST_RE2 = re.compile(r"(?:cost)\s*[:：]?\s*(\d+)\s*(?:ap|stamina)\b", re.IGNORECASE)
_TEAM_NUMBER_RE = re.compile(r"team\s*(\d+)", re.IGNORECASE)
_NUMERIC_DIFF_SHORTHAND_RE = re.compile(r"^[nN]\s*(\d+)$")
_TRAILING_SKIN_RE = re.compile(r"(skin\d+|default)$", re.IGNORECASE)
_EXACT_SKIN_TOKEN_RE = re.compile(r"^(skin\d+|default)$", re.IGNORECASE)

_GOBACK_ANNOUNCEMENT_KEYWORDS = ("公告", "お知らせ", "notice", "news")
_GOBACK_REVIVE_GUARD_KEYWORDS = ("复活", "復活", "转光石", "轉光石", "転光石", "transient", "stone")
_GOBACK_MODAL_RECOVERY_NODES = (
    "Global.LoginReward.Ok",
    "Global.LoginReward",
    "Global.LoginReward.Header",
    "Global.AnnouncementShutdown",
    "Global.AnnouncementWebClose",
    "Global.AnnouncementListCollapse",
    "Global.NetworkError",
    "Global.GoHomePage",
)
_GOBACK_COMBAT_EXIT_RECOVERY_NODES = (
    "Global.AutoCombat.FirstClearBonus",
    "Global.AutoCombat.FirstClearExit",
    "Global.AutoCombat.BackSupport",
)

_WEEKLY_MISSION_TEMPLATES: dict[str, list[tuple[str, int]]] = {
    "cn": [
        ("显示支援者组队画面", 1),
        ("完成攻略3次地城", 3),
        ("累计消耗100点体力", 100),
        ("累计消耗300点体力", 300),
        ("累计消耗450点体力", 450),
        ("累计打倒60个敌人", 60),
        ("累计打倒100个敌人", 100),
        ("完成5次任务", 5),
        ("完成10次任务", 10),
        ("完成每周任务9个", 9),
    ],
    "jp": [
        ("サポート編成画面を表示する", 1),
        ("ダンジョンを3回クリアする", 3),
        ("スタミナを累計100消費する", 100),
        ("スタミナを累計300消費する", 300),
        ("スタミナを累計450消費する", 450),
        ("エネミーを累計60体倒す", 60),
        ("エネミーを累計100体倒す", 100),
        ("クエストを5回クリアする", 5),
        ("クエストを10回クリアする", 10),
        ("ウィークリーミッションを9個クリアする", 9),
    ],
    "tw": [
        ("顯示協助者編組畫面", 1),
        ("完成攻略3次地城", 3),
        ("累計消費100點體力", 100),
        ("累計消費300點體力", 300),
        ("累計消費450點體力", 450),
        ("累計打倒60個敵人", 60),
        ("累計打倒100個敵人", 100),
        ("完成5次任務", 5),
        ("完成10次任務", 10),
        ("完成每周任務9個", 9),
    ],
    "en": [
        ("Display the Change Support Member screen.", 1),
        ("Clear 3 dungeon quests", 3),
        ("Use 100 stamina points", 100),
        ("Use 300 stamina points", 300),
        ("Use 450 stamina points", 450),
        ("Defeat 60 enemies", 60),
        ("Defeat 100 enemies", 100),
        ("Clear 5 quests", 5),
        ("Clear 10 quests", 10),
        ("Clear 9 weekly missions", 9),
    ],
}

_QUEST_TEXT_VARIANT_PAIRS = (
    ("（", "("),
    ("）", ")"),
    ("试", "試"),
    ("炼", "煉"),
    ("击", "擊"),
    ("斩", "斬"),
    ("横", "橫"),
    ("无", "無"),
)

_TRAVERSE_VALID_ELEMENTS = frozenset(
    {
        "all", "dark", "evil", "fire", "god", "hero", "infinity",
        "light", "none", "water", "wood", "world", "zero",
    }
)

_TRAVERSE_REMOVABLE_PREFIXES = (
    "assets/resource/base/image/",
    "resource/base/image/",
    "assets/resource/image/",
    "resource/image/",
)


@dataclass
class RefFrame:
    preset: str
    width: int
    height: int
    channels: int = 3
    is_homepage_yellow: bool = False

    @classmethod
    def from_preset(cls, preset: str) -> RefFrame:
        if preset == "small":
            return cls(preset="small", width=1, height=1, channels=3, is_homepage_yellow=False)
        if preset == "homepage_yellow":
            return cls(preset="homepage_yellow", width=1280, height=720, channels=3, is_homepage_yellow=True)
        if preset == "blank_720p":
            return cls(preset="blank_720p", width=1280, height=720, channels=3, is_homepage_yellow=False)
        raise ValueError(f"Unknown frame preset: {preset!r}")

    def is_real_image(self, min_side: int = 1) -> bool:
        return self.width >= min_side and self.height >= min_side and self.channels >= 3

    def is_standard_720p(self) -> bool:
        return self.width == 1280 and self.height == 720 and self.channels >= 3


@dataclass
class RefOcrItem:
    text: str
    box: list[int]
    score: float = 0.95


@dataclass
class RefRecognitionDetail:
    entry: str
    hit: bool
    box: list[int] | None = None
    raw_detail_json: str = "{}"
    filtered_results: list[RefOcrItem] = field(default_factory=list)
    all_results: list[RefOcrItem] = field(default_factory=list)


@dataclass
class RefScriptedRecognitionEntry:
    entry: str
    roi_x: int | None = None
    template: str | None = None
    hit: bool = False
    box: list[int] | None = None
    raw_detail_json: str | None = None
    filtered_raw: list[dict[str, Any]] | None = None
    filtered_results: list[RefOcrItem] = field(default_factory=list)
    all_results: list[RefOcrItem] = field(default_factory=list)
    sticky: bool = False
    consumed: bool = False


def _parse_wave2_timestamp(raw: Any) -> float:
    if isinstance(raw, str) and raw.strip():
        text = raw.strip()
        if text.endswith("Z"):
            text = text[:-1] + "+00:00"
        try:
            dt = datetime.fromisoformat(text)
            if dt.tzinfo is None:
                dt = dt.replace(tzinfo=timezone.utc)
            return dt.timestamp()
        except ValueError:
            pass
    return _DEFAULT_WAVE2_TIMESTAMP_UTC


def _parse_box_list(val: Any) -> list[int] | None:
    if not isinstance(val, list) or len(val) < 4:
        return None
    out: list[int] = []
    for item in val[:4]:
        if isinstance(item, bool):
            return None
        if isinstance(item, int):
            out.append(item)
        elif isinstance(item, float):
            out.append(int(round(item)))
        else:
            return None
    return out


def _parse_ocr_items(raw_list: Any) -> list[RefOcrItem]:
    if not isinstance(raw_list, list):
        return []
    out: list[RefOcrItem] = []
    for item in raw_list:
        if not isinstance(item, dict):
            continue
        text = str(item.get("text") or "")
        box = _parse_box_list(item.get("box")) or [0, 0, 0, 0]
        score = float(item.get("score", 0.95))
        out.append(RefOcrItem(text=text, box=box, score=score))
    return out


def _is_positive_rect(box: list[int] | None) -> bool:
    return box is not None and len(box) >= 4 and box[2] > 0 and box[3] > 0


def _is_recognition_hit(detail: RefRecognitionDetail | None) -> bool:
    return detail is not None and (detail.hit or detail.box is not None or len(detail.filtered_results) > 0)


def _get_best_result(detail: RefRecognitionDetail | None) -> RefOcrItem | None:
    if detail is None:
        return None
    if detail.filtered_results:
        return detail.filtered_results[0]
    if detail.hit and detail.box is not None:
        return RefOcrItem(text="", box=list(detail.box), score=1.0)
    return None


def _extract_hit_box(detail: RefRecognitionDetail | None) -> list[int]:
    if detail is None:
        return [0, 0, 0, 0]
    if detail.filtered_results and _is_positive_rect(detail.filtered_results[0].box):
        return list(detail.filtered_results[0].box)
    if detail.box is not None:
        return list(detail.box)
    return [0, 0, 0, 0]


def _extract_roi_x_from_override(override_json: str) -> int | None:
    if not override_json or not override_json.strip():
        return None
    try:
        root = json.loads(override_json)
    except Exception:
        return None
    if not isinstance(root, dict):
        return None
    for node in root.values():
        if isinstance(node, dict):
            roi = ((node.get("recognition") or {}).get("param") or {}).get("roi")
            if isinstance(roi, list) and len(roi) >= 1 and isinstance(roi[0], int) and not isinstance(roi[0], bool):
                return roi[0]
    return None


@dataclass
class RefWave2Env:
    session: RefSessionState = field(default_factory=RefSessionState)
    state_root: dict[str, Any] = field(default_factory=dict)
    node_data: dict[str, Any] = field(default_factory=dict)
    timestamp_utc: float = _DEFAULT_WAVE2_TIMESTAMP_UTC
    is_stopping: bool = False
    frames: list[RefFrame] = field(default_factory=list)
    frame_cursor: int = 0
    last_frame: RefFrame | None = None
    scripted_recognitions: list[RefScriptedRecognitionEntry] = field(default_factory=list)
    action_results: dict[str, bool] = field(default_factory=dict)
    task_results: dict[str, bool] = field(default_factory=dict)
    clicked_boxes: list[list[int]] = field(default_factory=list)
    executed_actions: list[str] = field(default_factory=list)
    executed_tasks: list[str] = field(default_factory=list)
    sleeps: list[int] = field(default_factory=list)
    logs: list[str] = field(default_factory=list)

    def capture_screen(self) -> RefFrame | None:
        if not self.frames:
            return self.last_frame
        idx = min(self.frame_cursor, len(self.frames) - 1)
        self.frame_cursor += 1
        self.last_frame = self.frames[idx]
        return self.last_frame

    def get_cached_image(self) -> RefFrame | None:
        if self.last_frame is not None:
            return self.last_frame
        return self.frames[0] if self.frames else None

    def sleep_ms(self, milliseconds: int) -> None:
        self.sleeps.append(milliseconds)

    def sleep_probe(self, attempt: int, schedule_ms: list[int] | None = None) -> bool:
        if self.is_stopping:
            return False
        sched = schedule_ms if schedule_ms else _WAVE2_DEFAULT_PROBE_SCHEDULE_MS
        idx = max(0, min(attempt, len(sched) - 1))
        delay = sched[idx]
        if delay > 0:
            self.sleep_ms(delay)
        return not self.is_stopping

    def sleep_stoppable_ms(self, milliseconds: int) -> bool:
        if self.is_stopping:
            return False
        if milliseconds > 0:
            self.sleep_ms(milliseconds)
        return not self.is_stopping

    def run_task(self, entry: str, override_json: str = "{}") -> bool:
        self.executed_tasks.append(entry)
        return self.task_results.get(entry, True)

    def run_action(self, entry: str, box: list[int], override_json: str = "{}") -> bool:
        self.executed_actions.append(entry)
        if entry == "UtilsClick":
            self.clicked_boxes.append(list(box))
        return self.action_results.get(entry, True)

    def click_box(self, box: list[int]) -> bool:
        override = json.dumps({"UtilsClick": {"action": {"param": {"target": list(box)}}}})
        return self.run_action("UtilsClick", box, override)

    def run_recognition(self, entry: str, frame: RefFrame | None, override_json: str = "{}") -> RefRecognitionDetail:
        roi_x = _extract_roi_x_from_override(override_json)
        for item in self.scripted_recognitions:
            if item.consumed and not item.sticky:
                continue
            if item.entry != entry:
                continue
            if item.roi_x is not None and (roi_x is None or item.roi_x != roi_x):
                continue
            item.consumed = True
            all_res = item.all_results if item.all_results else item.filtered_results
            box = item.box if item.box is not None else (
                list(item.filtered_results[0].box) if item.filtered_results else None
            )
            return RefRecognitionDetail(
                entry=entry,
                hit=item.hit,
                box=box,
                raw_detail_json=item.raw_detail_json or "{}",
                filtered_results=list(item.filtered_results),
                all_results=list(all_res),
            )
        return RefRecognitionDetail(entry=entry, hit=False)


@dataclass
class RefWave2BEnv:
    frame: RefFrame = field(default_factory=lambda: RefFrame.from_preset("blank_720p"))
    recognition_responses: list[RefScriptedRecognitionEntry] = field(default_factory=list)
    metadata_characters: dict[str, dict[str, str]] = field(default_factory=dict)
    metadata_lowstar: dict[str, dict[str, str]] = field(default_factory=dict)
    metadata_ar: dict[str, str] = field(default_factory=dict)
    templates: dict[str, list[str]] = field(default_factory=dict)

    def run_recognition(self, entry: str, frame: RefFrame | None, override_json: str = "{}") -> RefRecognitionDetail:
        for item in self.recognition_responses:
            if item.consumed and not item.sticky:
                continue
            if item.entry != entry:
                continue
            if item.template and item.template not in override_json:
                continue
            item.consumed = True
            raw_detail = item.raw_detail_json
            if not raw_detail and item.filtered_raw is not None:
                detail_obj: dict[str, Any] = {"filtered": item.filtered_raw}
                if item.box is not None:
                    detail_obj["best"] = {"box": list(item.box)}
                raw_detail = json.dumps(detail_obj)
            all_res = item.all_results if item.all_results else item.filtered_results
            return RefRecognitionDetail(
                entry=entry,
                hit=item.hit,
                box=list(item.box) if item.box is not None else None,
                raw_detail_json=raw_detail or "{}",
                filtered_results=list(item.filtered_results),
                all_results=list(all_res),
            )
        return RefRecognitionDetail(entry=entry, hit=False)


def _build_utils_ocr_override(
    roi: list[int],
    expected: list[str] | None = None,
    order_by: str | None = None,
) -> str:
    param_obj: dict[str, Any] = {"roi": list(roi)}
    if expected is not None:
        param_obj["expected"] = expected[0] if len(expected) == 1 else list(expected)
    if order_by:
        param_obj["order_by"] = order_by
    return json.dumps({"UtilsOCR": {"recognition": {"param": param_obj}}})


def _normalize_language_code(raw: str | None) -> str:
    s = (raw or "").strip().lower()
    if s in ("cn", "zh", "zh_cn", "zh-cn", "hans"):
        return "cn"
    if s in ("tw", "zh_tw", "zh-tw", "hk", "zh_hk", "hant"):
        return "tw"
    if s in ("jp", "ja", "ja_jp", "ja-jp"):
        return "jp"
    if s in ("en", "en_us", "en-us", "en_gb"):
        return "en"
    return ""


def _classify_text_list_language(texts: list[str], ignore: list[str] | None = None) -> str:
    jp = cn = tw = en = 0
    for raw in texts:
        text = unicodedata.normalize("NFKC", str(raw or "")).strip()
        if not text:
            continue
        if _QUANTITY_ONLY_RE.match(text) and not _LATIN_LETTER_RE.search(text.replace("x", "").replace("X", "")):
            continue
        if ignore:
            low = text.lower()
            if any(w and w.lower() in low for w in ignore):
                continue
        if _JAPANESE_KANA_RE.search(text):
            jp += 1
            continue
        if _CJK_HAN_RE.search(text):
            simp = sum(1 for ch in text if ch in _SIMPLIFIED_ONLY_CHARS)
            trad = sum(1 for ch in text if ch in _TRADITIONAL_ONLY_CHARS)
            if trad > 0 and simp == 0:
                tw += 1
            else:
                cn += 1
            continue
        if _LATIN_LETTER_RE.search(text):
            en += 1

    if jp == 0 and cn == 0 and tw == 0 and en == 0:
        return ""
    if jp > 0 or cn > 0 or tw > 0:
        if jp >= cn and jp >= tw:
            return "jp"
        if cn >= tw:
            return "cn"
        return "tw"
    return "en"


def _detect_language(env: RefWave2Env, roi: list[int], max_retries: int = 10) -> str:
    ocr_texts: list[str] = []
    for retry in range(max_retries):
        if env.is_stopping:
            break
        frame = env.capture_screen() or env.get_cached_image()
        if frame is not None:
            res = env.run_recognition("UtilsOCR", frame, _build_utils_ocr_override(roi, [""]))
            source = res.filtered_results if res.filtered_results else res.all_results
            ocr_texts = [item.text for item in source if item.text.strip()]
            if ocr_texts:
                break
        if retry + 1 < max_retries and not env.sleep_probe(retry):
            break

    detected = _classify_text_list_language(ocr_texts, _WAVE2_DEFAULT_IGNORE_WORDS)
    if not detected:
        return _normalize_language_code(env.session.current_lang)
    env.session.current_lang = detected
    return detected


def _parse_stage_ap_cost(text: str | None) -> int | None:
    norm = unicodedata.normalize("NFKC", str(text or "")).strip()
    if not norm:
        return None
    if _RESTORE_PLUS_RE.search(norm) or "/" in norm:
        return None
    for rx in (_CJK_STAGE_AP_COST_RE, _EN_STAGE_AP_COST_RE1, _EN_STAGE_AP_COST_RE2):
        m = rx.search(norm)
        if m:
            val = int(m.group(1))
            if 1 <= val <= 200:
                return val
    return None


def _resolve_wave2_challenge_goal(env: RefWave2Env, raw_param: str = "") -> tuple[str, int]:
    goal = _extract_goal_from_json(raw_param, require_explicit_value=True)
    if goal is not None:
        return goal
    for nd_name in ("Global.AutoCombat.Drink1", "Global.AutoCombat.PreDrink"):
        nd_val = env.node_data.get(nd_name)
        if not nd_val:
            continue
        try:
            nd_obj = json.loads(nd_val) if isinstance(nd_val, str) else nd_val
        except Exception:
            continue
        if isinstance(nd_obj, dict):
            cp = ((nd_obj.get("action") or {}).get("param") or {}).get("custom_action_param")
            if isinstance(cp, dict):
                goal = _extract_goal_from_obj(cp, require_explicit_value=False)
            elif isinstance(cp, str):
                goal = _extract_goal_from_json(cp, require_explicit_value=False)
            if goal is not None:
                return goal
    sm = (env.session.challenge_goal_mode or "").strip().lower()
    if sm in ("consume_ap", "challenge_count"):
        return (sm, max(0, env.session.challenge_goal_value))
    fallback = _extract_goal_from_json(raw_param, require_explicit_value=False)
    return fallback if fallback is not None else ("", 0)


def _should_stop_consume_ap(target_ap: int, consumed_ap: int, stage_cost: int) -> bool:
    if target_ap <= 0:
        return True
    if consumed_ap >= target_ap:
        return True
    if stage_cost > 0 and (consumed_ap + stage_cost) > target_ap:
        return True
    return False


def _seed_session_ap_from_resources(env: RefWave2Env, max_age_sec: float = 1800.0) -> bool:
    if env.session.remaining_ap is not None:
        return False
    resources = (env.state_root.get("HAA") or {}).get("resources")
    if not isinstance(resources, dict):
        return False
    ap_info = resources.get("AP")
    if not isinstance(ap_info, dict):
        return False
    upper = _read_non_neg_int(ap_info.get("upper_limit"))
    raw_val = ap_info.get("value")
    if isinstance(raw_val, bool) or raw_val is None:
        return False
    try:
        val = int(raw_val)
    except (TypeError, ValueError):
        return False
    if upper <= 0 or val < 0:
        return False
    raw_lu = ap_info.get("last_updated")
    if isinstance(raw_lu, bool) or not isinstance(raw_lu, (int, float)) or float(raw_lu) <= 0:
        return False
    if (env.timestamp_utc - float(raw_lu)) > max_age_sec:
        return False
    env.session.remaining_ap = val
    env.session.ap_upper_limit = upper
    return True


def _ref_execute_close_team_select(env: RefWave2Env) -> bool:
    clicks = 0
    for attempt in range(20):
        if env.is_stopping:
            return False
        image = env.capture_screen() or env.get_cached_image()
        if image is None:
            return False
        close = env.run_recognition("Global.TeamSelectClose", image)
        if close.hit:
            if clicks >= 3:
                break
            box = _extract_hit_box(close)
            if not env.click_box(box):
                return False
            clicks += 1
        else:
            back = env.run_recognition("Global.GoBackToHomePage", image)
            if _get_best_result(back) is not None:
                return True
        if not env.sleep_probe(attempt, [500]):
            return False
    return False


def _ref_run_close_team_select(env: RefWave2Env, step: dict[str, Any]) -> bool:
    return _ref_execute_close_team_select(env)


def _ref_goback_parse_expected(raw_param: str) -> list[str]:
    if not raw_param or not raw_param.strip():
        return ["返回"]
    try:
        parsed = json.loads(raw_param)
        if isinstance(parsed, list):
            items = [s for s in parsed if isinstance(s, str) and s]
            return items if items else ["返回"]
        if isinstance(parsed, str):
            return [parsed] if parsed.strip() else ["返回"]
    except Exception:
        pass
    trimmed = raw_param.strip().strip('"')
    return [trimmed] if trimmed else ["返回"]


def _ref_goback_is_valid_back_hit(back_res: RefRecognitionDetail | None) -> bool:
    best = _get_best_result(back_res)
    if best is None or not _is_positive_rect(best.box):
        return False
    cx = best.box[0] + best.box[2] / 2.0
    cy = best.box[1] + best.box[3] / 2.0
    if cx < 0.0 or cx > 200.0 or cy < 0.0 or cy > 110.0:
        return False
    if best.text.strip():
        low = best.text.strip().lower()
        if any(kw in low for kw in _GOBACK_ANNOUNCEMENT_KEYWORDS):
            return False
    return True


def _ref_goback_contains_revive_keyword(text: str | None) -> bool:
    low = (text or "").strip().lower()
    return any(kw in low for kw in _GOBACK_REVIVE_GUARD_KEYWORDS)


def _ref_goback_dismiss_known_modal(env: RefWave2Env, image: RefFrame) -> tuple[str | None, bool]:
    for node_name in _GOBACK_MODAL_RECOVERY_NODES:
        if env.is_stopping:
            return (None, False)
        rec = env.run_recognition(node_name, image)
        if not _is_recognition_hit(rec):
            continue
        if node_name == "Global.NetworkError":
            close_res = env.run_recognition("Global.GetRidOfNetworkError", image)
            if _is_recognition_hit(close_res):
                return (node_name, env.run_action("Global.GetRidOfNetworkError", _extract_hit_box(close_res)))
            return (node_name, env.run_task("Global.GetRidOfNetworkError"))
        return (node_name, env.run_action(node_name, _extract_hit_box(rec)))

    # 1. Defeat / revive prompt: never spend stones, only click safe retreat.
    defeat = env.run_recognition("UtilsOCR", image, _build_utils_ocr_override([120, 80, 1040, 420], ["全队已被打倒"]))
    if _get_best_result(defeat) is not None:
        retreat = env.run_recognition("UtilsOCR", image, _build_utils_ocr_override([160, 280, 960, 400], ["撤退.*"]))
        best_retreat = _get_best_result(retreat)
        if (
            best_retreat is not None
            and _is_positive_rect(best_retreat.box)
            and not _ref_goback_contains_revive_keyword(best_retreat.text)
        ):
            return ("GoBack.DefeatRetreat", env.click_box(best_retreat.box))
        return (None, False)

    # 2. Settlement return button
    settle = env.run_recognition("UtilsOCR", image, _build_utils_ocr_override([960, 540, 320, 180], ["回任务画面"]))
    best_settle = _get_best_result(settle)
    if best_settle is not None and _is_positive_rect(best_settle.box):
        return ("GoBack.SettlementReturn", env.click_box(best_settle.box))

    # 3. TOUCH SCREEN transition
    touch = env.run_recognition("UtilsOCR", image, _build_utils_ocr_override([380, 610, 520, 110], ["TOUCH SCREEN"]))
    best_touch = _get_best_result(touch)
    if best_touch is not None and _is_positive_rect(best_touch.box):
        return ("GoBack.TouchScreen", env.click_box(best_touch.box))

    # 4. Combat exit recovery nodes
    for node_name in _GOBACK_COMBAT_EXIT_RECOVERY_NODES:
        if env.is_stopping:
            return (None, False)
        rec = env.run_recognition(node_name, image)
        if not _is_recognition_hit(rec):
            continue
        return (node_name, env.run_action(node_name, _extract_hit_box(rec)))

    # 5. Generic close/cancel/continue modal (after revive guard)
    dismiss = env.run_recognition("UtilsOCR", image, _build_utils_ocr_override([160, 340, 960, 340], ["^关闭$"]))
    best_dismiss = _get_best_result(dismiss)
    if (
        best_dismiss is not None
        and _is_positive_rect(best_dismiss.box)
        and not _ref_goback_contains_revive_keyword(best_dismiss.text)
    ):
        return ("GoBack.GenericDismiss", env.click_box(best_dismiss.box))

    return (None, False)


def _ref_run_go_back(env: RefWave2Env, step: dict[str, Any]) -> bool:
    expected = _ref_goback_parse_expected(str(step.get("custom_action_param") or ""))
    state = "CaptureAndInspect"
    clicks = 0
    probe_attempt = 0
    modal_attempts = 0
    settle_rechecks = 0
    current_image: RefFrame | None = None
    real_img = False
    pending_back_res: RefRecognitionDetail | None = None

    while state not in ("Succeeded", "Failed"):
        if state == "CaptureAndInspect":
            if clicks >= 15 or env.is_stopping:
                state = "Failed"
                continue
            current_image = env.capture_screen() or env.get_cached_image()
            real_img = current_image is not None and current_image.is_real_image(100)
            if real_img and current_image is not None:
                if current_image.is_homepage_yellow:
                    state = "Succeeded"
                    continue
                loading_res = env.run_recognition(
                    "UtilsOCR", current_image, _build_utils_ocr_override([9, 572, 522, 148], ["LOADING"])
                )
                if _get_best_result(loading_res) is not None:
                    state = "WaitLoading"
                    continue
                back_res = env.run_recognition(
                    "UtilsOCR", current_image, _build_utils_ocr_override([4, 12, 185, 88], expected)
                )
                if _ref_goback_is_valid_back_hit(back_res):
                    pending_back_res = back_res
                    state = "ReconfirmAndClickBack"
                    continue
                state = "DismissModal" if modal_attempts < 8 else "SettleRecheck"
                continue

            synth_frame = current_image or RefFrame.from_preset("small")
            synth_back = env.run_recognition(
                "UtilsOCR", synth_frame, _build_utils_ocr_override([4, 12, 185, 88], expected)
            )
            if _ref_goback_is_valid_back_hit(synth_back):
                pending_back_res = synth_back
                state = "ReconfirmAndClickBack"
                continue
            synth_loading = env.run_recognition(
                "UtilsOCR", synth_frame, _build_utils_ocr_override([9, 572, 522, 148], ["LOADING"])
            )
            if _get_best_result(synth_loading) is not None:
                state = "WaitLoading"
                continue
            state = "Succeeded"
            continue

        if state == "WaitLoading":
            if not env.sleep_probe(probe_attempt):
                state = "Failed"
                continue
            probe_attempt += 1
            settle_rechecks = 0
            state = "CaptureAndInspect"
            continue

        if state == "ReconfirmAndClickBack":
            back_res = pending_back_res
            pending_back_res = None
            if real_img:
                if not env.sleep_stoppable_ms(250):
                    state = "Failed"
                    continue
                confirm_image = env.capture_screen() or env.get_cached_image()
                if confirm_image is not None and confirm_image.is_real_image(100) and confirm_image.is_homepage_yellow:
                    state = "Succeeded"
                    continue
                if confirm_image is not None:
                    confirm_loading = env.run_recognition(
                        "UtilsOCR", confirm_image, _build_utils_ocr_override([9, 572, 522, 148], ["LOADING"])
                    )
                    if _get_best_result(confirm_loading) is not None:
                        state = "WaitLoading"
                        continue
                    confirm_back = env.run_recognition(
                        "UtilsOCR", confirm_image, _build_utils_ocr_override([4, 12, 185, 88], expected)
                    )
                    if not _ref_goback_is_valid_back_hit(confirm_back):
                        settle_rechecks = 0
                        state = "CaptureAndInspect"
                        continue
                    back_res = confirm_back
            click_box = _extract_hit_box(back_res)
            if not env.click_box(click_box):
                state = "Failed"
                continue
            clicks += 1
            probe_attempt = 0
            settle_rechecks = 0
            if real_img and not env.sleep_stoppable_ms(600):
                state = "Failed"
                continue
            state = "CaptureAndInspect"
            continue

        if state == "DismissModal":
            assert current_image is not None
            matched_node, dismissed = _ref_goback_dismiss_known_modal(env, current_image)
            if matched_node is not None:
                modal_attempts += 1
                if dismissed:
                    probe_attempt = 0
                    settle_rechecks = 0
                    if not env.sleep_stoppable_ms(600):
                        state = "Failed"
                        continue
                    state = "CaptureAndInspect"
                    continue
            state = "SettleRecheck"
            continue

        if state == "SettleRecheck":
            if settle_rechecks < 2:
                settle_rechecks += 1
                if not env.sleep_stoppable_ms(350):
                    state = "Failed"
                    continue
                state = "CaptureAndInspect"
            else:
                state = "Failed"

    return state == "Succeeded"


def _ref_team_parse_number(raw_param: str) -> int:
    if not raw_param or not raw_param.strip():
        return 0
    try:
        parsed = json.loads(raw_param)
        if isinstance(parsed, bool):
            return 0
        if isinstance(parsed, int):
            return parsed
        if isinstance(parsed, float):
            return int(parsed)
        if isinstance(parsed, str):
            return int(parsed.strip())
    except Exception:
        try:
            return int(raw_param.strip())
        except ValueError:
            return 0
    return 0


def _ref_is_team_modal_open(env: RefWave2Env) -> tuple[bool, RefFrame | None]:
    image = env.capture_screen() or env.get_cached_image()
    if image is None:
        return (False, None)
    close_res = env.run_recognition("Global.TeamSelectClose", image)
    if close_res.hit:
        return (True, image)
    x_res = env.run_recognition(
        "UtilsTemplateMatch",
        image,
        json.dumps(
            {
                "UtilsTemplateMatch": {
                    "recognition": {"param": {"template": "fight/team_exist.png", "threshold": 0.8, "roi": [998, 4, 277, 196]}}
                }
            }
        ),
    )
    if _is_recognition_hit(x_res):
        return (True, image)
    row_res = env.run_recognition("UtilsOCR", image, _build_utils_ocr_override([45, 185, 220, 480], [r"Team\s*\d+", r"TEAM\s*\d+"]))
    for r in row_res.filtered_results:
        if _TEAM_NUMBER_RE.search(r.text):
            return (True, image)
    return (False, image)


def _ref_open_team_modal(env: RefWave2Env) -> bool:
    already_open, image = _ref_is_team_modal_open(env)
    if already_open:
        return True
    if image is not None and image.is_real_image(1):
        for wait_idx in range(4):
            load_res = env.run_recognition("UtilsOCR", image, _build_utils_ocr_override([9, 572, 522, 148], ["LOADING"]))
            if _get_best_result(load_res) is None:
                break
            if not env.sleep_probe(wait_idx):
                return False
            already_open, image = _ref_is_team_modal_open(env)
            if already_open:
                return True
    for click_try in range(2):
        opened_btn = env.run_task("UtilsOCR")
        if not opened_btn:
            if image is not None and image.is_real_image(1):
                cur_img = env.capture_screen() or env.get_cached_image()
                if cur_img is not None:
                    rank_res = env.run_recognition(
                        "UtilsOCR", cur_img, _build_utils_ocr_override([40, 165, 110, 545], ["RANK", "Rank"])
                    )
                    if _get_best_result(rank_res) is not None:
                        return False
            if not env.sleep_probe(click_try, [350]):
                return False
            continue
        for poll_idx in range(5):
            if not env.sleep_probe(poll_idx, [350, 350, 400]):
                return False
            opened, _ = _ref_is_team_modal_open(env)
            if opened:
                return True
    return False


def _ref_run_team_select(env: RefWave2Env, step: dict[str, Any]) -> bool:
    team_num = _ref_team_parse_number(str(step.get("custom_action_param") or ""))
    if team_num <= 0 or team_num > 15:
        return True
    if not _ref_open_team_modal(env):
        if not env.is_stopping:
            env.run_task("Global.GoBackToHomePage")
        return False

    seen_windows: set[str] = set()
    for _ in range(10):
        if env.is_stopping:
            return False
        frame = env.capture_screen() or env.get_cached_image()
        if frame is None:
            if not env.is_stopping:
                env.run_task("Global.GoBackToHomePage")
            return False
        team_list = env.run_recognition(
            "UtilsOCR", frame, _build_utils_ocr_override([45, 185, 220, 480], [r"Team\s*\d+", r"TEAM\s*\d+"])
        )
        visible_nums: list[int] = []
        target_row: RefOcrItem | None = None
        for row in team_list.filtered_results:
            m = _TEAM_NUMBER_RE.search(row.text.strip())
            if not m:
                continue
            num = int(m.group(1))
            visible_nums.append(num)
            if num == team_num:
                target_row = row
                break
        if target_row is not None and _is_positive_rect(target_row.box):
            tx = min(1180, target_row.box[0] + 1000)
            ty = target_row.box[1] + max(10, target_row.box[3] // 2)
            click_box = [tx, ty, 60, 30]
            if not env.click_box(click_box):
                if not env.is_stopping:
                    env.run_task("Global.GoBackToHomePage")
                return False
            if not _ref_execute_close_team_select(env):
                if not env.is_stopping:
                    env.run_task("Global.GoBackToHomePage")
                return False
            return True

        sorted_unique = sorted(set(visible_nums))
        window_sig = ",".join(str(n) for n in sorted_unique)
        scroll_up = bool(sorted_unique) and sorted_unique[0] > team_num
        if window_sig and window_sig in seen_windows and len(seen_windows) >= 2:
            break
        if window_sig:
            seen_windows.add(window_sig)
        env.run_action("UtilsSwipe", [45, 185, 220, 480])
        if not env.sleep_probe(0, [350]):
            return False

    if not env.is_stopping:
        env.run_task("Global.GoBackToHomePage")
    return False


def _ref_wm_normalize_ocr(text: str | None) -> str:
    return (text or "").strip().strip('"').strip("'").replace(" ", "")


def _ref_wm_extract_progress(text: str | None) -> tuple[int, int] | None:
    normalized = _ref_wm_normalize_ocr(text).replace("／", "/")
    if "/" not in normalized:
        return None
    matches = _ANY_DIGITS_RE.findall(normalized)
    if len(matches) < 2:
        return None
    return (int(matches[0]), int(matches[1]))


def _ref_wm_pick_mission_info(mission_item: RefOcrItem, ocr_results: list[RefOcrItem]) -> tuple[int, int] | None:
    mx, my = mission_item.box[0], mission_item.box[1]
    best_progress: tuple[int, int] | None = None
    best_cost: int | None = None
    for info in ocr_results:
        if info is mission_item:
            continue
        info_text = _ref_wm_normalize_ocr(info.text)
        if not info_text or info_text in ("進行度", "进行度"):
            continue
        if any(tok in info_text for tok in ("期限", "小时", "分鐘", "分钟")):
            continue
        dx = info.box[0] - mx
        dy = info.box[1] - my
        if dx < 50 or dx > 420 or dy < -20 or dy > 140:
            continue
        progress = _ref_wm_extract_progress(info_text)
        if progress is None:
            continue
        cost = abs(dx - 180) + abs(dy - 55) * 4
        if best_cost is None or cost < best_cost:
            best_cost = cost
            best_progress = progress
    return best_progress


def _ref_run_weekly_mission(env: RefWave2Env, step: dict[str, Any]) -> bool:
    raw = str(step.get("custom_action_param") or "")
    node = str(step.get("node_name") or "")
    mode = ""
    if raw.strip():
        try:
            parsed = json.loads(raw)
            if isinstance(parsed, dict) and isinstance(parsed.get("mode"), str) and parsed["mode"].strip():
                mode = parsed["mode"].strip()
        except Exception:
            pass
    if not mode:
        mode = {
            "CheckWeeklyMissions.Record": "record",
            "CheckWeeklyMissions.AllCompleted": "all_completed",
        }.get(node, "")

    def detect_screen_lang() -> str:
        cached = _normalize_language_code(env.session.current_lang)
        if cached in _WEEKLY_MISSION_TEMPLATES:
            return cached
        return _detect_language(env, [481, 19, 777, 613])

    if mode == "record":
        raw_saved = (env.state_root.get("HAA") or {}).get("weekly_missions")
        saved: dict[str, dict[str, Any]] = {}
        if isinstance(raw_saved, dict):
            for k, v in raw_saved.items():
                if isinstance(v, dict) and all(fld in v for fld in ("current", "target", "completed")):
                    saved[k] = dict(v)

        lang = detect_screen_lang()
        template_list = _WEEKLY_MISSION_TEMPLATES.get(lang)
        if not template_list:
            return False

        mission_data: dict[str, dict[str, Any]] = {
            title: {"current": 0, "target": tgt, "completed": False}
            for title, tgt in template_list
        }
        if saved:
            state_lang = _classify_text_list_language(list(saved.keys()))
            old_templates = _WEEKLY_MISSION_TEMPLATES.get(state_lang)
            if old_templates:
                for (old_k, _), (new_k, _) in zip(old_templates, template_list):
                    if old_k in saved:
                        mission_data[new_k] = dict(saved[old_k])
            else:
                for title, _ in template_list:
                    if title in saved:
                        mission_data[title] = dict(saved[title])

        last_fp: list[str] | None = None
        empty_attempts = 0
        for _ in range(30):
            if env.is_stopping:
                return False
            frame = env.capture_screen() or env.get_cached_image()
            mission_res = (
                env.run_recognition(
                    "UtilsOCR",
                    frame,
                    _build_utils_ocr_override([516, 172, 586, 450], expected=None, order_by="Vertical"),
                )
                if frame is not None
                else None
            )
            ocr_results = (
                mission_res.all_results
                if mission_res and mission_res.all_results
                else (mission_res.filtered_results if mission_res else [])
            )
            current_fp: list[str] = []
            for title, _ in template_list:
                norm_title = _ref_wm_normalize_ocr(title)
                best_match: RefOcrItem | None = None
                for item in ocr_results:
                    if norm_title in _ref_wm_normalize_ocr(item.text):
                        if best_match is None or item.score > best_match.score:
                            best_match = item
                if best_match is None:
                    continue
                current_fp.append(title)
                progress = _ref_wm_pick_mission_info(best_match, ocr_results)
                if progress is not None:
                    cur, tgt = progress
                    mission_data[title] = {"current": cur, "target": tgt, "completed": cur >= tgt}

            if not current_fp:
                empty_attempts += 1
                if empty_attempts >= 3:
                    return False
                if not env.sleep_probe(empty_attempts - 1):
                    return False
                continue

            empty_attempts = 0
            if last_fp is not None and current_fp == last_fp:
                support_key = template_list[0][0]
                env.session.show_support = bool(mission_data[support_key]["completed"])
                env.state_root.setdefault("HAA", {})["weekly_missions"] = mission_data
                return True

            last_fp = current_fp
            if not env.run_action("UtilsSwipe", [516, 172, 586, 450]):
                return False
            if not env.sleep_probe(0):
                return False
        return False

    if mode == "all_completed":
        lang = detect_screen_lang()
        template_list = _WEEKLY_MISSION_TEMPLATES.get(lang)
        if not template_list:
            return False
        mission_data = {
            title: {"current": tgt, "target": tgt, "completed": True}
            for title, tgt in template_list
        }
        env.session.show_support = True
        env.state_root.setdefault("HAA", {})["weekly_missions"] = mission_data
        return True

    return True


def _quest_expand_text_variants(text: str) -> list[str]:
    variants = [text]
    for left, right in _QUEST_TEXT_VARIANT_PAIRS:
        expanded: list[str] = []
        for val in variants:
            for cand in (val, val.replace(left, right), val.replace(right, left)):
                if cand not in expanded:
                    expanded.append(cand)
        variants = expanded
    return variants


def _quest_normalize_brackets(items: list[str]) -> list[str]:
    out: list[str] = []
    for item in items:
        if not item:
            continue
        for v in _quest_expand_text_variants(item):
            if v not in out:
                out.append(v)
    return out


def _quest_read_str_or_list(val: Any) -> list[str]:
    if isinstance(val, str):
        return [val] if val else []
    if isinstance(val, list):
        return [x for x in val if isinstance(x, str) and x]
    return []


def _quest_matches_difficulty(res_text: str, difficulty_candidates: list[str]) -> bool:
    for variant in _quest_expand_text_variants(res_text):
        for diff in difficulty_candidates:
            if diff in variant:
                return True
    return False


def _quest_row_text_for_result(res: RefOcrItem, all_results: list[RefOcrItem]) -> str:
    base = res.text.strip()
    if not _is_positive_rect(res.box) or not all_results:
        return base
    rx = res.box[0]
    ry_center = res.box[1] + res.box[3] / 2.0
    fragments: list[tuple[int, str]] = []
    for other in all_results:
        otext = other.text.strip()
        if not otext or not _is_positive_rect(other.box):
            continue
        oy_center = other.box[1] + other.box[3] / 2.0
        if abs(oy_center - ry_center) <= 22.0 and other.box[0] >= rx - 15:
            fragments.append((other.box[0], otext))
    if not fragments:
        return base
    fragments.sort(key=lambda pair: pair[0])
    merged = "".join(t for _, t in fragments).strip()
    return merged if merged else base


def _quest_find_matching_result(
    ocr_res: RefRecognitionDetail | None,
    difficulty_candidates: list[str],
) -> tuple[RefOcrItem, str] | None:
    if ocr_res is None or not ocr_res.filtered_results:
        return None
    all_res = ocr_res.all_results if ocr_res.all_results else ocr_res.filtered_results
    for res in ocr_res.filtered_results:
        res_text = res.text.strip()
        if _quest_matches_difficulty(res_text, difficulty_candidates):
            return (res, res_text)
    for res in ocr_res.filtered_results:
        res_text = res.text.strip()
        row_text = _quest_row_text_for_result(res, all_res)
        if row_text != res_text and _quest_matches_difficulty(row_text, difficulty_candidates):
            return (res, row_text)
    return None


def _quest_snapshot_texts(ocr_res: RefRecognitionDetail | None) -> str:
    if ocr_res is None:
        return ""
    items = ocr_res.all_results if ocr_res.all_results else ocr_res.filtered_results
    return "\x1f".join(r.text.strip() for r in items)


def _ref_run_quest_select(env: RefWave2Env, step: dict[str, Any]) -> bool:
    def consume_ap_allows_enter() -> bool:
        goal_mode, target_ap = _resolve_wave2_challenge_goal(env)
        if goal_mode != "consume_ap":
            return True
        consumed = max(0, env.session.consumed_ap)
        stage_cost = max(0, env.session.stage_ap_cost)
        return not _should_stop_consume_ap(target_ap, consumed, stage_cost)

    def recognize_quests(expected: list[str]) -> RefRecognitionDetail | None:
        image = env.capture_screen() or env.get_cached_image()
        if image is None:
            return None
        return env.run_recognition(
            "UtilsOCR",
            image,
            _build_utils_ocr_override([494, 3, 779, 671], expected, order_by="Vertical"),
        )

    def extract_row_ap_cost(ocr_res: RefRecognitionDetail | None, selected_box: list[int]) -> int:
        has_box = _is_positive_rect(selected_box)
        box_y = selected_box[1] if has_box else None
        box_h = selected_box[3] if has_box else 40
        items = (
            ocr_res.all_results
            if ocr_res and ocr_res.all_results
            else (ocr_res.filtered_results if ocr_res else [])
        )
        best_cost: int | None = None
        best_dist: float | None = None
        for item in items:
            cost = _parse_stage_ap_cost(item.text)
            if cost is None:
                continue
            if box_y is None or not _is_positive_rect(item.box):
                return cost
            iy_center = item.box[1] + item.box[3] / 2.0
            if (box_y - 15) <= iy_center <= (box_y + box_h + 70):
                dist = abs(iy_center - (box_y + box_h / 2.0))
                if best_dist is None or dist < best_dist:
                    best_dist = dist
                    best_cost = cost
        if best_cost is not None:
            return best_cost
        if box_y is None or env.is_stopping:
            return 0
        frame = env.get_cached_image()
        if frame is None or not frame.is_standard_720p():
            return 0
        row_y = max(0, box_y - 10)
        row_h = min(720 - row_y, max(85, box_h + 65))
        row_ocr = env.run_recognition("UtilsOCR", frame, _build_utils_ocr_override([494, row_y, 779, row_h], [""]))
        row_items = row_ocr.all_results if row_ocr.all_results else row_ocr.filtered_results
        for item in row_items:
            cost = _parse_stage_ap_cost(item.text)
            if cost is not None:
                return cost
        return 0

    def select_matched_quest(folder_name: list[str], item: RefOcrItem, matched_text: str, ocr_res: RefRecognitionDetail) -> bool:
        env.session.current_quest_name = f"{' '.join(folder_name)} {matched_text}".strip()
        env.session.stage_ap_cost = extract_row_ap_cost(ocr_res, item.box)
        _seed_session_ap_from_resources(env)
        if not consume_ap_allows_enter():
            return False
        env.click_box(item.box)
        return True

    if not consume_ap_allows_enter():
        return False

    raw = str(step.get("custom_action_param") or "")
    if not raw.strip():
        return False
    try:
        parsed_obj = json.loads(raw)
    except Exception:
        return False
    if not isinstance(parsed_obj, dict):
        return False

    folder_name = _quest_normalize_brackets(_quest_read_str_or_list(parsed_obj.get("name")))
    raw_diff_inputs = _quest_read_str_or_list(parsed_obj.get("difficulty"))
    if len(raw_diff_inputs) == 1:
        single = raw_diff_inputs[0].strip()
        m_num = _NUMERIC_DIFF_SHORTHAND_RE.match(single)
        if m_num:
            n = m_num.group(1)
            raw_diff_inputs = [f"（{n}）", f"({n})", single]
        elif single in ("初", "中", "上"):
            raw_diff_inputs = [single + "級"]

    difficulty_candidates = _quest_normalize_brackets(raw_diff_inputs)
    tile_mode = len(difficulty_candidates) == 0
    if not folder_name and not difficulty_candidates:
        return False

    # Smart scroll-to-top probe
    early_hit: RefRecognitionDetail | None = None
    prev_snapshot: str | None = None
    for idx in range(3 if tile_mode else 5):
        if env.is_stopping:
            break
        probe = recognize_quests(folder_name)
        if tile_mode:
            if _get_best_result(probe) is not None:
                early_hit = probe
                break
        elif probe is not None and _quest_find_matching_result(probe, difficulty_candidates) is not None:
            early_hit = probe
            break
        snap = _quest_snapshot_texts(probe)
        if idx > 0 and snap and snap == prev_snapshot:
            break
        prev_snapshot = snap
        env.run_action("UtilsSwipe", [494, 3, 779, 671])

    if early_hit is not None:
        if tile_mode:
            best = _get_best_result(early_hit)
            if best is not None:
                return select_matched_quest(folder_name, best, best.text, early_hit)
        else:
            matched_early = _quest_find_matching_result(early_hit, difficulty_candidates)
            if matched_early is not None:
                return select_matched_quest(folder_name, matched_early[0], matched_early[1], early_hit)

    i = 0
    prev_empty_snapshot: str | None = None
    empty_stall_count = 0
    while i < 30 and not tile_mode:
        if env.is_stopping:
            return False
        get_quest = recognize_quests(folder_name)
        results = get_quest.filtered_results if get_quest else []
        if results:
            prev_empty_snapshot = None
            empty_stall_count = 0
            matched = _quest_find_matching_result(get_quest, difficulty_candidates)
            if matched is not None and get_quest is not None:
                return select_matched_quest(folder_name, matched[0], matched[1], get_quest)
            if len(results) == 1 and results[0].box[0] <= 700:
                header = results[0]
                result_to_expand: RefOcrItem | None = header
                if header.box[1] >= 450:
                    env.run_action("UtilsSwipe", [494, 3, 779, 671])
                    probed = recognize_quests(folder_name)
                    probed_res = probed.filtered_results if probed else []
                    if probed_res:
                        probed_match = _quest_find_matching_result(probed, difficulty_candidates)
                        if probed_match is not None and probed is not None:
                            return select_matched_quest(folder_name, probed_match[0], probed_match[1], probed)
                        result_to_expand = probed_res[0] if (len(probed_res) == 1 and probed_res[0].box[0] <= 700) else None
                    else:
                        result_to_expand = None
                if result_to_expand is not None:
                    env.click_box(result_to_expand.box)
                    i += 1
                    continue
            elif len(results) == 1:
                env.run_action("UtilsSwipe", [494, 3, 779, 671])
                after = recognize_quests(folder_name)
                after_res = after.filtered_results if after else []
                if len(after_res) == 1:
                    for r in after_res:
                        env.click_box(r.box)
            else:
                last_len = len(results)
                env.run_action("UtilsSwipe", [494, 3, 779, 671])
                up_quest = recognize_quests(folder_name)
                if up_quest is not None:
                    swipe_match = _quest_find_matching_result(up_quest, difficulty_candidates)
                    if swipe_match is not None:
                        return select_matched_quest(folder_name, swipe_match[0], swipe_match[1], up_quest)
                    if last_len > len(up_quest.filtered_results):
                        env.run_action("UtilsSwipe", [494, 3, 779, 671])
                        i += 1
                        continue
            env.run_action("UtilsSwipe", [494, 3, 779, 671])
        else:
            empty_snap = _quest_snapshot_texts(get_quest)
            if empty_snap and empty_snap == prev_empty_snapshot:
                empty_stall_count += 1
                if empty_stall_count >= 2:
                    return False
            else:
                empty_stall_count = 0
            prev_empty_snapshot = empty_snap
            env.run_action("UtilsSwipe", [494, 3, 779, 671])
        i += 1

    while i < 30 and tile_mode:
        if env.is_stopping:
            return False
        get_quest = recognize_quests(folder_name)
        best = _get_best_result(get_quest)
        if best is not None and get_quest is not None:
            return select_matched_quest(folder_name, best, best.text, get_quest)
        env.run_action("UtilsSwipe", [494, 3, 779, 671])
        i += 1

    return False


WAVE2A_REF_HANDLERS = {
    "CloseTeamSelect": _ref_run_close_team_select,
    "GoBack": _ref_run_go_back,
    "QuestSelect": _ref_run_quest_select,
    "TeamSelect": _ref_run_team_select,
    "WeeklyMission": _ref_run_weekly_mission,
}


def _dispatch_ref_wave2_action(action_name: str, env: RefWave2Env, step: dict[str, Any]) -> bool:
    handler = WAVE2A_REF_HANDLERS.get(action_name)
    if handler is None:
        raise ValueError(f"Unsupported Wave 2A action (no registered Python reference model): {action_name}")
    return handler(env, step)


def _check_expected_wave2_env(prefix: str, env: RefWave2Env, expected: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "session" in expected and isinstance(expected["session"], dict):
        for k, exp_v in expected["session"].items():
            if not hasattr(env.session, k):
                errors.append(f"{prefix}: unknown session field {k!r}")
                continue
            actual_v = getattr(env.session, k)
            if k == "remaining_ap" and actual_v is None and isinstance(exp_v, int) and not isinstance(exp_v, bool):
                actual_v = -1
            if actual_v != exp_v or (isinstance(actual_v, bool) != isinstance(exp_v, bool)):
                errors.append(f"{prefix}: session.{k} expected {exp_v!r}, got {actual_v!r}")

    if "clicked_boxes" in expected:
        exp_clicks = expected["clicked_boxes"]
        if len(env.clicked_boxes) != len(exp_clicks):
            errors.append(
                f"{prefix}: clicked_boxes count expected {len(exp_clicks)}, got {len(env.clicked_boxes)} "
                f"(expected={exp_clicks!r}, actual={env.clicked_boxes!r})"
            )
        else:
            for idx, (exp_b, act_b) in enumerate(zip(exp_clicks, env.clicked_boxes)):
                if act_b != exp_b:
                    errors.append(f"{prefix}: clicked_boxes[{idx}] expected {exp_b!r}, got {act_b!r}")

    if "weekly_missions" in expected and isinstance(expected["weekly_missions"], dict):
        actual_missions = (env.state_root.get("HAA") or {}).get("weekly_missions")
        if not isinstance(actual_missions, dict):
            errors.append(f"{prefix}: expected weekly_missions in state.json, got {actual_missions!r}")
        else:
            for title, exp_entry in expected["weekly_missions"].items():
                act_entry = actual_missions.get(title)
                if not isinstance(act_entry, dict):
                    errors.append(f"{prefix}: missing weekly mission {title!r}")
                    continue
                for fld in ("current", "target", "completed"):
                    if act_entry.get(fld) != exp_entry.get(fld) or (
                        isinstance(act_entry.get(fld), bool) != isinstance(exp_entry.get(fld), bool)
                    ):
                        errors.append(
                            f"{prefix}: weekly_missions[{title!r}].{fld} expected {exp_entry.get(fld)!r}, "
                            f"got {act_entry.get(fld)!r}"
                        )
    return errors


# ---------------------------------------------------------------------------
# Wave 2B Recognizer Reference Models (TraverseMatch, GroupAvatarInfo)
# ---------------------------------------------------------------------------


def _parse_json_object_param(raw: str) -> tuple[dict[str, Any] | None, bool]:
    if not raw or not raw.strip():
        return (None, False)
    try:
        node = json.loads(raw)
        if isinstance(node, str):
            node = json.loads(node)
        if node is None:
            return (None, False)
        if isinstance(node, dict):
            return (node, False)
        return (None, True)
    except Exception:
        return (None, True)


def _traverse_normalize_char_id(val: Any) -> str | None:
    if val is None or isinstance(val, bool):
        return None
    if isinstance(val, int):
        return f"{val:02d}"
    if isinstance(val, str):
        if not val:
            return None
        return val.zfill(2) if val.isdigit() else val
    return None


def _traverse_resolve_path(raw_path: str | None) -> str | None:
    if not raw_path or not raw_path.strip():
        return None
    p = raw_path.replace("\\", "/").strip()
    while p.startswith("./"):
        p = p[2:]
    for prefix in _TRAVERSE_REMOVABLE_PREFIXES:
        if p.startswith(prefix):
            p = p[len(prefix) :]
            break
    return p


def _traverse_extract_skin(template_str: str) -> str:
    norm = template_str.replace("\\", "/")
    base = norm.rsplit("/", 1)[-1]
    stem = base.rsplit(".", 1)[0] if "." in base else base
    if not stem:
        return ""
    m = _TRAILING_SKIN_RE.search(stem)
    if m:
        return m.group(1).lower()
    for part in reversed(stem.split("_")):
        if _EXACT_SKIN_TOKEN_RE.match(part):
            return part.lower()
    return stem


def _traverse_boxes_similar(a: list[int], b: list[int], threshold: float = 10.0) -> bool:
    cx_a = a[0] + a[2] / 2.0
    cy_a = a[1] + a[3] / 2.0
    cx_b = b[0] + b[2] / 2.0
    cy_b = b[1] + b[3] / 2.0
    return abs(cx_a - cx_b) < threshold and abs(cy_a - cy_b) < threshold


def _traverse_extract_feature_hits(reco: RefRecognitionDetail) -> list[tuple[list[int], int]]:
    hits: list[tuple[list[int], int]] = []
    if reco.raw_detail_json and reco.raw_detail_json.strip():
        try:
            obj = json.loads(reco.raw_detail_json)
            if isinstance(obj, dict) and isinstance(obj.get("filtered"), list) and obj["filtered"]:
                for node in obj["filtered"]:
                    if not isinstance(node, dict):
                        continue
                    box = _parse_box_list(node.get("box"))
                    if box is None:
                        continue
                    raw_cnt = node.get("count")
                    cnt = int(round(raw_cnt)) if isinstance(raw_cnt, (int, float)) and not isinstance(raw_cnt, bool) else 0
                    if cnt == 0 and isinstance(node.get("score"), (int, float)) and not isinstance(node.get("score"), bool):
                        cnt = int(round(node["score"]))
                    hits.append((box, cnt))
                if hits:
                    return hits
        except Exception:
            pass
    for item in reco.filtered_results:
        hits.append((list(item.box), int(round(item.score))))
    return hits


def _traverse_extract_best_box(reco: RefRecognitionDetail) -> list[int] | None:
    if reco.raw_detail_json and reco.raw_detail_json.strip():
        try:
            obj = json.loads(reco.raw_detail_json)
            if isinstance(obj, dict) and isinstance(obj.get("best"), dict):
                b = _parse_box_list(obj["best"].get("box"))
                if b is not None:
                    return b
        except Exception:
            pass
    if reco.box is not None:
        return list(reco.box)
    if reco.filtered_results:
        return list(reco.filtered_results[0].box)
    return None


def _ref_run_traverse_match(
    env: RefWave2BEnv,
    custom_param: str,
) -> tuple[bool, list[int] | None, dict[str, Any] | None]:
    parsed, _ = _parse_json_object_param(custom_param)
    if not isinstance(parsed, dict):
        return (False, None, None)

    char_name = parsed.get("name") if isinstance(parsed.get("name"), str) and parsed.get("name") else None
    char_id = _traverse_normalize_char_id(parsed.get("id"))
    lowstar_mode = False
    ar_mode = False
    ar_name: str | None = None
    char_element: str | None = None
    raw_template_path: str | None = None

    if char_name and not char_id:
        raw_elem = parsed.get("element")
        char_element = raw_elem if isinstance(raw_elem, str) and raw_elem else None
        if char_element and char_element in _TRAVERSE_VALID_ELEMENTS:
            lowstar_mode = True
        else:
            return (False, None, None)

    if lowstar_mode:
        raw_template_path = (env.metadata_lowstar.get(char_name or "") or {}).get(char_element or "")
    elif char_name and char_id:
        p = (env.metadata_characters.get(char_name) or {}).get(char_id)
        if not p or not p.strip():
            return (False, None, None)
        raw_template_path = p
    else:
        ar_mode = True
        ar_node = parsed.get("AR")
        if isinstance(ar_node, dict):
            ar_name = ar_node.get("name") if isinstance(ar_node.get("name"), str) else None
        elif isinstance(ar_node, str):
            ar_name = ar_node
        ar_name = ar_name.strip() if ar_name else None
        if not ar_name:
            return (False, None, None)
        if ar_name not in env.metadata_ar:
            return (False, None, None)
        ar_path = env.metadata_ar[ar_name]
        raw_template_path = ar_path if ar_path else (
            parsed.get("path") if isinstance(parsed.get("path"), str) else None
        )

    resolved_path = _traverse_resolve_path(raw_template_path)
    if not resolved_path:
        return (False, None, None)

    roi_override = _parse_box_list(parsed.get("roi"))

    def build_fm_override(tpl_rel: str) -> str:
        p_obj: dict[str, Any] = {"template": tpl_rel}
        if roi_override is not None:
            p_obj["roi"] = list(roi_override)
        return json.dumps({"UtilsFeatureMatch": {"recognition": {"param": p_obj}}})

    if not ar_mode:
        raw_st = parsed.get("single_target")
        single_target = bool(raw_st) if isinstance(raw_st, (bool, int)) else False
        tpl_files = env.templates.get(resolved_path, [])
        if not tpl_files:
            return (False, None, None)

        min_count = 15 if single_target else 11
        all_hits: list[tuple[str, str, list[int], int]] = []
        for tpl_rel in tpl_files:
            reco = env.run_recognition("UtilsFeatureMatch", env.frame, build_fm_override(tpl_rel))
            if not reco.hit:
                continue
            for box, count in _traverse_extract_feature_hits(reco):
                if count < min_count or box[0] == 0:
                    continue
                all_hits.append((tpl_rel, _traverse_extract_skin(tpl_rel), box, count))
            if single_target and any(h[3] >= 40 for h in all_hits):
                break

        if not all_hits:
            return (False, None, None)

        clusters: list[list[tuple[str, str, list[int], int]]] = []
        for hit in all_hits:
            placed = False
            for cluster in clusters:
                if _traverse_boxes_similar(cluster[0][2], hit[2], 10.0):
                    cluster.append(hit)
                    placed = True
                    break
            if not placed:
                clusters.append([hit])

        results: list[tuple[str, str, list[int], int]] = []
        for cluster in clusters:
            best = cluster[0]
            for cand in cluster[1:]:
                if cand[3] > best[3]:
                    best = cand
            results.append(best)
        results.sort(key=lambda r: r[3], reverse=True)

        if len(results) > 1:
            if single_target:
                top, second = results[0], results[1]
                if top[3] >= 24 and top[3] >= second[3] * 1.6:
                    return (
                        True,
                        list(top[2]),
                        {"skin": top[1], "path": top[0], "name": char_name, "id": char_id, "iffriend": False},
                    )
                return (False, None, None)
            multi_detail: dict[str, Any] = {}
            for idx, r in enumerate(results):
                multi_detail[f"res_{idx}"] = {
                    "skin": r[1],
                    "path": r[0],
                    "box": list(r[2]),
                    "name": char_name,
                    "id": char_id,
                    "count": r[3],
                    "iffriend": False,
                }
            return (True, [0, 0, 1, 1], multi_detail)

        r0 = results[0]
        return (
            True,
            list(r0[2]),
            {"skin": r0[1], "path": r0[0], "name": char_name, "id": char_id, "iffriend": False},
        )

    ar_reco = env.run_recognition("UtilsFeatureMatch", env.frame, build_fm_override(resolved_path))
    if not ar_reco.hit:
        return (False, None, None)
    matched_box = _traverse_extract_best_box(ar_reco)
    if matched_box is None:
        return (False, None, None)
    return (True, matched_box, {"path": resolved_path, "name": ar_name})


def _gai_has_truthy(val: Any) -> bool:
    if val is None or val is False:
        return False
    if val is True:
        return True
    if isinstance(val, (int, float)):
        return val != 0
    if isinstance(val, (str, list, dict)):
        return len(val) > 0
    return True


def _gai_fuzzy_match(text: str, keyword: str, threshold: float = 0.8) -> bool:
    return difflib.SequenceMatcher(None, text or "", keyword or "").ratio() >= threshold


def _gai_is_adjacent_stat_number(label_box: list[int], num_box: list[int]) -> bool:
    dx = num_box[0] - label_box[0]
    dy = num_box[1] - label_box[1]
    return 65 <= dx < 165 and -12 <= dy < 12


def _gai_try_parse_int(text: str | None) -> int | None:
    try:
        return int((text or "").strip())
    except ValueError:
        return None


def _gai_extract_custom_detail(raw_detail_json: str) -> dict[str, Any]:
    if not raw_detail_json or not raw_detail_json.strip():
        return {}
    try:
        root = json.loads(raw_detail_json)
    except Exception:
        return {}
    if not isinstance(root, dict):
        return {}
    best = root.get("best")
    if isinstance(best, dict) and "detail" in best:
        bd = best["detail"]
        if isinstance(bd, dict):
            return bd
        if isinstance(bd, str):
            try:
                parsed_str = json.loads(bd)
                if isinstance(parsed_str, dict):
                    return parsed_str
            except Exception:
                pass
    if isinstance(root.get("detail"), dict):
        return root["detail"]
    return root


def _ref_run_group_avatar_info(
    env: RefWave2BEnv,
    custom_param: str,
) -> tuple[bool, list[int] | None, dict[str, Any] | None]:
    parsed, parse_failed = _parse_json_object_param(custom_param)
    # Fail closed on parse failure or empty filter; never default missing name/id to kyouma/2.
    if parse_failed or not isinstance(parsed, dict):
        return (False, None, None)
    if not _gai_has_truthy(parsed.get("name")) and not _gai_has_truthy(parsed.get("AR")):
        return (False, None, None)

    char_name = parsed.get("name") if isinstance(parsed.get("name"), str) and parsed.get("name") else None
    raw_id = parsed.get("id")
    if isinstance(raw_id, int) and not isinstance(raw_id, bool):
        char_id_key: str | None = str(raw_id)
    elif isinstance(raw_id, str) and raw_id:
        char_id_key = raw_id
    else:
        char_id_key = None

    if char_name is None or char_id_key is None:
        return (False, None, None)

    if any(_gai_has_truthy(parsed.get(k)) for k in ("Level", "ATK", "HP", "Skill")):
        template_type = "A"
    elif any(_gai_has_truthy(parsed.get(k)) for k in ("SLevel", "SATK", "SHP", "SSkill")):
        template_type = "B"
    else:
        template_type = "A"

    traverse_param: dict[str, Any] = {"name": char_name, "id": raw_id}
    traverse_override = json.dumps(
        {
            "TraverseMatch": {
                "recognition": {
                    "type": "Custom",
                    "param": {"custom_recognition": "TraverseMatch", "custom_recognition_param": traverse_param},
                }
            }
        }
    )
    avatar = env.run_recognition("TraverseMatch", env.frame, traverse_override)
    if not avatar.hit or avatar.box is None:
        return (False, None, None)

    avatar_box = list(avatar.box)
    detail_dict = _gai_extract_custom_detail(avatar.raw_detail_json)
    is_multi = avatar_box == [0, 0, 1, 1]

    def compute_card_roi(box: list[int]) -> list[int]:
        return [box[0] - 456, box[1] - 21, 965, 155]

    def create_entry(box: list[int], path: str | None, include_skin: bool, skin: str | None) -> dict[str, Any]:
        is_a = template_type == "A"
        is_b = template_type == "B"

        def opt_or_default(key: str, default_val: int | None) -> Any:
            return parsed[key] if key in parsed and parsed[key] is not None else default_val

        entry: dict[str, Any] = {
            "Level": opt_or_default("Level", 70 if is_a else None),
            "SLevel": opt_or_default("SLevel", 0 if is_b else None),
            "Skill": opt_or_default("Skill", 100 if is_a else None),
            "SSkill": opt_or_default("SSkill", 0 if is_b else None),
            "S.A.Lv": opt_or_default("S.A.Lv", 1),
            "ATK": opt_or_default("ATK", 0 if is_a else None),
            "SATK": opt_or_default("SATK", 0 if is_b else None),
            "HP": opt_or_default("HP", 0 if is_a else None),
            "SHP": opt_or_default("SHP", 0 if is_b else None),
            "AR": {"name": json.loads(json.dumps(parsed.get("AR"))), "matched": True},
            "iffriend": True,
            "path": path,
        }
        if include_skin:
            entry["skin"] = skin
        entry["box"] = list(box)
        return entry

    def fill_ocr(entry: dict[str, Any], card_roi: list[int]) -> None:
        if template_type == "A":
            res = env.run_recognition("UtilsOCR", env.frame, _build_utils_ocr_override(card_roi, [r"\d+"]))
            texts = res.all_results
            nums = res.filtered_results
            for text in texts:
                raw_text = text.text
                low = raw_text.lower()
                if "level" in low or _gai_fuzzy_match(raw_text, "Level", 0.8):
                    for num in nums:
                        if _gai_is_adjacent_stat_number(text.box, num.box):
                            lv = _gai_try_parse_int(num.text.split("/")[0])
                            if lv is not None:
                                entry["Level"] = lv
                            break
                    continue
                if (
                    "skil" in low
                    or ".a.lv" in low
                    or "s.a" in low
                    or _gai_fuzzy_match(raw_text, "Skill/S.A.Lv", 0.8)
                    or _gai_fuzzy_match(raw_text, "SkilI/S.A.Lv", 0.8)
                ):
                    for num in nums:
                        if _gai_is_adjacent_stat_number(text.box, num.box):
                            parts = num.text.split("/")
                            if len(parts) >= 2:
                                sk = _gai_try_parse_int(parts[0])
                                sa = _gai_try_parse_int(parts[1])
                                if sk is not None and sa is not None:
                                    entry["Skill"] = sk
                                    entry["S.A.Lv"] = sa
                            break
                    continue
                if "hp" in low or _gai_fuzzy_match(raw_text, "HP", 0.8):
                    for num in nums:
                        if _gai_is_adjacent_stat_number(text.box, num.box):
                            hp = _gai_try_parse_int(num.text)
                            if hp is not None:
                                entry["HP"] = hp
                            break
                    continue
                if "atk" in low or _gai_fuzzy_match(raw_text, "ATK", 0.8):
                    for num in nums:
                        if _gai_is_adjacent_stat_number(text.box, num.box):
                            atk = _gai_try_parse_int(num.text)
                            if atk is not None:
                                entry["ATK"] = atk
                            break
        elif template_type == "B":
            seed_roi = [card_roi[0] + 895, card_roi[1] + 15, card_roi[2] - 895, card_roi[3] - 15]
            res = env.run_recognition("UtilsOCR", env.frame, _build_utils_ocr_override(seed_roi, [r"\d+"]))
            if not res.filtered_results:
                return
            sorted_nums = sorted(res.filtered_results, key=lambda x: x.box[1])
            for idx, field_name in enumerate(("SLevel", "SSkill", "SHP", "SATK")):
                if idx < len(sorted_nums):
                    val = _gai_try_parse_int(sorted_nums[idx].text)
                    if val is not None:
                        entry[field_name] = val

    def fill_ar(entry: dict[str, Any], char_box: list[int], card_roi: list[int]) -> None:
        ar_raw = parsed.get("AR")
        if not _gai_has_truthy(ar_raw):
            return
        if isinstance(ar_raw, dict):
            ar_name = ar_raw.get("name") if isinstance(ar_raw.get("name"), str) else None
        elif isinstance(ar_raw, str):
            ar_name = ar_raw
        else:
            ar_name = None

        target_roi = [char_box[0] + 116, char_box[1] - 6, 128, 124] if char_box[2] > 1 else card_roi
        rx = max(0, target_roi[0])
        ry = max(0, target_roi[1])
        rw = max(1, min(1280 - rx, target_roi[2]))
        rh = max(1, min(720 - ry, target_roi[3]))
        ar_override = json.dumps(
            {
                "TraverseMatch": {
                    "recognition": {
                        "type": "Custom",
                        "param": {
                            "custom_recognition": "TraverseMatch",
                            "custom_recognition_param": {"AR": {"name": ar_name}, "roi": [rx, ry, rw, rh]},
                        },
                    }
                }
            }
        )
        ar_res = env.run_recognition("TraverseMatch", env.frame, ar_override)
        matched = ar_res.hit and ar_res.box is not None
        entry["AR"] = {"name": ar_name, "matched": matched}

    if is_multi:
        multi_output: dict[str, Any] = {}
        for res_key, res_val in detail_dict.items():
            if not res_key.startswith("res_") or not isinstance(res_val, dict):
                continue
            res_box = _parse_box_list(res_val.get("box")) or [0, 0, 1, 1]
            card_roi = compute_card_roi(res_box)
            path = res_val.get("path") if isinstance(res_val.get("path"), str) else None
            skin = res_val.get("skin") if isinstance(res_val.get("skin"), str) else None
            entry = create_entry(res_box, path, include_skin=True, skin=skin)
            fill_ocr(entry, card_roi)
            fill_ar(entry, res_box, card_roi)
            multi_output[res_key] = entry
        return (True, [0, 0, 1, 1], {char_name: {char_id_key: multi_output}})

    card_roi = compute_card_roi(avatar_box)
    path = detail_dict.get("path") if isinstance(detail_dict.get("path"), str) else None
    entry = create_entry(avatar_box, path, include_skin=False, skin=None)
    fill_ocr(entry, card_roi)
    fill_ar(entry, avatar_box, card_roi)
    return (True, card_roi, {char_name: {char_id_key: {"res_0": entry}}})


WAVE2B_REF_HANDLERS = {
    "GroupAvatarInfo": _ref_run_group_avatar_info,
    "TraverseMatch": _ref_run_traverse_match,
}


def _dispatch_ref_wave2b_recognizer(
    handler_name: str,
    env: RefWave2BEnv,
    custom_param: str,
) -> tuple[bool, list[int] | None, dict[str, Any] | None]:
    handler = WAVE2B_REF_HANDLERS.get(handler_name)
    if handler is None:
        raise ValueError(f"Unsupported Wave 2B recognizer (no registered Python reference model): {handler_name}")
    return handler(env, custom_param)


def _compare_json_equivalent(expected: Any, actual: Any, path: str) -> list[str]:
    if expected is None:
        return [] if actual is None else [f"{path}: expected None, got {actual!r}"]
    if actual is None:
        return [f"{path}: expected {expected!r}, got None"]
    if isinstance(expected, bool) or isinstance(actual, bool):
        if isinstance(expected, bool) and isinstance(actual, bool) and expected == actual:
            return []
        return [f"{path}: expected {expected!r}, got {actual!r}"]
    if isinstance(expected, dict):
        if not isinstance(actual, dict):
            return [f"{path}: expected dict, got {actual!r}"]
        errs: list[str] = []
        exp_keys = set(expected.keys())
        act_keys = set(actual.keys())
        for missing in sorted(exp_keys - act_keys):
            errs.append(f"{path}: missing key {missing!r}")
        for extra in sorted(act_keys - exp_keys):
            errs.append(f"{path}: unexpected key {extra!r}")
        for k in sorted(exp_keys & act_keys):
            errs.extend(_compare_json_equivalent(expected[k], actual[k], f"{path}.{k}"))
        return errs
    if isinstance(expected, list):
        if not isinstance(actual, list):
            return [f"{path}: expected list, got {actual!r}"]
        if len(expected) != len(actual):
            return [f"{path}: list length expected {len(expected)}, got {len(actual)}"]
        errs = []
        for idx, (ev, av) in enumerate(zip(expected, actual)):
            errs.extend(_compare_json_equivalent(ev, av, f"{path}[{idx}]"))
        return errs
    if expected != actual:
        return [f"{path}: expected {expected!r}, got {actual!r}"]
    return []


# ---------------------------------------------------------------------------
# Gate validation functions
# ---------------------------------------------------------------------------


def _extract_class_handler_names(cs_text: str) -> dict[str, str]:
    """Extracts (ClassName -> HandlerName) pairs from a C# source file, supporting multiple classes per file."""
    class_matches = list(_CLASS_DEF_RE.finditer(cs_text))
    const_matches = list(_HANDLER_NAME_CONST_RE.finditer(cs_text))
    mapping: dict[str, str] = {}
    for cm in const_matches:
        h_name = cm.group(1)
        owner = ""
        for cls_m in class_matches:
            if cls_m.start() < cm.start():
                owner = cls_m.group(1)
            else:
                break
        if owner:
            mapping[owner] = h_name
        else:
            mapping[h_name] = h_name
    return mapping


def discover_registered_native_handlers(repo_root: Path) -> set[str]:
    """Extracts registered native handler names from Actions/, Recognizers/, NativeAgentCatalog.cs, and Wave* files."""
    native_root = repo_root / "src" / "Haa.Engine.NativeAgent"
    class_to_handler: dict[str, str] = {}
    handlers: set[str] = set()

    for sub_dir_name in ("Actions", "Recognizers"):
        sub_dir = native_root / sub_dir_name
        if not sub_dir.is_dir():
            continue
        for cs_file in sorted(sub_dir.glob("*.cs")):
            text = cs_file.read_text(encoding="utf-8")
            extracted = _extract_class_handler_names(text)
            for cls_name, h_name in extracted.items():
                class_to_handler[cls_name] = h_name
                handlers.add(h_name)

    catalog_files: list[Path] = []
    catalog_cs = native_root / "NativeAgentCatalog.cs"
    if catalog_cs.is_file():
        catalog_files.append(catalog_cs)
    for pattern in (
        "Wave*NativeAgentRegistration.cs",
        "Wave*NativeAgentModule.cs",
        "Wave*NativeHandlerModule.cs",
        "Wave*RecognizerModule.cs",
    ):
        for f in sorted(native_root.glob(pattern)):
            if f not in catalog_files:
                catalog_files.append(f)

    for reg_file in catalog_files:
        text = reg_file.read_text(encoding="utf-8")
        for cls_ref in _REG_HANDLER_REF_RE.findall(text):
            if cls_ref in class_to_handler:
                handlers.add(class_to_handler[cls_ref])
        for literal_name in _DESCRIPTOR_LITERAL_RE.findall(text):
            handlers.add(literal_name)

    return handlers


def validate_manifest(repo_root: Path, manifest_path: Path) -> tuple[dict[str, Any] | None, list[str]]:
    errors: list[str] = []
    if not manifest_path.is_file():
        return None, [f"Golden manifest not found: {manifest_path}"]
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        return None, [f"Failed to parse manifest {manifest_path}: {exc}"]

    if not isinstance(manifest, dict):
        return None, ["Manifest root must be a JSON object"]
    if manifest.get("schema") != MANIFEST_SCHEMA:
        errors.append(f"Manifest schema mismatch: expected {MANIFEST_SCHEMA!r}, got {manifest.get('schema')!r}")

    legacy_repo = manifest.get("legacy_repo")
    if not isinstance(legacy_repo, dict):
        errors.append("Manifest missing 'legacy_repo' object")
    else:
        if not isinstance(legacy_repo.get("name"), str) or not legacy_repo["name"].strip():
            errors.append("Manifest legacy_repo.name must be non-empty")
        sha = legacy_repo.get("commit_sha")
        if not isinstance(sha, str) or not _COMMIT_SHA_RE.match(sha):
            errors.append(f"Manifest legacy_repo.commit_sha invalid: {sha!r} (expected 40 lowercase hex chars)")

    shared = manifest.get("shared_fixtures")
    if not isinstance(shared, dict):
        errors.append("Manifest missing 'shared_fixtures' object")
    else:
        for key, expected_schema in (
            ("support_rules", SUPPORT_RULES_SCHEMA),
            ("support_replay", SUPPORT_REPLAY_SCHEMA),
            ("support_replay_jsonl", SUPPORT_REPLAY_JSONL_SCHEMA),
        ):
            entry = shared.get(key)
            if not isinstance(entry, dict):
                errors.append(f"Manifest shared_fixtures.{key} missing")
                continue
            rel = entry.get("path")
            decl_schema = entry.get("schema")
            decl_hash = entry.get("sha256")
            if decl_schema != expected_schema:
                errors.append(
                    f"Manifest shared_fixtures.{key}.schema expected {expected_schema!r}, got {decl_schema!r}"
                )
            if not isinstance(rel, str) or not rel:
                errors.append(f"Manifest shared_fixtures.{key}.path missing")
                continue
            fpath = (repo_root / rel).resolve()
            if not fpath.is_file():
                errors.append(f"Shared fixture file missing: {rel}")
                continue
            actual_hash = sha256_file(fpath)
            if not isinstance(decl_hash, str) or not _SHA256_RE.match(decl_hash):
                errors.append(f"Shared fixture {key} has invalid sha256: {decl_hash!r}")
            elif actual_hash != decl_hash:
                errors.append(
                    f"Shared fixture {key} ({rel}) sha256 mismatch: manifest={decl_hash}, actual={actual_hash}"
                )
            if expected_schema == SUPPORT_REPLAY_JSONL_SCHEMA:
                _, parse_errs = parse_support_replay_jsonl(fpath)
                errors.extend(parse_errs)
            else:
                try:
                    fdata = json.loads(fpath.read_text(encoding="utf-8"))
                    if fdata.get("schema") != expected_schema:
                        errors.append(
                            f"Shared fixture {rel} schema expected {expected_schema!r}, got {fdata.get('schema')!r}"
                        )
                except (OSError, json.JSONDecodeError) as exc:
                    errors.append(f"Failed to parse shared fixture {rel}: {exc}")

    waves = manifest.get("waves")
    if not isinstance(waves, list) or not waves:
        errors.append("Manifest 'waves' must be a non-empty list")
        return manifest, errors

    active_handlers: set[str] = set()
    for wave in waves:
        if not isinstance(wave, dict):
            errors.append("Wave entry must be an object")
            continue
        wid = wave.get("id")
        status = wave.get("status")
        handlers = wave.get("handlers")
        if not isinstance(wid, str) or not wid:
            errors.append("Wave entry missing 'id'")
            continue
        if not isinstance(handlers, list) or not handlers:
            errors.append(f"Wave {wid!r} must declare a non-empty 'handlers' list")
            continue
        for h in handlers:
            if not isinstance(h, dict):
                errors.append(f"Wave {wid!r} handler entry must be an object")
                continue
            h_name = h.get("name")
            rel = h.get("fixture")
            decl_schema = h.get("schema")
            decl_src = h.get("legacy_source")
            decl_hash = h.get("sha256")
            if not isinstance(h_name, str) or not h_name:
                errors.append(f"Wave {wid!r} handler missing 'name'")
                continue
            if status == "active":
                if h_name in active_handlers:
                    errors.append(f"Duplicate active handler in manifest: {h_name!r}")
                active_handlers.add(h_name)
            if not isinstance(rel, str) or not rel:
                errors.append(f"Handler {h_name!r} missing 'fixture' path")
                continue
            fpath = (repo_root / rel).resolve()
            if not fpath.is_file():
                errors.append(f"Handler {h_name!r} fixture file missing: {rel}")
                continue
            actual_hash = sha256_file(fpath)
            if not isinstance(decl_hash, str) or not _SHA256_RE.match(decl_hash):
                errors.append(f"Handler {h_name!r} has invalid sha256: {decl_hash!r}")
            elif actual_hash != decl_hash:
                errors.append(
                    f"Handler {h_name!r} ({rel}) sha256 mismatch: manifest={decl_hash}, actual={actual_hash}"
                )
            try:
                fdata = json.loads(fpath.read_text(encoding="utf-8"))
            except (OSError, json.JSONDecodeError) as exc:
                errors.append(f"Failed to parse handler fixture {rel}: {exc}")
                continue
            if fdata.get("schema") != decl_schema:
                errors.append(f"Fixture {rel} schema mismatch: expected {decl_schema!r}, got {fdata.get('schema')!r}")
            if fdata.get("handler_name") != h_name:
                errors.append(
                    f"Fixture {rel} handler_name mismatch: expected {h_name!r}, got {fdata.get('handler_name')!r}"
                )
            if decl_src and fdata.get("legacy_source") != decl_src:
                errors.append(
                    f"Fixture {rel} legacy_source mismatch: expected {decl_src!r}, got {fdata.get('legacy_source')!r}"
                )
            if not isinstance(fdata.get("cases"), list) or not fdata["cases"]:
                errors.append(f"Fixture {rel} must contain non-empty 'cases'")

    return manifest, errors


def verify_registered_handler_coverage(repo_root: Path, manifest: dict[str, Any]) -> list[str]:
    registered = discover_registered_native_handlers(repo_root)
    if not registered:
        return ["No registered native handlers discovered under src/Haa.Engine.NativeAgent/"]

    manifest_handlers: set[str] = set()
    for wave in manifest.get("waves", []):
        if isinstance(wave, dict) and wave.get("status") == "active":
            for h in wave.get("handlers", []):
                if isinstance(h, dict) and isinstance(h.get("name"), str):
                    manifest_handlers.add(h["name"])

    errors: list[str] = []
    missing_from_manifest = sorted(registered - manifest_handlers)
    if missing_from_manifest:
        errors.append(
            "Registered native handler(s) missing from golden manifest: "
            + ", ".join(missing_from_manifest)
        )
    extra_in_manifest = sorted(manifest_handlers - registered)
    if extra_in_manifest:
        errors.append(
            "Active golden manifest handler(s) not registered in native agent: "
            + ", ".join(extra_in_manifest)
        )
    return errors


def verify_support_rules_golden(
    golden_path: Path,
    eval_score_fn=ref_eval_score,
    eval_filter_fn=ref_eval_filter,
) -> list[str]:
    errors: list[str] = []
    data = json.loads(golden_path.read_text(encoding="utf-8"))
    if data.get("schema") != SUPPORT_RULES_SCHEMA:
        return [f"Unexpected support_rules schema: {data.get('schema')!r}"]

    tol = float(data.get("tolerance", 1e-9))
    default_cand = data["default_candidate"]
    default_ar_data = data["default_ar_data"]

    for case in data.get("score_cases", []):
        cid = case["id"]
        cand = case.get("candidate", default_cand)
        expr = case["expression"]
        if case["expect_valid"]:
            try:
                actual = eval_score_fn(expr, cand)
            except Exception as exc:
                errors.append(f"support_rules score '{cid}' raised unexpected error: {exc}")
                continue
            expected = float(case["expected"])
            if abs(actual - expected) > tol:
                errors.append(f"support_rules score '{cid}' mismatch: expected={expected}, actual={actual}")
        else:
            try:
                actual = eval_score_fn(expr, cand)
                errors.append(f"support_rules score '{cid}' expected error, got {actual}")
            except ValueError:
                pass

    for case in data.get("filter_cases", []):
        cid = case["id"]
        cand = case.get("candidate", default_cand)
        expr = case["expression"]
        if case["expect_valid"]:
            try:
                actual = eval_filter_fn(expr, cand, default_ar_data)
            except Exception as exc:
                errors.append(f"support_rules filter '{cid}' raised unexpected error: {exc}")
                continue
            expected = bool(case["expected"])
            if actual is not expected:
                errors.append(f"support_rules filter '{cid}' mismatch: expected={expected}, actual={actual}")
        else:
            try:
                actual = eval_filter_fn(expr, cand, default_ar_data)
                errors.append(f"support_rules filter '{cid}' expected error, got {actual}")
            except ValueError:
                pass

    return errors


def verify_support_replay_v1(
    replay_path: Path,
    eval_score_fn=ref_eval_score,
    eval_filter_fn=ref_eval_filter,
) -> list[str]:
    errors: list[str] = []
    data = json.loads(replay_path.read_text(encoding="utf-8"))
    if data.get("schema") != SUPPORT_REPLAY_SCHEMA:
        return [f"Unexpected support_replay schema: {data.get('schema')!r}"]

    tol = float(data.get("tolerance", 1e-9))
    default_ar_data = data.get("default_ar_data", {})
    episodes = data.get("episodes", [])
    if not isinstance(episodes, list) or not episodes:
        return ["support_replay.v1 must contain non-empty 'episodes'"]

    seen_categories: set[str] = set()
    seen_ids: set[str] = set()

    for ep in episodes:
        eid = ep.get("id", "<missing>")
        cat = ep.get("category", "")
        if eid in seen_ids:
            errors.append(f"Duplicate support_replay episode id: {eid!r}")
        seen_ids.add(eid)
        seen_categories.add(cat)

        if cat in ("scoring", "filtering"):
            ar_data = ep.get("ar_data", default_ar_data)
            filter_expr = ep.get("filter_expression", "")
            score_expr = ep.get("score_expression", "")
            candidates = ep.get("candidates", [])
            exp = ep["expected"]

            matched: list[dict[str, Any]] = []
            filter_ok = True
            for cand in candidates:
                try:
                    if eval_filter_fn(filter_expr, cand, ar_data):
                        matched.append(cand)
                except ValueError:
                    filter_ok = False
                    matched = []
                    break

            if filter_ok != bool(exp.get("filter_valid", True)):
                errors.append(f"replay '{eid}': filter_valid expected {exp.get('filter_valid')}, got {filter_ok}")
                continue
            if not filter_ok:
                continue

            matched_ids = [c["id"] for c in matched]
            if matched_ids != exp["matched_candidate_ids"]:
                errors.append(
                    f"replay '{eid}': matched_candidate_ids expected {exp['matched_candidate_ids']}, got {matched_ids}"
                )

            scored: list[tuple[int, str, float]] = []
            score_ok = True
            for idx, cand in enumerate(matched):
                try:
                    sc = eval_score_fn(score_expr, cand)
                    scored.append((idx, cand["id"], sc))
                except ValueError:
                    score_ok = False
                    scored = []
                    break

            if score_ok != bool(exp.get("score_valid", True)):
                errors.append(f"replay '{eid}': score_valid expected {exp.get('score_valid')}, got {score_ok}")
                continue
            if not score_ok:
                continue

            scored.sort(key=lambda item: (-item[2], item[0]))
            ranked_ids = [item[1] for item in scored]
            selected_id = ranked_ids[0] if ranked_ids else None
            if ranked_ids != exp["ranked_candidate_ids"]:
                errors.append(
                    f"replay '{eid}': ranked_candidate_ids expected {exp['ranked_candidate_ids']}, got {ranked_ids}"
                )
            if selected_id != exp["selected_candidate_id"]:
                errors.append(
                    f"replay '{eid}': selected_candidate_id expected {exp['selected_candidate_id']}, got {selected_id}"
                )
            score_map = {item[1]: item[2] for item in scored}
            for cid, exp_score in exp.get("scores", {}).items():
                act_score = score_map.get(cid)
                if act_score is None or abs(act_score - float(exp_score)) > tol:
                    errors.append(f"replay '{eid}': score[{cid}] expected {exp_score}, got {act_score}")

        elif cat == "ocr_fallback":
            env = RefActionEnv(state_root=json.loads(json.dumps(ep.get("initial_state", {}))))
            ret = _ref_run_resource_record(env, ep["step"], ep.get("tiny_ocr"))
            exp = ep["expected"]
            if ret != bool(exp["return_value"]):
                errors.append(f"replay '{eid}': return expected {exp['return_value']}, got {ret}")
            if env.tiny_ocr_called != bool(exp["tiny_ocr_called"]):
                errors.append(
                    f"replay '{eid}': tiny_ocr_called expected {exp['tiny_ocr_called']}, got {env.tiny_ocr_called}"
                )
            errors.extend(_check_expected_env(f"replay '{eid}'", env, exp))

        elif cat == "action_trace":
            env = RefActionEnv(
                node_data=dict(ep.get("node_data", {})),
                state_root=json.loads(json.dumps(ep.get("initial_state", {}))),
            )
            if ep.get("initial_session"):
                env.session.apply_overrides(ep["initial_session"])
            for idx, step in enumerate(ep.get("steps", [])):
                if step.get("session_overrides"):
                    env.session.apply_overrides(step["session_overrides"])
                ret = _dispatch_ref_action(step["action"], env, step, step.get("tiny_ocr"))
                if ret != bool(step["expected_return"]):
                    errors.append(
                        f"replay '{eid}' step[{idx}] ({step['action']}): expected {step['expected_return']}, got {ret}"
                    )
            errors.extend(_check_expected_env(f"replay '{eid}'", env, ep.get("expected_final", {})))
        else:
            errors.append(f"replay '{eid}': unknown category {cat!r}")

    missing_cats = sorted(REQUIRED_REPLAY_CATEGORIES - seen_categories)
    if missing_cats:
        errors.append(f"support_replay.v1 missing required episode categories: {', '.join(missing_cats)}")
    return errors


def jsonl_card_to_rule_candidate(card: dict[str, Any]) -> dict[str, Any]:
    """Converts a sanitized support_replay.py schema_version=1 card into a support_rules.py candidate."""
    cid = str(card.get("character_id") or "").strip()
    ar_id = str(card.get("ar_id") or "").strip()
    return {
        "character_name": cid,
        "character_id": cid,
        "element": str(card.get("element") or "").strip().lower(),
        "Level": card.get("Level", 0),
        "HP": card.get("HP", 0),
        "ATK": card.get("ATK", 0),
        "S.A.Lv": card.get("S.A.Lv", 0),
        "Skill": card.get("Skill", 0),
        "AR_Lv": card.get("AR_Lv", 0),
        "is_friend": bool(card.get("is_friend", False)),
        "AR": {
            "matched": bool(ar_id),
            "name": ar_id,
            "matched_names": [ar_id] if ar_id else [],
        },
    }


def _jsonl_card_identity(card: dict[str, Any]) -> tuple[Any, ...]:
    return (
        str(card.get("character_id") or "").strip(),
        str(card.get("ar_id") or "").strip(),
        int(card.get("page_index", 0)),
        int(card.get("slot_index", 0)),
    )


def parse_support_replay_jsonl(jsonl_path: Path) -> tuple[list[dict[str, Any]], list[str]]:
    """Parses and validates a support_replay.py schema_version=1 JSONL file."""
    records: list[dict[str, Any]] = []
    errors: list[str] = []
    try:
        raw_lines = jsonl_path.read_text(encoding="utf-8").splitlines()
    except OSError as exc:
        return [], [f"Failed to read support_replay JSONL {jsonl_path}: {exc}"]

    for line_no, raw in enumerate(raw_lines, start=1):
        stripped = raw.strip()
        if not stripped:
            continue
        try:
            obj = json.loads(stripped)
        except json.JSONDecodeError as exc:
            errors.append(f"{jsonl_path.name}:{line_no}: invalid JSON: {exc}")
            continue
        if not isinstance(obj, dict):
            errors.append(f"{jsonl_path.name}:{line_no}: line must be a JSON object")
            continue
        if obj.get("schema_version") != 1:
            errors.append(
                f"{jsonl_path.name}:{line_no}: schema_version expected 1, got {obj.get('schema_version')!r}"
            )
        for req_key in ("ts", "pages_scanned", "rule", "candidates", "selected", "backend_summary"):
            if req_key not in obj:
                errors.append(f"{jsonl_path.name}:{line_no}: missing required key {req_key!r}")
        candidates = obj.get("candidates")
        if not isinstance(candidates, list):
            errors.append(f"{jsonl_path.name}:{line_no}: 'candidates' must be a list")
        else:
            for cidx, card in enumerate(candidates):
                if not isinstance(card, dict):
                    errors.append(f"{jsonl_path.name}:{line_no}: candidates[{cidx}] must be an object")
                    continue
                missing = sorted(SANITIZED_JSONL_CARD_FIELDS - set(card.keys()))
                if missing:
                    errors.append(
                        f"{jsonl_path.name}:{line_no}: candidates[{cidx}] missing fields: {', '.join(missing)}"
                    )
        records.append(obj)

    if not records and not errors:
        errors.append(f"{jsonl_path.name}: JSONL file must contain at least one schema_version=1 record")
    return records, errors


def verify_support_replay_jsonl(
    jsonl_path: Path,
    eval_score_fn=ref_eval_score,
    eval_filter_fn=ref_eval_filter,
) -> list[str]:
    """Replays real support_replay.py schema_version=1 JSONL records against filter + score evaluators."""
    records, errors = parse_support_replay_jsonl(jsonl_path)
    if errors:
        return errors

    for idx, rec in enumerate(records):
        rule = rec.get("rule") or {}
        if not isinstance(rule, dict):
            errors.append(f"support_replay_jsonl[{idx}]: 'rule' must be an object")
            continue

        ar_data = rule.get("ar_data") if isinstance(rule.get("ar_data"), dict) else {}
        filter_expr = str(rule.get("filter_expression") or rule.get("filter") or "").strip()
        sort_cfg = rule.get("sort") if isinstance(rule.get("sort"), dict) else {}
        score_expr = str(
            sort_cfg.get("formula")
            or rule.get("score_formula")
            or rule.get("score_expression")
            or rule.get("score")
            or "ATK"
        ).strip()

        matched: list[tuple[int, dict[str, Any], dict[str, Any]]] = []
        for cidx, card in enumerate(rec.get("candidates") or []):
            cand = jsonl_card_to_rule_candidate(card)
            try:
                if eval_filter_fn(filter_expr, cand, ar_data):
                    matched.append((cidx, card, cand))
            except ValueError as exc:
                errors.append(f"support_replay_jsonl[{idx}]: filter error: {exc}")
                matched = []
                break

        scored: list[tuple[float, int, dict[str, Any]]] = []
        for cidx, card, cand in matched:
            try:
                score = eval_score_fn(score_expr, cand)
            except ValueError as exc:
                errors.append(f"support_replay_jsonl[{idx}]: score error: {exc}")
                scored = []
                break
            scored.append((score, cidx, card))

        scored.sort(key=lambda item: (-item[0], item[1]))
        actual_selected = scored[0][2] if scored else None
        expected_selected = rec.get("selected")

        if expected_selected is None:
            if actual_selected is not None:
                errors.append(
                    f"support_replay_jsonl[{idx}]: expected selected=None, got {_jsonl_card_identity(actual_selected)}"
                )
        else:
            if actual_selected is None:
                errors.append(
                    f"support_replay_jsonl[{idx}]: expected selected={_jsonl_card_identity(expected_selected)}, got None"
                )
            elif _jsonl_card_identity(actual_selected) != _jsonl_card_identity(expected_selected):
                errors.append(
                    f"support_replay_jsonl[{idx}]: selected mismatch: expected "
                    f"{_jsonl_card_identity(expected_selected)}, got {_jsonl_card_identity(actual_selected)}"
                )

    return errors


def _verify_wave2_action_fixture(h_name: str, data: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if h_name not in WAVE2A_REF_HANDLERS:
        errors.append(f"wave2/{h_name}: no registered Python reference model for active Wave 2A handler")
        return errors

    seen_case_ids: set[str] = set()
    for case in data.get("cases", []):
        cid = case.get("id", "<missing>")
        case_errors: list[str] = []
        if cid in seen_case_ids:
            case_errors.append(f"wave2/{h_name}: duplicate case id {cid!r}")
        seen_case_ids.add(cid)

        frames = case.get("frames", [])
        if not isinstance(frames, list):
            case_errors.append(f"wave2/{h_name} case '{cid}': 'frames' must be a list")
        else:
            for f in frames:
                if f not in WAVE2_VALID_FRAMES:
                    case_errors.append(f"wave2/{h_name} case '{cid}': unknown frame preset {f!r}")

        steps = case.get("steps")
        if not isinstance(steps, list) or not steps:
            case_errors.append(f"wave2/{h_name} case '{cid}': must contain non-empty 'steps'")
        else:
            for idx, step in enumerate(steps):
                if not isinstance(step, dict):
                    case_errors.append(f"wave2/{h_name} case '{cid}' step[{idx}]: must be an object")
                    continue
                if "expected_return" not in step or not isinstance(step["expected_return"], bool):
                    case_errors.append(f"wave2/{h_name} case '{cid}' step[{idx}]: missing boolean 'expected_return'")
                if not isinstance(step.get("node_name"), str) or not step["node_name"].strip():
                    case_errors.append(f"wave2/{h_name} case '{cid}' step[{idx}]: missing 'node_name'")

        if not isinstance(case.get("expected"), dict):
            case_errors.append(f"wave2/{h_name} case '{cid}': missing 'expected' object")

        if case_errors:
            errors.extend(case_errors)
            continue

        # Behavioral verification via self-contained Python reference model
        env = RefWave2Env(
            state_root=json.loads(json.dumps(case.get("initial_state", {}))),
            node_data=dict(case.get("node_data", {})),
            timestamp_utc=_parse_wave2_timestamp(case.get("timestamp_utc")),
            frames=[RefFrame.from_preset(f) for f in frames],
        )
        if isinstance(case.get("initial_session"), dict):
            env.session.apply_overrides(case["initial_session"])
        for r in case.get("recognition_responses", []) or []:
            if not isinstance(r, dict):
                continue
            roi_x = r.get("roi_x")
            env.scripted_recognitions.append(
                RefScriptedRecognitionEntry(
                    entry=str(r.get("entry") or ""),
                    roi_x=roi_x if isinstance(roi_x, int) and not isinstance(roi_x, bool) else None,
                    hit=bool(r.get("hit", False)),
                    box=_parse_box_list(r.get("box")),
                    filtered_results=_parse_ocr_items(r.get("results")),
                    all_results=_parse_ocr_items(r.get("all_results")),
                    sticky=bool(r.get("sticky", False)),
                )
            )

        for idx, step in enumerate(steps):
            if isinstance(step.get("session_overrides"), dict):
                env.session.apply_overrides(step["session_overrides"])
            env.is_stopping = bool(step.get("is_stopping", False))
            ret = _dispatch_ref_wave2_action(h_name, env, step)
            if ret != bool(step["expected_return"]):
                errors.append(
                    f"wave2/{h_name} case '{cid}' step[{idx}]: expected return {step['expected_return']!r}, got {ret!r}"
                )

        errors.extend(_check_expected_wave2_env(f"wave2/{h_name} case '{cid}'", env, case["expected"]))

    return errors


def _verify_wave2b_recognizer_fixture(h_name: str, data: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if h_name not in WAVE2B_REF_HANDLERS:
        errors.append(f"wave2b/{h_name}: no registered Python reference model for active Wave 2B recognizer")
        return errors

    seen_case_ids: set[str] = set()
    for case in data.get("cases", []):
        cid = case.get("id", "<missing>")
        case_errors: list[str] = []
        if cid in seen_case_ids:
            case_errors.append(f"wave2b/{h_name}: duplicate case id {cid!r}")
        seen_case_ids.add(cid)

        frame = case.get("frame", "blank_720p")
        if frame not in WAVE2_VALID_FRAMES:
            case_errors.append(f"wave2b/{h_name} case '{cid}': unknown frame preset {frame!r}")

        if not isinstance(case.get("custom_recognition_param"), str):
            case_errors.append(f"wave2b/{h_name} case '{cid}': missing string 'custom_recognition_param'")

        expected = case.get("expected")
        if not isinstance(expected, dict) or not isinstance(expected.get("matched"), bool):
            case_errors.append(f"wave2b/{h_name} case '{cid}': missing 'expected.matched' boolean")
        elif expected["matched"]:
            box = expected.get("box")
            if not isinstance(box, list) or len(box) != 4 or not all(isinstance(v, int) and not isinstance(v, bool) for v in box):
                case_errors.append(f"wave2b/{h_name} case '{cid}': matched case requires 4-int 'expected.box'")
            if not isinstance(expected.get("detail"), dict):
                case_errors.append(f"wave2b/{h_name} case '{cid}': matched case requires object 'expected.detail'")

        if case_errors:
            errors.extend(case_errors)
            continue

        # Behavioral verification via self-contained Python reference model
        meta = case.get("metadata") if isinstance(case.get("metadata"), dict) else {}
        templates_raw = case.get("templates") if isinstance(case.get("templates"), dict) else {}
        templates_map: dict[str, list[str]] = {
            str(k).replace("\\", "/"): [str(x) for x in v]
            for k, v in templates_raw.items()
            if isinstance(v, list)
        }
        recos: list[RefScriptedRecognitionEntry] = []
        for r in case.get("recognition_responses", []) or []:
            if not isinstance(r, dict):
                continue
            filtered_items = _parse_ocr_items(r.get("filtered_results"))
            all_items = _parse_ocr_items(r.get("all_results"))
            recos.append(
                RefScriptedRecognitionEntry(
                    entry=str(r.get("entry") or ""),
                    template=r.get("template") if isinstance(r.get("template"), str) else None,
                    hit=bool(r.get("hit", False)),
                    box=_parse_box_list(r.get("box")),
                    raw_detail_json=r.get("raw_detail_json") if isinstance(r.get("raw_detail_json"), str) else None,
                    filtered_raw=r.get("filtered") if isinstance(r.get("filtered"), list) else None,
                    filtered_results=filtered_items,
                    all_results=all_items if all_items else filtered_items,
                    sticky=bool(r.get("sticky", False)),
                )
            )

        env = RefWave2BEnv(
            frame=RefFrame.from_preset(frame),
            recognition_responses=recos,
            metadata_characters=meta.get("characters") if isinstance(meta.get("characters"), dict) else {},
            metadata_lowstar=meta.get("lowstar") if isinstance(meta.get("lowstar"), dict) else {},
            metadata_ar=meta.get("ar") if isinstance(meta.get("ar"), dict) else {},
            templates=templates_map,
        )
        matched, actual_box, actual_detail = _dispatch_ref_wave2b_recognizer(
            h_name, env, case["custom_recognition_param"]
        )
        prefix = f"wave2b/{h_name} case '{cid}'"
        if matched != expected["matched"]:
            errors.append(f"{prefix}: matched expected {expected['matched']!r}, got {matched!r}")
            continue
        if not expected["matched"]:
            continue
        if actual_box != expected["box"]:
            errors.append(f"{prefix}: box expected {expected['box']!r}, got {actual_box!r}")
        errors.extend(_compare_json_equivalent(expected["detail"], actual_detail, f"{prefix}: detail"))

    return errors


def verify_wave1_action_fixtures(repo_root: Path, manifest: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    for wave in manifest.get("waves", []):
        if not isinstance(wave, dict) or wave.get("status") != "active":
            continue
        for handler in wave.get("handlers", []):
            h_name = handler["name"]
            fpath = (repo_root / handler["fixture"]).resolve()
            data = json.loads(fpath.read_text(encoding="utf-8"))
            schema = data.get("schema")
            if schema == WAVE2_ACTION_SCHEMA:
                errors.extend(_verify_wave2_action_fixture(h_name, data))
                continue
            if schema == WAVE2B_RECOGNIZER_SCHEMA:
                errors.extend(_verify_wave2b_recognizer_fixture(h_name, data))
                continue
            if schema != WAVE1_ACTION_SCHEMA:
                errors.append(f"Handler {h_name!r} fixture has unsupported schema {schema!r}")
                continue
            for case in data.get("cases", []):
                cid = case["id"]
                env = RefActionEnv(
                    node_data=dict(case.get("node_data", {})),
                    state_root=json.loads(json.dumps(case.get("initial_state", {}))),
                )
                if case.get("initial_session"):
                    env.session.apply_overrides(case["initial_session"])
                tiny_ocr_cfg = case.get("tiny_ocr")
                for idx, step in enumerate(case.get("steps", [])):
                    if step.get("session_overrides"):
                        env.session.apply_overrides(step["session_overrides"])
                    ret = _dispatch_ref_action(h_name, env, step, step.get("tiny_ocr", tiny_ocr_cfg))
                    if ret != bool(step["expected_return"]):
                        errors.append(
                            f"wave1/{h_name} case '{cid}' step[{idx}]: expected {step['expected_return']}, got {ret}"
                        )
                errors.extend(_check_expected_env(f"wave1/{h_name} case '{cid}'", env, case.get("expected", {})))
    return errors


def scan_legacy_decorators(legacy_repo_dir: Path) -> set[str]:
    agent_dir = legacy_repo_dir / "src" / "agent"
    decorators: set[str] = set()
    if not agent_dir.is_dir():
        return decorators
    for py_file in sorted(agent_dir.rglob("*.py")):
        text = py_file.read_text(encoding="utf-8", errors="ignore")
        for m in _DECORATOR_RE.finditer(text):
            decorators.add(m.group(1))
    return decorators


def verify_legacy_repo(
    repo_root: Path,
    manifest: dict[str, Any],
    legacy_repo_dir: str | Path | None,
    strict: bool,
) -> list[str]:
    if not legacy_repo_dir:
        if strict:
            return ["HAA_STRICT_LEGACY is enabled but HAA_LEGACY_REPO_DIR is not set."]
        return []

    legacy_path = Path(legacy_repo_dir)
    if not legacy_path.is_dir():
        return [f"Configured HAA_LEGACY_REPO_DIR does not exist: {legacy_path}"]

    errors: list[str] = []
    agent_dir = legacy_path / "src" / "agent"
    if not agent_dir.is_dir():
        return [f"Configured HAA_LEGACY_REPO_DIR is missing src/agent: {agent_dir}"]

    decorators = scan_legacy_decorators(legacy_path)
    for wave in manifest.get("waves", []):
        if not isinstance(wave, dict) or wave.get("status") != "active":
            continue
        for h in wave.get("handlers", []):
            name = h["name"]
            if name not in decorators:
                errors.append(
                    f"Active handler {name!r} missing @AgentServer.custom_action / @AgentServer.custom_recognition decorator in {agent_dir}"
                )
            legacy_src = h.get("legacy_source")
            if legacy_src and not (legacy_path / legacy_src).is_file():
                errors.append(f"Declared legacy_source for {name!r} missing: {legacy_path / legacy_src}")

    rules_py = agent_dir / "utils" / "support_rules.py"
    if not rules_py.is_file():
        errors.append(f"Legacy support_rules.py missing: {rules_py}")
    else:
        spec = importlib.util.spec_from_file_location("haa_legacy_support_rules", rules_py)
        if spec is None or spec.loader is None:
            errors.append(f"Unable to load legacy support_rules.py from {rules_py}")
        else:
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)
            support_rules_path = repo_root / manifest["shared_fixtures"]["support_rules"]["path"]
            replay_path = repo_root / manifest["shared_fixtures"]["support_replay"]["path"]
            errors.extend(
                verify_support_rules_golden(
                    support_rules_path,
                    eval_score_fn=mod.eval_score_expression,
                    eval_filter_fn=mod.eval_filter_expression,
                )
            )
            errors.extend(
                verify_support_replay_v1(
                    replay_path,
                    eval_score_fn=mod.eval_score_expression,
                    eval_filter_fn=mod.eval_filter_expression,
                )
            )
            jsonl_entry = (manifest.get("shared_fixtures") or {}).get("support_replay_jsonl")
            if isinstance(jsonl_entry, dict) and jsonl_entry.get("path"):
                jsonl_path = repo_root / jsonl_entry["path"]
                errors.extend(
                    verify_support_replay_jsonl(
                        jsonl_path,
                        eval_score_fn=mod.eval_score_expression,
                        eval_filter_fn=mod.eval_filter_expression,
                    )
                )

    return errors


def run_replay_gate(
    repo_root: Path,
    manifest_path: Path | None = None,
    legacy_repo_dir: str | Path | None = None,
    strict_legacy: bool = False,
) -> tuple[bool, dict[str, Any], list[str]]:
    repo_root = repo_root.resolve()
    manifest_file = (manifest_path or (repo_root / "tests" / "golden" / "manifest.json")).resolve()

    manifest, errors = validate_manifest(repo_root, manifest_file)
    summary: dict[str, Any] = {
        "manifest": str(manifest_file),
        "strict_legacy": strict_legacy,
        "legacy_repo_checked": False,
        "registered_handlers": sorted(discover_registered_native_handlers(repo_root)),
    }
    if manifest is None or errors:
        return False, summary, errors

    errors.extend(verify_registered_handler_coverage(repo_root, manifest))
    support_rules_path = (repo_root / manifest["shared_fixtures"]["support_rules"]["path"]).resolve()
    replay_path = (repo_root / manifest["shared_fixtures"]["support_replay"]["path"]).resolve()
    replay_jsonl_path = (repo_root / manifest["shared_fixtures"]["support_replay_jsonl"]["path"]).resolve()
    errors.extend(verify_support_rules_golden(support_rules_path))
    errors.extend(verify_support_replay_v1(replay_path))
    errors.extend(verify_support_replay_jsonl(replay_jsonl_path))
    errors.extend(verify_wave1_action_fixtures(repo_root, manifest))

    if strict_legacy or legacy_repo_dir:
        legacy_errors = verify_legacy_repo(repo_root, manifest, legacy_repo_dir, strict=strict_legacy)
        summary["legacy_repo_checked"] = bool(legacy_repo_dir)
        errors.extend(legacy_errors)

    summary["ok"] = len(errors) == 0
    return len(errors) == 0, summary, errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Run HAA-engine offline support_replay.v1 and Wave 1 golden parity gate."
    )
    parser.add_argument("--repo-root", default=".", help="Repository root directory")
    parser.add_argument("--manifest", default=None, help="Optional path to tests/golden/manifest.json")
    parser.add_argument(
        "--legacy-repo",
        default=os.environ.get("HAA_LEGACY_REPO_DIR"),
        help="Optional local path to HAA-wt-exp-lite checkout (defaults to HAA_LEGACY_REPO_DIR)",
    )
    parser.add_argument(
        "--strict-legacy",
        action="store_true",
        default=is_truthy_env("HAA_STRICT_LEGACY"),
        help="Fail closed if HAA_LEGACY_REPO_DIR is missing or invalid",
    )
    parser.add_argument("--json", action="store_true", help="Emit JSON summary")
    args = parser.parse_args(argv)

    repo_root = Path(args.repo_root).resolve()
    manifest_path = Path(args.manifest).resolve() if args.manifest else None
    ok, summary, errors = run_replay_gate(
        repo_root=repo_root,
        manifest_path=manifest_path,
        legacy_repo_dir=args.legacy_repo,
        strict_legacy=args.strict_legacy,
    )

    if args.json:
        print(json.dumps({"summary": summary, "errors": errors}, indent=2))
    else:
        if errors:
            for err in errors:
                print(f"[FAIL] {err}", file=sys.stderr)
        else:
            print(
                f"[OK] Replay & golden parity gate passed: {len(summary['registered_handlers'])} active handlers "
                f"({', '.join(summary['registered_handlers'])}), support_replay.v1 + rule_bc.v1.golden + wave1 + wave2a + wave2b verified "
                f"(legacy_checked={summary['legacy_repo_checked']})"
            )
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
