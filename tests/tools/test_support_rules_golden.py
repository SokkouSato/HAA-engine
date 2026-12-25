"""Cross-language parity tests for tests/golden/support_rules_golden.json.

Verifies:
1. Golden JSON structure, manifest integrity, and completeness.
2. Shared Python reference evaluator (imported from tools/verify_replay_gate.py)
   matching support_rules.py semantics (always runs offline on CI).
3. Direct cross-check against legacy src/agent/utils/support_rules.py when
   HAA_LEGACY_REPO_DIR is configured (fail-closed when HAA_STRICT_LEGACY is enabled).
"""

from __future__ import annotations

import importlib.util
import json
import os
from pathlib import Path
import sys
from typing import Any

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
TOOLS_DIR = REPO_ROOT / "tools"
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from verify_replay_gate import ref_eval_filter, ref_eval_score

GOLDEN_PATH = REPO_ROOT / "tests" / "golden" / "support_rules_golden.json"
MANIFEST_PATH = REPO_ROOT / "tests" / "golden" / "manifest.json"


def _is_truthy_env(name: str) -> bool:
    return os.environ.get(name, "").strip().lower() in {"1", "true", "yes", "on"}


def resolve_legacy_support_rules_path() -> Path | None:
    raw = os.environ.get("HAA_LEGACY_REPO_DIR", "").strip()
    if not raw:
        return None
    return Path(raw) / "src" / "agent" / "utils" / "support_rules.py"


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
