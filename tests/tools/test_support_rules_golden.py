"""Cross-language parity tests for tests/golden/support_rules_golden.json.

Verifies:
1. Golden JSON structure, manifest integrity, and completeness.
2. Self-contained Python reference implementation matching support_rules.py semantics
   (always runs offline on CI without cross-repo credentials).
3. Direct cross-check against legacy src/agent/utils/support_rules.py when
   HAA_LEGACY_REPO_DIR is configured (fail-closed when HAA_STRICT_LEGACY is enabled).
"""

from __future__ import annotations

import ast
import importlib.util
import json
import math
import operator
import os
from pathlib import Path
import re
import re._parser as _re_parser
from typing import Any

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
GOLDEN_PATH = REPO_ROOT / "tests" / "golden" / "support_rules_golden.json"
MANIFEST_PATH = REPO_ROOT / "tests" / "golden" / "manifest.json"


def _is_truthy_env(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in {"1", "true", "yes", "on"}


def resolve_legacy_support_rules_path() -> Path | None:
    raw = os.environ.get("HAA_LEGACY_REPO_DIR", "").strip()
    if not raw:
        return None
    return Path(raw) / "src" / "agent" / "utils" / "support_rules.py"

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


def _load_golden() -> dict[str, Any]:
    data = json.loads(GOLDEN_PATH.read_text(encoding="utf-8"))
    assert data["schema"] == "rule_bc.v1.golden"
    return data


def _verify_against_evaluators(eval_score_fn, eval_filter_fn) -> None:
    golden = _load_golden()
    tol = float(golden.get("tolerance", 1e-9))
    default_cand = golden["default_candidate"]
    default_ar_data = golden["default_ar_data"]

    for case in golden["score_cases"]:
        cand = case.get("candidate", default_cand)
        expr = case["expression"]
        if case["expect_valid"]:
            actual = eval_score_fn(expr, cand)
            expected = float(case["expected"])
            assert abs(actual - expected) <= tol, (
                f"Score case '{case['id']}' mismatch: actual={actual}, expected={expected}"
            )
        else:
            with pytest.raises(ValueError):
                eval_score_fn(expr, cand)

    for case in golden["filter_cases"]:
        cand = case.get("candidate", default_cand)
        expr = case["expression"]
        if case["expect_valid"]:
            actual = eval_filter_fn(expr, cand, default_ar_data)
            expected = bool(case["expected"])
            assert actual is expected, (
                f"Filter case '{case['id']}' mismatch: actual={actual}, expected={expected}"
            )
        else:
            with pytest.raises(ValueError):
                eval_filter_fn(expr, cand, default_ar_data)


def test_support_rules_golden_reference_evaluator() -> None:
    golden = _load_golden()
    assert len(golden["score_cases"]) >= 20
    assert len(golden["filter_cases"]) >= 12
    _verify_against_evaluators(ref_eval_score, ref_eval_filter)


def test_support_rules_golden_matches_legacy_python_or_in_repo_golden() -> None:
    strict = _is_truthy_env("HAA_STRICT_LEGACY")
    legacy_path = resolve_legacy_support_rules_path()

    if legacy_path is None:
        if strict:
            pytest.fail(
                "HAA_STRICT_LEGACY is enabled but HAA_LEGACY_REPO_DIR is not set."
            )
        # Fail-closed offline verification against versioned manifest + in-repo golden fixtures.
        manifest = json.loads(MANIFEST_PATH.read_text(encoding="utf-8"))
        assert manifest["schema"] == "golden_manifest.v1"
        assert manifest["shared_fixtures"]["support_rules"]["path"] == "tests/golden/support_rules_golden.json"
        _verify_against_evaluators(ref_eval_score, ref_eval_filter)
        return

    if not legacy_path.is_file():
        pytest.fail(
            f"HAA_LEGACY_REPO_DIR is set, but legacy support_rules.py was not found at: {legacy_path}"
        )

    spec = importlib.util.spec_from_file_location("haa_legacy_support_rules", legacy_path)
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    _verify_against_evaluators(mod.eval_score_expression, mod.eval_filter_expression)
