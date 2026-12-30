"""Repeatable custom telemetry pusher for Stitch Loop (pure Python 3.12 stdlib).

Collects objective engineering and product telemetry for HAA-engine across three
structured context streams:
  1. haa_engine_migration_coverage  (dataSource: "haa-engine-migration-audit")
  2. haa_engine_quality_and_perf    (dataSource: "haa-engine-ci-and-aot-metrics")
  3. haa_engine_runtime_health      (dataSource: "haa-engine-doctor-and-ledger")

Security and hygiene invariants (enforced fail-closed before every send):
  - Zero credentials, tokens, API keys, AuthKey values, or email addresses.
  - Zero local absolute filesystem paths (Windows drive paths, UNC paths,
    /Users/..., /home/...).
  - Zero middle dot characters (U+00B7) and zero emojis in payloads.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
if str(REPO_ROOT / "tools") not in sys.path:
    sys.path.insert(0, str(REPO_ROOT / "tools"))

import check_fr_dp_matrix  # noqa: E402
import e2e_mcp_smoke  # noqa: E402
import verify_aot_release  # noqa: E402

SCHEMA_VERSION = "haa.stitch.telemetry.v1"
DEFAULT_REPO_SLUG = "SokkouSato/HAA-engine"
DEFAULT_STATE_FILE = ".stitch-context-ids.json"
DEFAULT_UPLOAD_DOCS = (
    ("docs/architecture/fr_dp_matrix.json", "fr_dp_matrix.json", "HAA-engine strict lower-triangular FR-DP architecture matrix"),
    ("skills/haa-operator/SKILL.md", "haa-operator-SKILL.md", "HAA-engine operator agent workflow skill and MCP safety invariants"),
)

STREAM_KEYS = ("migration", "quality", "health")

# Regex patterns for strict security & hygiene enforcement
_WINDOWS_ABS_PATH_RE = re.compile(r"(?<![A-Za-z0-9_])[A-Za-z]:[\\/][^\s\"'<>|]*")
_UNC_PATH_RE = re.compile(r"\\\\[A-Za-z0-9_.-]+\\[^\s\"'<>|]*")
_UNIX_USER_PATH_RE = re.compile(r"(?:^|[\s(\"'=])/(?:Users|home|root)/[^\s\"')>]*")
_EMAIL_RE = re.compile(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")
_SENSITIVE_KEY_SUBSTRINGS = (
    "authkey",
    "auth_key",
    "apikey",
    "api_key",
    "access_token",
    "refresh_token",
    "secret",
    "password",
    "credential",
    "private_key",
)
_SECRET_VALUE_RE = re.compile(
    r"(?i)(?:authkey|api[_-]?key|access[_-]?token|bearer\s+[A-Za-z0-9._-]{16,}|ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z_-]{20,})"
)
_MIDDLE_DOT = "\u00b7"
_EMOJI_RE = re.compile(
    "["
    "\U0001F300-\U0001F5FF"
    "\U0001F600-\U0001F64F"
    "\U0001F680-\U0001F6FF"
    "\U0001F700-\U0001F77F"
    "\U0001F780-\U0001F7FF"
    "\U0001F800-\U0001F8FF"
    "\U0001F900-\U0001F9FF"
    "\U0001FA00-\U0001FAFF"
    "\u2600-\u26FF"
    "\u2700-\u27BF"
    "]"
)
_INSTALL_HASH_RE = re.compile(r"\bHAA_ENGINE_[0-9A-Fa-f]{8,}\b")
_HEX_HASH_LINE_RE = re.compile(r"(?i)\binstall hash\s+[0-9A-Fa-f]{8,}")

# Wave classification for NativeAgent modules / handlers
_WAVE3_EXPECTED_HANDLERS = ("AutoCombat", "CombatDrink", "Formation", "SelectSupport")


@dataclass(frozen=True)
class ContextEnvelope:
    stream_key: str
    stream_name: str
    data_source: str
    description: str
    schema: str
    annotations: dict[str, str]
    data: dict[str, Any]

    def to_stitch_body(self) -> dict[str, Any]:
        return {
            "dataSource": self.data_source,
            "description": self.description,
            "schema": self.schema,
            "annotations": dict(self.annotations),
            "data": self.data,
        }


def sanitize_text(value: str) -> str:
    """Strip local absolute paths, emails, install hashes, middle dots, and emojis."""
    cleaned = _WINDOWS_ABS_PATH_RE.sub("<redacted-path>", value)
    cleaned = _UNC_PATH_RE.sub("<redacted-path>", cleaned)
    cleaned = _UNIX_USER_PATH_RE.sub(lambda m: m.group(0)[0] + "<redacted-path>" if not m.group(0).startswith("/") else "<redacted-path>", cleaned)
    cleaned = _EMAIL_RE.sub("<redacted-email>", cleaned)
    cleaned = _INSTALL_HASH_RE.sub("HAA_ENGINE_<redacted>", cleaned)
    cleaned = _HEX_HASH_LINE_RE.sub("Install hash <redacted>", cleaned)
    cleaned = cleaned.replace(_MIDDLE_DOT, "-")
    cleaned = _EMOJI_RE.sub("", cleaned)
    return cleaned


def sanitize_object(obj: Any) -> Any:
    """Recursively sanitize a JSON-compatible object and drop sensitive keys."""
    if isinstance(obj, dict):
        result: dict[str, Any] = {}
        for k, v in obj.items():
            key_str = str(k)
            lower_key = key_str.lower()
            if any(bad in lower_key for bad in _SENSITIVE_KEY_SUBSTRINGS):
                continue
            result[sanitize_text(key_str)] = sanitize_object(v)
        return result
    if isinstance(obj, list):
        return [sanitize_object(item) for item in obj]
    if isinstance(obj, str):
        return sanitize_text(obj)
    return obj


def find_payload_violations(obj: Any, path: str = "$") -> list[str]:
    """Return a list of security/hygiene violations found anywhere in obj."""
    violations: list[str] = []
    if isinstance(obj, dict):
        for k, v in obj.items():
            key_str = str(k)
            lower_key = key_str.lower()
            if any(bad in lower_key for bad in _SENSITIVE_KEY_SUBSTRINGS):
                violations.append(f"{path}.{key_str}: forbidden sensitive key")
            violations.extend(find_payload_violations(key_str, f"{path}.<key:{key_str}>"))
            violations.extend(find_payload_violations(v, f"{path}.{key_str}"))
    elif isinstance(obj, list):
        for idx, item in enumerate(obj):
            violations.extend(find_payload_violations(item, f"{path}[{idx}]"))
    elif isinstance(obj, str):
        if _MIDDLE_DOT in obj:
            violations.append(f"{path}: contains forbidden middle dot U+00B7")
        if _EMOJI_RE.search(obj):
            violations.append(f"{path}: contains forbidden emoji character")
        if _WINDOWS_ABS_PATH_RE.search(obj):
            violations.append(f"{path}: contains Windows absolute path")
        if _UNC_PATH_RE.search(obj):
            violations.append(f"{path}: contains UNC path")
        if _UNIX_USER_PATH_RE.search(obj):
            violations.append(f"{path}: contains Unix home/user path")
        if _EMAIL_RE.search(obj):
            violations.append(f"{path}: contains email address")
        if _SECRET_VALUE_RE.search(obj):
            violations.append(f"{path}: matches sensitive credential/token pattern")
    return violations


def assert_payload_clean(obj: Any) -> None:
    violations = find_payload_violations(obj)
    if violations:
        joined = "; ".join(violations[:10])
        raise ValueError(f"Payload failed security/hygiene audit ({len(violations)} violation(s)): {joined}")


def resolve_workspace_id(repo_root: Path, explicit_workspace: str | None = None) -> str:
    if explicit_workspace and explicit_workspace.strip():
        return explicit_workspace.strip()
    env_ws = os.environ.get("STITCH_WORKSPACE", "").strip()
    if env_ws:
        return env_ws
    local_cfg = repo_root / ".stitch.json"
    if local_cfg.is_file():
        data = json.loads(local_cfg.read_text(encoding="utf-8"))
        ws = str(data.get("workspace", "")).strip()
        if ws:
            return ws
    raise ValueError(
        "Stitch workspace ID not configured. Pass --workspace <id>, set STITCH_WORKSPACE, "
        "or run 'stitch config set workspace <id>'."
    )


def resolve_stitch_command(stitch_exe: str = "stitch") -> list[str]:
    """Resolve Stitch CLI invocation, bypassing cmd.exe .CMD argument mangling on Windows."""
    candidate = Path(stitch_exe)
    resolved_str = str(candidate) if candidate.is_file() else shutil.which(stitch_exe)
    if not resolved_str:
        raise FileNotFoundError(f"Stitch CLI executable not found: {stitch_exe!r}")
    resolved = Path(resolved_str)
    if resolved.suffix.lower() in {".cmd", ".bat"}:
        stitch_js = resolved.parent / "node_modules" / "@google" / "stitch" / "dist" / "stitch.js"
        node_exe = resolved.parent / "node.exe"
        node_bin = str(node_exe) if node_exe.is_file() else shutil.which("node")
        if stitch_js.is_file() and node_bin:
            return [node_bin, str(stitch_js)]
    return [str(resolved)]


def run_stitch_json(
    stitch_cmd: list[str],
    args: list[str],
    cwd: Path,
    timeout_s: int = 60,
) -> dict[str, Any]:
    proc = subprocess.run(
        [*stitch_cmd, *args],
        cwd=str(cwd),
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=timeout_s,
        check=False,
    )
    if proc.returncode != 0:
        raise RuntimeError(
            f"Stitch CLI failed (exit={proc.returncode}): {' '.join(args[:4])}\n"
            f"stderr={sanitize_text(proc.stderr.strip())}\n"
            f"stdout={sanitize_text(proc.stdout.strip()[:400])}"
        )
    text = proc.stdout.strip()
    if not text:
        return {}
    return json.loads(text)


def _git_metadata(repo_root: Path) -> dict[str, str]:
    def _git(cmd_args: list[str], default: str = "unknown") -> str:
        try:
            proc = subprocess.run(
                ["git", *cmd_args],
                cwd=str(repo_root),
                capture_output=True,
                text=True,
                encoding="utf-8",
                timeout=10,
                check=False,
            )
            if proc.returncode == 0 and proc.stdout.strip():
                return proc.stdout.strip()
        except OSError:
            pass
        return default

    return {
        "headSha": _git(["rev-parse", "HEAD"]),
        "shortSha": _git(["rev-parse", "--short", "HEAD"]),
        "branch": _git(["rev-parse", "--abbrev-ref", "HEAD"]),
        "commitDateUtc": _git(["show", "-s", "--format=%cI", "HEAD"]),
    }


def _scan_native_agent_sources(repo_root: Path) -> dict[str, Any]:
    native_dir = repo_root / "src" / "Haa.Engine.NativeAgent"
    action_handlers: set[str] = set()
    recognizer_handlers: set[str] = set()
    modules: list[str] = []

    if native_dir.is_dir():
        desc_re = re.compile(
            r"new\s*\(\s*([A-Za-z0-9_]+(?:\.HandlerName)?|\"[A-Za-z0-9_]+\")\s*,\s*NativeHandlerKind\.(Action|Recognizer)"
        )
        const_re = re.compile(r"public\s+const\s+string\s+HandlerName\s*=\s*\"([A-Za-z0-9_]+)\"")
        module_re = re.compile(r"class\s+([A-Za-z0-9_]+)\s*:\s*[^{]*INativeHandlerModule")

        const_map: dict[str, str] = {}
        class_re = re.compile(r"\bclass\s+([A-Za-z0-9_]+)\b")
        cs_files = sorted(
            p for p in native_dir.rglob("*.cs")
            if "obj" not in p.parts and "bin" not in p.parts
        )
        for cs in cs_files:
            content = cs.read_text(encoding="utf-8", errors="replace")
            class_matches = list(class_re.finditer(content))
            for idx, cm in enumerate(class_matches):
                start = cm.start()
                end = class_matches[idx + 1].start() if idx + 1 < len(class_matches) else len(content)
                const_match = const_re.search(content[start:end])
                if const_match:
                    const_map[f"{cm.group(1)}.HandlerName"] = const_match.group(1)

        for cs in cs_files:
            content = cs.read_text(encoding="utf-8", errors="replace")
            for mod_m in module_re.finditer(content):
                modules.append(mod_m.group(1))
            for desc_m in desc_re.finditer(content):
                raw_name, kind = desc_m.group(1), desc_m.group(2)
                if raw_name.startswith('"') and raw_name.endswith('"'):
                    name = raw_name[1:-1]
                else:
                    name = const_map.get(raw_name, raw_name.split(".")[0])
                if kind == "Action":
                    action_handlers.add(name)
                else:
                    recognizer_handlers.add(name)

    return {
        "modules": sorted(set(modules)),
        "actions": sorted(action_handlers),
        "recognizers": sorted(recognizer_handlers),
        "totalRegistered": len(action_handlers | recognizer_handlers),
    }


def collect_migration_coverage(repo_root: Path, git_info: dict[str, str], collected_at: str) -> ContextEnvelope:
    manifest_path = repo_root / "tests" / "golden" / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))

    legacy_decorators = sorted(manifest.get("legacy_repo", {}).get("discovered_decorators", []))
    waves_summary: list[dict[str, Any]] = []
    manifest_covered: set[str] = set()
    for wave in manifest.get("waves", []):
        handlers = sorted(h["name"] for h in wave.get("handlers", []) if isinstance(h, dict) and h.get("name"))
        kinds: dict[str, int] = {}
        for h in wave.get("handlers", []):
            k = str(h.get("kind", "unknown"))
            kinds[k] = kinds.get(k, 0) + 1
        manifest_covered.update(handlers)
        waves_summary.append(
            {
                "id": str(wave.get("id", "unknown")),
                "status": str(wave.get("status", "unknown")),
                "handlerCount": len(handlers),
                "handlers": handlers,
                "kindCounts": kinds,
            }
        )

    source_scan = _scan_native_agent_sources(repo_root)
    source_covered = set(source_scan["actions"]) | set(source_scan["recognizers"])
    legacy_set = set(legacy_decorators)
    all_native = manifest_covered | source_covered
    effective_covered = sorted(all_native & legacy_set)
    native_extensions = sorted(all_native - legacy_set)
    remaining = sorted(legacy_set - set(effective_covered))
    total_legacy = len(legacy_decorators)
    coverage_pct = round((len(effective_covered) / total_legacy) * 100.0, 2) if total_legacy > 0 else 0.0

    # FR-DP matrix and 0-NuGet compliance
    matrix_path = repo_root / "docs" / "architecture" / "fr_dp_matrix.json"
    fr_dp_errors = check_fr_dp_matrix.validate_matrix(matrix_path, repo_root)
    matrix_data = check_fr_dp_matrix.load_json_object(matrix_path)
    matrix_items = matrix_data.get("items", [])
    src_projects = sorted({item["project"] for item in matrix_items})

    # Count any external PackageReference across src/ and tests/
    external_pkg_count = 0
    for root_dir in (repo_root / "src", repo_root / "tests"):
        if root_dir.is_dir():
            for csproj in root_dir.rglob("*.csproj"):
                _, pkgs = check_fr_dp_matrix.parse_csproj(csproj, repo_root)
                external_pkg_count += len(pkgs)

    analyzer_path = repo_root / "src" / "Haa.Engine.Maa" / "MaaPipelineHandlerAnalyzer.cs"
    analyzer_present = analyzer_path.is_file()
    analyzer_supports_anchors = False
    if analyzer_present:
        analyzer_text = analyzer_path.read_text(encoding="utf-8", errors="replace")
        analyzer_supports_anchors = "IsAnchor" in analyzer_text and "RequiredRecognizers" in analyzer_text

    data = sanitize_object(
        {
            "stream": "haa_engine_migration_coverage",
            "schemaVersion": SCHEMA_VERSION,
            "collectedAtUtc": collected_at,
            "repository": DEFAULT_REPO_SLUG,
            "git": git_info,
            "migrationCoverage": {
                "legacyDecoratorTotal": total_legacy,
                "legacyDecorators": legacy_decorators,
                "coveredHandlerCount": len(effective_covered),
                "coveredHandlers": effective_covered,
                "nativeExtensionCount": len(native_extensions),
                "nativeExtensionHandlers": native_extensions,
                "remainingHandlerCount": len(remaining),
                "remainingHandlers": remaining,
                "coveragePercent": coverage_pct,
                "waves": waves_summary,
                "nativeAgentSourceScan": source_scan,
                "wave3PendingHandlers": [h for h in _WAVE3_EXPECTED_HANDLERS if h in remaining],
            },
            "frDpCompliance": {
                "valid": len(fr_dp_errors) == 0,
                "errorCount": len(fr_dp_errors),
                "itemCount": len(matrix_items),
                "srcProjectCount": len(src_projects),
                "srcProjects": src_projects,
                "externalNugetPackageCount": external_pkg_count,
                "zeroNugetCompliant": external_pkg_count == 0,
                "strictLowerTriangular": len(fr_dp_errors) == 0,
                "coreDecoupled": len(fr_dp_errors) == 0,
            },
            "zeroPythonReadiness": {
                "pipelineHandlerAnalyzerPresent": analyzer_present,
                "supportsAnchorsAndRecognizers": analyzer_supports_anchors,
                "zeroPythonEligibleForCoveredPipelines": analyzer_present and len(effective_covered) > 0,
                "blockersForFullZeroPythonCutover": remaining,
            },
        }
    )

    return ContextEnvelope(
        stream_key="migration",
        stream_name="haa_engine_migration_coverage",
        data_source="haa-engine-migration-audit",
        description=(
            "HAA-engine native handler migration coverage across Wave 1/2/3, "
            "strict lower-triangular FR-DP and zero-NuGet compliance, and "
            "MaaPipelineHandlerAnalyzer zero-Python cutover readiness."
        ),
        schema=(
            "JSON object: {stream, schemaVersion, collectedAtUtc, repository, git, "
            "migrationCoverage, frDpCompliance, zeroPythonReadiness}"
        ),
        annotations={
            "repo": DEFAULT_REPO_SLUG,
            "stream": "haa_engine_migration_coverage",
            "schemaVersion": SCHEMA_VERSION,
            "gitShortSha": git_info["shortSha"],
        },
        data=data,
    )


def _count_golden_cases(repo_root: Path) -> dict[str, Any]:
    golden_dir = repo_root / "tests" / "golden"
    manifest_path = golden_dir / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))

    shared_files = manifest.get("shared_fixtures", {})
    wave_fixture_count = 0
    total_cases = 0
    per_wave_cases: dict[str, int] = {}

    for wave in manifest.get("waves", []):
        wid = str(wave.get("id", "unknown"))
        w_cases = 0
        for h in wave.get("handlers", []):
            rel = h.get("fixture")
            if not rel:
                continue
            fpath = repo_root / rel
            if fpath.is_file():
                wave_fixture_count += 1
                try:
                    payload = json.loads(fpath.read_text(encoding="utf-8"))
                    cases = payload.get("cases", [])
                    if isinstance(cases, list):
                        w_cases += len(cases)
                except (OSError, json.JSONDecodeError):
                    pass
        per_wave_cases[wid] = w_cases
        total_cases += w_cases

    support_rules_cases = 0
    sr_path = golden_dir / "support_rules_golden.json"
    if sr_path.is_file():
        sr_data = json.loads(sr_path.read_text(encoding="utf-8"))
        for key in ("score_cases", "filter_cases", "cases", "valid_cases", "invalid_cases", "tests"):
            val = sr_data.get(key)
            if isinstance(val, list):
                support_rules_cases += len(val)

    replay_cases = 0
    rep_path = golden_dir / "support_replay_v1.json"
    if rep_path.is_file():
        rep_data = json.loads(rep_path.read_text(encoding="utf-8"))
        if isinstance(rep_data.get("episodes"), list):
            replay_cases = len(rep_data["episodes"])
        elif isinstance(rep_data.get("cases"), list):
            replay_cases = len(rep_data["cases"])
        elif isinstance(rep_data.get("records"), list):
            replay_cases = len(rep_data["records"])

    return {
        "sharedFixtureCount": len(shared_files),
        "waveFixtureCount": wave_fixture_count,
        "waveGoldenCases": per_wave_cases,
        "totalWaveGoldenCases": total_cases,
        "supportRulesGoldenCases": support_rules_cases,
        "supportReplayCases": replay_cases,
    }


def _run_replay_gate(repo_root: Path) -> dict[str, Any]:
    script = repo_root / "tools" / "verify_replay_gate.py"
    if not script.is_file():
        return {"executed": False, "ok": False, "reason": "verify_replay_gate.py missing"}
    proc = subprocess.run(
        [sys.executable, str(script)],
        cwd=str(repo_root),
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=60,
        check=False,
    )
    return {
        "executed": True,
        "ok": proc.returncode == 0,
        "summary": sanitize_text(proc.stdout.strip().splitlines()[-1]) if proc.stdout.strip() else "",
    }


def _collect_gh_ci_runs(repo_root: Path, skip_gh: bool = False) -> dict[str, Any]:
    if skip_gh:
        return {"available": False, "reason": "skipped"}
    gh_exe = shutil.which("gh")
    if not gh_exe:
        return {"available": False, "reason": "gh CLI not found"}
    try:
        proc = subprocess.run(
            [
                gh_exe,
                "run",
                "list",
                "--workflow",
                "ci.yml",
                "--limit",
                "5",
                "--json",
                "databaseId,status,conclusion,headSha,headBranch,event,createdAt,updatedAt",
            ],
            cwd=str(repo_root),
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=20,
            check=False,
        )
        if proc.returncode != 0:
            return {"available": False, "reason": f"gh exit={proc.returncode}"}
        runs = json.loads(proc.stdout or "[]")
        sanitized_runs = []
        for r in runs:
            sanitized_runs.append(
                {
                    "runId": r.get("databaseId"),
                    "status": r.get("status"),
                    "conclusion": r.get("conclusion"),
                    "headSha": str(r.get("headSha", ""))[:12],
                    "headBranch": r.get("headBranch"),
                    "event": r.get("event"),
                    "createdAt": r.get("createdAt"),
                    "updatedAt": r.get("updatedAt"),
                }
            )
        latest = sanitized_runs[0] if sanitized_runs else None
        return {
            "available": True,
            "workflow": "ci.yml",
            "latestRun": latest,
            "recentRuns": sanitized_runs,
        }
    except (OSError, subprocess.SubprocessError, json.JSONDecodeError) as exc:
        return {"available": False, "reason": sanitize_text(str(exc))}


def _collect_aot_metrics(
    haa_exe: Path | None,
    aot_metrics_json: Path | None,
    skip_mcp: bool = True,
) -> dict[str, Any]:
    raw: dict[str, Any] | None = None
    source = "none"

    if aot_metrics_json is not None and aot_metrics_json.is_file():
        raw = json.loads(aot_metrics_json.read_text(encoding="utf-8"))
        source = "aot_metrics_json"
    elif haa_exe is not None and haa_exe.is_file():
        companion_dll = haa_exe.parent / "haa.dll"
        if not companion_dll.exists():
            raw = verify_aot_release.verify_aot_release(
                haa_exe=haa_exe,
                max_size_mb=verify_aot_release.resolve_default_max_size_mb(),
                skip_mcp=skip_mcp,
            )
            source = "verify_aot_release"
        else:
            size_bytes = haa_exe.stat().st_size
            size_mb = round(size_bytes / (1024 * 1024), 3)
            default_budget_mb = verify_aot_release.resolve_default_max_size_mb()
            raw = {
                "ok": True,
                "haaExeBytes": size_bytes,
                "haaExeMb": size_mb,
                "maxSizeMb": default_budget_mb,
                "meetsIdealUnder5Mb": size_mb < 5.0,
                "mcpSmokeOk": False,
                "mcpToolCount": 0,
            }
            source = "framework_dependent_build"

    if raw is None:
        return {
            "measured": False,
            "source": source,
            "budgetMb": verify_aot_release.resolve_default_max_size_mb(),
            "idealTargetMb": 5.0,
            "coldStartBudgetMs": verify_aot_release.DEFAULT_MAX_COLD_START_MS,
            "rssBudgetMb": verify_aot_release.DEFAULT_MAX_RSS_MB,
        }

    size_bytes = int(raw.get("haaExeBytes", 0))
    size_mb = float(raw.get("haaExeMb", round(size_bytes / (1024 * 1024), 3)))
    budget_mb = float(raw.get("maxSizeMb", verify_aot_release.resolve_default_max_size_mb()))
    return {
        "measured": True,
        "source": source,
        "ok": bool(raw.get("ok", True)),
        "sizeBytes": size_bytes,
        "sizeMb": size_mb,
        "budgetMb": budget_mb,
        "idealTargetMb": 5.0,
        "withinBudget": size_mb <= budget_mb,
        "meetsIdealUnder5Mb": bool(raw.get("meetsIdealUnder5Mb", size_mb < 5.0)),
        "budgetHeadroomMb": round(budget_mb - size_mb, 3),
        "maxColdStartMs": raw.get("maxColdStartMs"),
        "coldStartHelpFirstMs": raw.get("coldStartHelpFirstMs"),
        "coldStartHelpMedianMs": raw.get("coldStartHelpMedianMs"),
        "coldStartVersionFirstMs": raw.get("coldStartVersionFirstMs"),
        "coldStartVersionMedianMs": raw.get("coldStartVersionMedianMs"),
        "coldStartDoctorFirstMs": raw.get("coldStartDoctorFirstMs"),
        "coldStartDoctorMedianMs": raw.get("coldStartDoctorMedianMs"),
        "maxRssMb": raw.get("maxRssMb"),
        "peakRssMb": raw.get("peakRssMb"),
        "rssWithinBudget": raw.get("rssWithinBudget"),
        "bloatCheckPassed": raw.get("bloatCheckPassed"),
        "doctorBackend": raw.get("doctorBackend"),
        "maaBackendVerified": raw.get("maaBackendVerified"),
        "zeroPythonVerified": raw.get("zeroPythonVerified"),
        "mcpSmokeOk": bool(raw.get("mcpSmokeOk", False)),
        "mcpToolCount": int(raw.get("mcpToolCount", 0) or 0),
        "mcpNegotiatedProtocol": raw.get("mcpNegotiatedProtocol"),
    }


def _collect_dotnet_test_counts(repo_root: Path, run_dotnet_tests: bool = False) -> dict[str, Any]:
    if not run_dotnet_tests:
        return {"executed": False, "suites": {}}
    dotnet = shutil.which("dotnet")
    if not dotnet:
        return {"executed": False, "reason": "dotnet not found", "suites": {}}

    suites = {
        "Haa.Engine.Tests": "tests/Haa.Engine.Tests/Haa.Engine.Tests.csproj",
        "Haa.Engine.Planner.Tests": "tests/Haa.Engine.Planner.Tests/Haa.Engine.Planner.Tests.csproj",
        "Haa.Engine.NativeAgent.Tests": "tests/Haa.Engine.NativeAgent.Tests/Haa.Engine.NativeAgent.Tests.csproj",
    }
    results: dict[str, Any] = {}
    total_passed = 0
    all_ok = True
    pass_re = re.compile(r"(\d+)\s+passed", re.IGNORECASE)
    for name, rel in suites.items():
        proj = repo_root / rel
        if not proj.is_file():
            continue
        proc = subprocess.run(
            [dotnet, "run", "--project", str(proj), "-c", "Release", "--no-build"],
            cwd=str(repo_root),
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=120,
            check=False,
        )
        ok = proc.returncode == 0
        all_ok = all_ok and ok
        passed = 0
        for line in proc.stdout.splitlines():
            m = pass_re.search(line)
            if m:
                passed = int(m.group(1))
        total_passed += passed
        results[name] = {"ok": ok, "passed": passed}

    return {"executed": True, "allOk": all_ok, "totalPassed": total_passed, "suites": results}


def collect_quality_and_perf(
    repo_root: Path,
    git_info: dict[str, str],
    collected_at: str,
    *,
    haa_exe: Path | None = None,
    aot_metrics_json: Path | None = None,
    perf_metrics_json: Path | None = None,
    skip_mcp: bool = True,
    skip_gh: bool = False,
    skip_replay_gate: bool = False,
    run_dotnet_tests: bool = False,
) -> ContextEnvelope:
    aot_metrics = _collect_aot_metrics(haa_exe=haa_exe, aot_metrics_json=aot_metrics_json, skip_mcp=skip_mcp)
    golden_counts = _count_golden_cases(repo_root)
    replay_gate = {"executed": False, "ok": None} if skip_replay_gate else _run_replay_gate(repo_root)
    dotnet_tests = _collect_dotnet_test_counts(repo_root, run_dotnet_tests=run_dotnet_tests)
    ci_workflow = _collect_gh_ci_runs(repo_root, skip_gh=skip_gh)

    avatar_v2_perf: dict[str, Any] = {"measured": False}
    extra_test_metrics: dict[str, Any] = {}
    if perf_metrics_json is not None and perf_metrics_json.is_file():
        perf_raw = json.loads(perf_metrics_json.read_text(encoding="utf-8"))
        if isinstance(perf_raw.get("avatarV2Perf"), dict):
            avatar_v2_perf = dict(perf_raw["avatarV2Perf"])
            avatar_v2_perf.setdefault("measured", True)
        if isinstance(perf_raw.get("tests"), dict):
            extra_test_metrics = dict(perf_raw["tests"])

    tests_block: dict[str, Any] = {
        "dotnetSuites": dotnet_tests,
        "goldenFixtures": golden_counts,
    }
    if extra_test_metrics:
        tests_block["reportedSummary"] = extra_test_metrics

    data = sanitize_object(
        {
            "stream": "haa_engine_quality_and_perf",
            "schemaVersion": SCHEMA_VERSION,
            "collectedAtUtc": collected_at,
            "repository": DEFAULT_REPO_SLUG,
            "git": git_info,
            "nativeAot": aot_metrics,
            "replayGate": replay_gate,
            "tests": tests_block,
            "avatarV2Perf": avatar_v2_perf,
            "ciWorkflow": ci_workflow,
        }
    )

    return ContextEnvelope(
        stream_key="quality",
        stream_name="haa_engine_quality_and_perf",
        data_source="haa-engine-ci-and-aot-metrics",
        description=(
            "HAA-engine NativeAOT haa.exe byte size and budget headroom, CLI cold-start "
            "latencies, golden and unit test counts, AvatarIdentifierV2 matching latency, "
            "and GitHub Actions ci.yml status."
        ),
        schema=(
            "JSON object: {stream, schemaVersion, collectedAtUtc, repository, git, "
            "nativeAot, replayGate, tests, avatarV2Perf, ciWorkflow}"
        ),
        annotations={
            "repo": DEFAULT_REPO_SLUG,
            "stream": "haa_engine_quality_and_perf",
            "schemaVersion": SCHEMA_VERSION,
            "gitShortSha": git_info["shortSha"],
        },
        data=data,
    )


def sanitize_doctor_report(raw_report: dict[str, Any]) -> dict[str, Any]:
    """Produce a strictly sanitized summary of `haa doctor --standalone` JSON."""
    ledger = raw_report.get("ledger") if isinstance(raw_report.get("ledger"), dict) else {}
    app_state = raw_report.get("appState") if isinstance(raw_report.get("appState"), dict) else {}
    inventory = raw_report.get("inventory") if isinstance(raw_report.get("inventory"), dict) else {}

    sanitized_checks: list[dict[str, Any]] = []
    native_handlers_info: dict[str, Any] = {}
    for chk in raw_report.get("checks", []) or []:
        if not isinstance(chk, dict):
            continue
        cid = str(chk.get("id", ""))
        entry: dict[str, Any] = {
            "id": cid,
            "category": str(chk.get("category", "")),
            "status": str(chk.get("status", "")),
            "message": sanitize_text(str(chk.get("message", ""))),
        }
        detail_raw = chk.get("detail")
        if isinstance(detail_raw, str) and detail_raw.strip():
            entry["detail"] = sanitize_text(detail_raw)
        sanitized_checks.append(entry)

        if cid == "native_agent.handlers" and isinstance(detail_raw, str):
            parsed: dict[str, str] = {}
            for seg in detail_raw.split(";"):
                if "=" in seg:
                    k, v = seg.split("=", 1)
                    parsed[k.strip()] = sanitize_text(v.strip())
            actions_csv = parsed.get("actions", "none")
            recos_csv = parsed.get("recognizers", "none")
            mods_csv = parsed.get("modules", "none")
            native_handlers_info = {
                "mode": parsed.get("mode", "unknown"),
                "actions": [] if actions_csv == "none" else [x for x in actions_csv.split(",") if x],
                "recognizers": [] if recos_csv == "none" else [x for x in recos_csv.split(",") if x],
                "modules": [] if mods_csv == "none" else [x for x in mods_csv.split(",") if x],
                "tinyOcr": parsed.get("tiny_ocr", "unknown"),
            }

    return sanitize_object(
        {
            "ok": bool(raw_report.get("ok", False)),
            "overallStatus": str(raw_report.get("overallStatus", "unknown")),
            "catalogLoaded": bool(raw_report.get("catalogLoaded", False)),
            "catalogTaskCount": int(raw_report.get("catalogTaskCount", 0) or 0),
            "catalogOptionCount": int(raw_report.get("catalogOptionCount", 0) or 0),
            "appState": {
                "exists": bool(app_state.get("exists", False)),
                "warningCount": len(app_state.get("warnings") or []),
                "warnings": [sanitize_text(str(w)) for w in (app_state.get("warnings") or [])],
            },
            "inventory": {
                "playerSpaceCount": len(inventory.get("playerSpaces") or []),
                "totalEventsApplied": int(inventory.get("totalEventsApplied", 0) or 0),
            },
            "ledger": {
                "totalIntents": int(ledger.get("totalIntents", 0) or 0),
                "activeCount": int(ledger.get("activeCount", 0) or 0),
                "outcomeUnknownCount": int(ledger.get("outcomeUnknownCount", 0) or 0),
                "failedCount": int(ledger.get("failedCount", 0) or 0),
                "succeededCount": int(ledger.get("succeededCount", 0) or 0),
                "stoppedCount": int(ledger.get("stoppedCount", 0) or 0),
                "cancelledCount": int(ledger.get("cancelledCount", 0) or 0),
                "lastEventSeq": int(ledger.get("lastEventSeq", 0) or 0),
                "recentTerminalReceiptCount": len(ledger.get("recentTerminalReceipts") or []),
                "recentErrorEventCount": len(ledger.get("recentErrorEvents") or []),
            },
            "nativeHandlers": native_handlers_info,
            "checks": sanitized_checks,
        }
    )


def _find_default_haa_exe(repo_root: Path) -> Path | None:
    candidates = [
        repo_root / "dist" / "win-x64" / "haa.exe",
        repo_root / "src" / "Haa.Cli" / "bin" / "Release" / "net10.0" / "haa.exe",
    ]
    for cand in candidates:
        if cand.is_file():
            return cand
    return None


def collect_runtime_health(
    repo_root: Path,
    git_info: dict[str, str],
    collected_at: str,
    *,
    haa_exe: Path | None = None,
    doctor_json: Path | None = None,
) -> ContextEnvelope:
    source = "unavailable"
    health_summary: dict[str, Any] = {"ok": False, "overallStatus": "unavailable"}

    if doctor_json is not None and doctor_json.is_file():
        raw = json.loads(doctor_json.read_text(encoding="utf-8"))
        health_summary = sanitize_doctor_report(raw)
        source = "doctor_json"
    else:
        exe = haa_exe if (haa_exe is not None and haa_exe.is_file()) else _find_default_haa_exe(repo_root)
        cmd_prefix: list[str] | None = None
        if exe is not None:
            cmd_prefix = [str(exe)]
            source = "haa_exe_standalone"
        else:
            dotnet = shutil.which("dotnet")
            cli_proj = repo_root / "src" / "Haa.Cli" / "Haa.Cli.csproj"
            if dotnet and cli_proj.is_file():
                cmd_prefix = [dotnet, "run", "--project", str(cli_proj), "-c", "Release", "--no-build", "--"]
                source = "dotnet_run_standalone"

        if cmd_prefix is not None:
            with tempfile.TemporaryDirectory(prefix="haa_stitch_doctor_") as tmp:
                tp = Path(tmp)
                syn_assets = e2e_mcp_smoke.create_synthetic_assets(tp)
                proc = subprocess.run(
                    [
                        *cmd_prefix,
                        "doctor",
                        "--root",
                        str(tp / "ws"),
                        "--assets",
                        str(syn_assets),
                        "--standalone",
                    ],
                    cwd=str(repo_root),
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    timeout=30,
                    check=False,
                )
                if proc.returncode == 0 and proc.stdout.strip():
                    raw = json.loads(proc.stdout)
                    health_summary = sanitize_doctor_report(raw)
                else:
                    source = f"{source}_failed"
                    health_summary = {
                        "ok": False,
                        "overallStatus": "error",
                        "exitCode": proc.returncode,
                    }

    data = sanitize_object(
        {
            "stream": "haa_engine_runtime_health",
            "schemaVersion": SCHEMA_VERSION,
            "collectedAtUtc": collected_at,
            "repository": DEFAULT_REPO_SLUG,
            "git": git_info,
            "doctorSource": source,
            "runtimeHealth": health_summary,
        }
    )

    return ContextEnvelope(
        stream_key="health",
        stream_name="haa_engine_runtime_health",
        data_source="haa-engine-doctor-and-ledger",
        description=(
            "Sanitized HAA-engine doctor --standalone diagnostics snapshot, native "
            "handler registration inventory, and execution ledger health summary."
        ),
        schema=(
            "JSON object: {stream, schemaVersion, collectedAtUtc, repository, git, "
            "doctorSource, runtimeHealth}"
        ),
        annotations={
            "repo": DEFAULT_REPO_SLUG,
            "stream": "haa_engine_runtime_health",
            "schemaVersion": SCHEMA_VERSION,
            "gitShortSha": git_info["shortSha"],
        },
        data=data,
    )


def load_context_state(state_path: Path) -> dict[str, Any]:
    if not state_path.is_file():
        return {"workspace": None, "contexts": {}}
    raw = json.loads(state_path.read_text(encoding="utf-8"))
    if not isinstance(raw, dict):
        return {"workspace": None, "contexts": {}}
    contexts = raw.get("contexts")
    if not isinstance(contexts, dict):
        contexts = {}
    return {"workspace": raw.get("workspace"), "contexts": dict(contexts)}


def save_context_state(state_path: Path, workspace: str, contexts: dict[str, str]) -> None:
    payload = {
        "schemaVersion": SCHEMA_VERSION,
        "workspace": workspace,
        "updatedAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "contexts": dict(sorted(contexts.items())),
    }
    state_path.parent.mkdir(parents=True, exist_ok=True)
    state_path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


def extract_context_id(response: dict[str, Any]) -> str | None:
    data = response.get("data") if isinstance(response.get("data"), dict) else response
    if not isinstance(data, dict):
        return None
    for key in ("id", "contextId"):
        val = data.get(key)
        if isinstance(val, str) and val.strip():
            return val.strip()
    name = data.get("name")
    if isinstance(name, str) and "/contexts/" in name:
        return name.rsplit("/contexts/", 1)[-1].strip()
    return None


def _extract_context_items(response: Any) -> list[dict[str, Any]]:
    if isinstance(response, list):
        return [item for item in response if isinstance(item, dict)]
    if not isinstance(response, dict):
        return []
    data = response.get("data")
    if isinstance(data, list):
        return [item for item in data if isinstance(item, dict)]
    if isinstance(data, dict):
        for key in ("items", "contexts"):
            val = data.get(key)
            if isinstance(val, list):
                return [item for item in val if isinstance(item, dict)]
    for key in ("items", "contexts"):
        val = response.get(key)
        if isinstance(val, list):
            return [item for item in val if isinstance(item, dict)]
    return []


def _context_sort_timestamp(item: dict[str, Any]) -> str:
    for key in ("updatedAt", "updateTime", "createdAt", "createTime"):
        val = item.get(key)
        if isinstance(val, str) and val.strip():
            return val.strip()
    data = item.get("data")
    if isinstance(data, dict):
        val = data.get("collectedAtUtc")
        if isinstance(val, str) and val.strip():
            return val.strip()
    return ""


def _extract_next_page_token(response: Any) -> str | None:
    if not isinstance(response, dict):
        return None
    for container in (response, response.get("data"), response.get("pagination"), response.get("meta")):
        if not isinstance(container, dict):
            continue
        for key in ("nextPageToken", "next_page_token", "pageToken"):
            val = container.get(key)
            if isinstance(val, str) and val.strip():
                return val.strip()
    return None


def find_remote_contexts_by_stream(
    stitch_cmd: list[str],
    workspace: str,
    repo_slug: str,
    envelopes: list[ContextEnvelope],
    cwd: Path,
) -> dict[str, str]:
    """Query existing Stitch workspace contexts across all pages and match them by repo + stream annotations.

    Selects the newest matching context ID deterministically when duplicates exist.
    Fails closed if the Stitch CLI command returns a non-zero exit code.
    """
    items: list[dict[str, Any]] = []
    page_token: str | None = None
    seen_tokens: set[str] = set()
    for _ in range(20):
        cmd_args = ["find", "contexts", "-w", workspace, "--page-size", "100", "--json"]
        if page_token:
            cmd_args.extend(["--page-token", page_token])
        resp = run_stitch_json(stitch_cmd, cmd_args, cwd=cwd)
        items.extend(_extract_context_items(resp))
        next_token = _extract_next_page_token(resp)
        if not next_token or next_token in seen_tokens:
            break
        seen_tokens.add(next_token)
        page_token = next_token

    if not items:
        return {}

    by_stream_name = {env.stream_name: env for env in envelopes}
    by_data_source = {env.data_source: env.stream_name for env in envelopes}
    candidates: dict[str, list[tuple[int, str, str]]] = {}

    for item in items:
        ctx_id = extract_context_id(item)
        if not ctx_id:
            continue
        annotations = item.get("annotations") if isinstance(item.get("annotations"), dict) else {}
        ann_repo = str(annotations.get("repo", "")).strip()
        ann_stream = str(annotations.get("stream", "")).strip()
        data_source = str(item.get("dataSource", "")).strip()

        if ann_repo and ann_repo != repo_slug:
            continue

        matched_stream: str | None = None
        match_rank = 0
        if ann_stream in by_stream_name and ann_repo == repo_slug:
            matched_stream = ann_stream
            match_rank = 2
        elif ann_stream in by_stream_name and not ann_repo:
            matched_stream = ann_stream
            match_rank = 1
        elif data_source in by_data_source:
            matched_stream = by_data_source[data_source]
            match_rank = 1 if ann_repo == repo_slug else 0

        if matched_stream is not None:
            ts = _context_sort_timestamp(item)
            candidates.setdefault(matched_stream, []).append((match_rank, ts, ctx_id))

    resolved: dict[str, str] = {}
    for stream_name, entries in candidates.items():
        entries.sort(key=lambda entry: (entry[0], entry[1], entry[2]), reverse=True)
        resolved[stream_name] = entries[0][2]
    return resolved


def build_context_command(
    *,
    mode: str,
    workspace: str,
    envelope: ContextEnvelope,
    existing_context_id: str | None = None,
    dry_run: bool = False,
) -> tuple[str, list[str]]:
    body = envelope.to_stitch_body()
    assert_payload_clean(body)
    json_str = json.dumps(body, separators=(",", ":"), ensure_ascii=True)

    if mode == "upsert" and existing_context_id:
        action = "edit"
        args = ["edit", "context", existing_context_id, "-w", workspace]
    elif mode in {"create", "upsert"}:
        action = "create"
        args = ["create", "context", "-w", workspace]
    else:
        raise ValueError(f"Unsupported mode: {mode!r} (expected 'create' or 'upsert')")

    if dry_run:
        args.append("--dry-run")
    args.extend(["--json", json_str])
    return action, args


def validate_stitch_schema(stitch_cmd: list[str], cwd: Path, check_edit: bool = False) -> dict[str, Any]:
    create_schema = run_stitch_json(stitch_cmd, ["create", "context", "--schema"], cwd=cwd)
    body_props = create_schema.get("properties", {}).get("body", {})
    required_fields = set(body_props.get("required", []))
    if not {"data", "description"}.issubset(required_fields):
        raise RuntimeError(f"Unexpected Stitch create context schema required fields: {sorted(required_fields)}")

    result: dict[str, Any] = {
        "createSchemaTitle": create_schema.get("title"),
        "createRequiredBodyFields": sorted(required_fields),
    }
    if check_edit:
        edit_schema = run_stitch_json(stitch_cmd, ["edit", "context", "--schema"], cwd=cwd)
        result["editSchemaTitle"] = edit_schema.get("title")
    return result


def build_upload_file_command(
    *,
    file_path: Path,
    workspace: str,
    display_name: str,
    description: str,
    dry_run: bool = False,
) -> list[str]:
    args = [
        "upload",
        "file",
        str(file_path),
        "-w",
        workspace,
        "--name",
        sanitize_text(display_name),
        "--description",
        sanitize_text(description),
        "--json",
    ]
    if dry_run:
        args.append("--dry-run")
    return args


def push_telemetry(
    *,
    repo_root: Path,
    workspace: str,
    mode: str = "upsert",
    dry_run: bool = False,
    streams: tuple[str, ...] = STREAM_KEYS,
    state_file: Path | None = None,
    stitch_exe: str = "stitch",
    haa_exe: Path | None = None,
    aot_metrics_json: Path | None = None,
    perf_metrics_json: Path | None = None,
    doctor_json: Path | None = None,
    skip_mcp: bool = True,
    skip_gh: bool = False,
    skip_replay_gate: bool = False,
    run_dotnet_tests: bool = False,
    upload_docs: bool = False,
    doc_paths: list[str] | None = None,
    trigger_loop: bool = False,
    loop_ids: list[str] | None = None,
) -> dict[str, Any]:
    collected_at = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
    git_info = _git_metadata(repo_root)
    stitch_cmd = resolve_stitch_command(stitch_exe)

    envelopes: list[ContextEnvelope] = []
    if "migration" in streams:
        envelopes.append(collect_migration_coverage(repo_root, git_info, collected_at))
    if "quality" in streams:
        envelopes.append(
            collect_quality_and_perf(
                repo_root,
                git_info,
                collected_at,
                haa_exe=haa_exe,
                aot_metrics_json=aot_metrics_json,
                perf_metrics_json=perf_metrics_json,
                skip_mcp=skip_mcp,
                skip_gh=skip_gh,
                skip_replay_gate=skip_replay_gate,
                run_dotnet_tests=run_dotnet_tests,
            )
        )
    if "health" in streams:
        envelopes.append(
            collect_runtime_health(
                repo_root,
                git_info,
                collected_at,
                haa_exe=haa_exe,
                doctor_json=doctor_json,
            )
        )

    state_path = state_file if state_file is not None else (repo_root / DEFAULT_STATE_FILE)
    state = load_context_state(state_path)
    contexts_map: dict[str, str] = dict(state["contexts"]) if state.get("workspace") in {None, workspace} else {}

    if mode == "upsert" and any(env.stream_name not in contexts_map for env in envelopes):
        remote_ids = find_remote_contexts_by_stream(
            stitch_cmd=stitch_cmd,
            workspace=workspace,
            repo_slug=DEFAULT_REPO_SLUG,
            envelopes=envelopes,
            cwd=repo_root,
        )
        for env in envelopes:
            if env.stream_name not in contexts_map and env.stream_name in remote_ids:
                contexts_map[env.stream_name] = remote_ids[env.stream_name]

    schema_check: dict[str, Any] | None = None
    if dry_run:
        has_existing = any(env.stream_name in contexts_map for env in envelopes)
        schema_check = validate_stitch_schema(stitch_cmd, cwd=repo_root, check_edit=(mode == "upsert" and has_existing))

    pushed: list[dict[str, Any]] = []
    for env in envelopes:
        existing_id = contexts_map.get(env.stream_name) if mode == "upsert" else None
        action, cmd_args = build_context_command(
            mode=mode,
            workspace=workspace,
            envelope=env,
            existing_context_id=existing_id,
            dry_run=dry_run,
        )
        resp = run_stitch_json(stitch_cmd, cmd_args, cwd=repo_root)
        ctx_id = existing_id if (dry_run and action == "edit") else (extract_context_id(resp) or existing_id)
        if not dry_run and ctx_id:
            contexts_map[env.stream_name] = ctx_id
        pushed.append(
            {
                "stream": env.stream_name,
                "dataSource": env.data_source,
                "action": action,
                "dryRun": dry_run,
                "contextId": ctx_id,
                "success": bool(resp.get("success", True)),
            }
        )

    if not dry_run and mode == "upsert" and contexts_map:
        save_context_state(state_path, workspace, contexts_map)

    uploaded_docs: list[dict[str, Any]] = []
    if upload_docs:
        targets: list[tuple[Path, str, str]] = []
        if doc_paths:
            for rel in doc_paths:
                p = (repo_root / rel).resolve() if not Path(rel).is_absolute() else Path(rel).resolve()
                targets.append((p, p.name, f"HAA-engine documentation artifact {p.name}"))
        else:
            for rel, name, desc in DEFAULT_UPLOAD_DOCS:
                p = (repo_root / rel).resolve()
                if p.is_file():
                    targets.append((p, name, desc))

        for p, name, desc in targets:
            if not p.is_file():
                raise FileNotFoundError(f"Upload doc not found: {p.name}")
            u_args = build_upload_file_command(
                file_path=p,
                workspace=workspace,
                display_name=name,
                description=desc,
                dry_run=dry_run,
            )
            u_resp = run_stitch_json(stitch_cmd, u_args, cwd=repo_root)
            uploaded_docs.append(
                {
                    "name": name,
                    "dryRun": dry_run,
                    "response": sanitize_object(u_resp),
                }
            )

    loop_trigger_result: dict[str, Any] | None = None
    if trigger_loop:
        target_loops = list(loop_ids or [])
        if not target_loops:
            loops_resp = run_stitch_json(stitch_cmd, ["find", "loops", "-w", workspace, "--json"], cwd=repo_root)
            for item in loops_resp.get("data", {}).get("items", []):
                if isinstance(item, dict) and item.get("id"):
                    target_loops.append(str(item["id"]))
        gen_body = {"priorities": target_loops} if target_loops else {}
        gen_args = ["generate", "insights", "-w", workspace]
        if dry_run:
            gen_args.append("--dry-run")
        gen_args.extend(["--json", json.dumps(gen_body, separators=(",", ":"))])
        gen_resp = run_stitch_json(stitch_cmd, gen_args, cwd=repo_root)
        loop_trigger_result = {
            "priorities": target_loops,
            "dryRun": dry_run,
            "response": sanitize_object(gen_resp),
        }

    return {
        "ok": True,
        "workspace": workspace,
        "mode": mode,
        "dryRun": dry_run,
        "gitShortSha": git_info["shortSha"],
        "schemaCheck": schema_check,
        "contexts": pushed,
        "uploadedDocs": uploaded_docs,
        "loopTrigger": loop_trigger_result,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Collect and push objective HAA-engine telemetry contexts to Stitch Loop."
    )
    parser.add_argument("--repo-root", default=str(REPO_ROOT), help="Repository root directory")
    parser.add_argument("--workspace", default=None, help="Stitch workspace ID (defaults to STITCH_WORKSPACE or .stitch.json)")
    parser.add_argument("--mode", choices=("create", "upsert"), default="upsert", help="Context write mode (default: upsert)")
    parser.add_argument("--dry-run", action="store_true", help="Validate Stitch schema and payloads via stitch --dry-run without mutating")
    parser.add_argument(
        "--streams",
        default="migration,quality,health",
        help="Comma-separated streams to publish: migration,quality,health",
    )
    parser.add_argument("--state-file", default=None, help="Path to local context ID state file (default: .stitch-context-ids.json)")
    parser.add_argument("--stitch-exe", default="stitch", help="Stitch CLI binary or command name")
    parser.add_argument("--haa-exe", default=None, help="Optional path to NativeAOT haa.exe for live size/latency/doctor metrics")
    parser.add_argument("--aot-metrics-json", default=None, help="Optional JSON output from tools/verify_aot_release.py")
    parser.add_argument("--perf-metrics-json", default=None, help="Optional JSON with avatarV2Perf and tests summary")
    parser.add_argument("--doctor-json", default=None, help="Optional pre-captured haa doctor --standalone JSON")
    parser.add_argument("--include-mcp-smoke", action="store_true", help="Include MCP E2E smoke when measuring --haa-exe")
    parser.add_argument("--skip-gh", action="store_true", help="Skip GitHub CLI workflow history collection")
    parser.add_argument("--skip-replay-gate", action="store_true", help="Skip running verify_replay_gate.py")
    parser.add_argument("--run-dotnet-tests", action="store_true", help="Run dotnet test suites (--no-build) for live pass counts")
    parser.add_argument("--upload-docs", action="store_true", help="Upload architecture and skill docs via stitch upload file")
    parser.add_argument("--doc", dest="docs", action="append", default=None, help="Specific doc path to upload (repeatable)")
    parser.add_argument("--trigger-loop", action="store_true", help="Trigger Stitch Loop insight generation after pushing contexts")
    parser.add_argument("--loop-id", dest="loop_ids", action="append", default=None, help="Specific Stitch loop ID to target (repeatable)")
    args = parser.parse_args(argv)

    repo_root = Path(args.repo_root).resolve()
    workspace = resolve_workspace_id(repo_root, args.workspace)
    selected_streams = tuple(s.strip() for s in args.streams.split(",") if s.strip())
    for s in selected_streams:
        if s not in STREAM_KEYS:
            raise ValueError(f"Unknown stream {s!r}; expected subset of {STREAM_KEYS}")

    result = push_telemetry(
        repo_root=repo_root,
        workspace=workspace,
        mode=args.mode,
        dry_run=args.dry_run,
        streams=selected_streams,
        state_file=Path(args.state_file).resolve() if args.state_file else None,
        stitch_exe=args.stitch_exe,
        haa_exe=Path(args.haa_exe).resolve() if args.haa_exe else None,
        aot_metrics_json=Path(args.aot_metrics_json).resolve() if args.aot_metrics_json else None,
        perf_metrics_json=Path(args.perf_metrics_json).resolve() if args.perf_metrics_json else None,
        doctor_json=Path(args.doctor_json).resolve() if args.doctor_json else None,
        skip_mcp=not args.include_mcp_smoke,
        skip_gh=args.skip_gh,
        skip_replay_gate=args.skip_replay_gate,
        run_dotnet_tests=args.run_dotnet_tests,
        upload_docs=args.upload_docs,
        doc_paths=args.docs,
        trigger_loop=args.trigger_loop,
        loop_ids=args.loop_ids,
    )
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
