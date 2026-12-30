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

MANIFEST_SCHEMA = "golden_manifest.v1"
_COVERED_WAVE_STATUSES = frozenset({"active", "native_extension"})
SUPPORT_RULES_SCHEMA = "rule_bc.v1.golden"
SUPPORT_REPLAY_SCHEMA = "support_replay.v1"
SUPPORT_REPLAY_JSONL_SCHEMA = "support_replay_dump.v1.jsonl"
WAVE1_ACTION_SCHEMA = "wave1_action_golden.v1"
WAVE2_ACTION_SCHEMA = "wave2_action_golden.v1"
WAVE2B_RECOGNIZER_SCHEMA = "wave2b_recognizer_golden.v1"
WAVE3_ACTION_SCHEMA = "wave3_action_golden.v1"
WAVE2_VALID_FRAMES = frozenset(
    {
        "small",
        "homepage_yellow",
        "blank_720p",
        "bright_menu_720p",
        "dim_menu_720p",
        "settlement_720p",
        "v2_kyouma_slot0_720p",
        "v2_shiva_slot0_720p",
        "v2_group_kyouma_ar_alpha_720p",
        "v2_group_mob_fire_water_720p",
        "v2_support_kyouma_coin_ar_720p",
        "v2_support_kyouma_wrong_ar_720p",
    }
)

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
            if status in _COVERED_WAVE_STATUSES:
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
        if isinstance(wave, dict) and wave.get("status") in _COVERED_WAVE_STATUSES:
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
    seen_case_ids: set[str] = set()
    for case in data.get("cases", []):
        cid = case.get("id", "<missing>")
        if cid in seen_case_ids:
            errors.append(f"wave2/{h_name}: duplicate case id {cid!r}")
        seen_case_ids.add(cid)

        frames = case.get("frames", [])
        if not isinstance(frames, list):
            errors.append(f"wave2/{h_name} case '{cid}': 'frames' must be a list")
        else:
            for f in frames:
                if f not in WAVE2_VALID_FRAMES:
                    errors.append(f"wave2/{h_name} case '{cid}': unknown frame preset {f!r}")

        steps = case.get("steps")
        if not isinstance(steps, list) or not steps:
            errors.append(f"wave2/{h_name} case '{cid}': must contain non-empty 'steps'")
            continue
        for idx, step in enumerate(steps):
            if not isinstance(step, dict):
                errors.append(f"wave2/{h_name} case '{cid}' step[{idx}]: must be an object")
                continue
            if "expected_return" not in step or not isinstance(step["expected_return"], bool):
                errors.append(f"wave2/{h_name} case '{cid}' step[{idx}]: missing boolean 'expected_return'")
            if not isinstance(step.get("node_name"), str) or not step["node_name"].strip():
                errors.append(f"wave2/{h_name} case '{cid}' step[{idx}]: missing 'node_name'")

        if not isinstance(case.get("expected"), dict):
            errors.append(f"wave2/{h_name} case '{cid}': missing 'expected' object")

    return errors


def _verify_wave2b_recognizer_fixture(h_name: str, data: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    seen_case_ids: set[str] = set()
    for case in data.get("cases", []):
        cid = case.get("id", "<missing>")
        if cid in seen_case_ids:
            errors.append(f"wave2b/{h_name}: duplicate case id {cid!r}")
        seen_case_ids.add(cid)

        frame = case.get("frame", "blank_720p")
        if frame not in WAVE2_VALID_FRAMES:
            errors.append(f"wave2b/{h_name} case '{cid}': unknown frame preset {frame!r}")

        if not isinstance(case.get("custom_recognition_param"), str):
            errors.append(f"wave2b/{h_name} case '{cid}': missing string 'custom_recognition_param'")

        expected = case.get("expected")
        if not isinstance(expected, dict) or not isinstance(expected.get("matched"), bool):
            errors.append(f"wave2b/{h_name} case '{cid}': missing 'expected.matched' boolean")
            continue

        if expected["matched"]:
            box = expected.get("box")
            if not isinstance(box, list) or len(box) != 4 or not all(isinstance(v, int) for v in box):
                errors.append(f"wave2b/{h_name} case '{cid}': matched case requires 4-int 'expected.box'")
            if not isinstance(expected.get("detail"), dict):
                errors.append(f"wave2b/{h_name} case '{cid}': matched case requires object 'expected.detail'")

    return errors


def verify_wave1_action_fixtures(repo_root: Path, manifest: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    for wave in manifest.get("waves", []):
        if not isinstance(wave, dict) or wave.get("status") not in _COVERED_WAVE_STATUSES:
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
            if schema == WAVE3_ACTION_SCHEMA:
                errors.extend(_verify_wave2_action_fixture(h_name, data))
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
                f"({', '.join(summary['registered_handlers'])}), support_replay.v1 + rule_bc.v1.golden + wave1 verified "
                f"(legacy_checked={summary['legacy_repo_checked']})"
            )
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
