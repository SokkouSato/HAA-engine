"""Pure Python 3.12 stdlib golden fixture capture and manifest refresh tool.

Usage:
  # Refresh SHA-256 digests in tests/golden/manifest.json offline:
  python tools/capture_golden_fixtures.py --refresh-hashes

  # Capture provenance, verify @AgentServer.custom_action decorators and support_rules.py
  # against a local HAA-wt-exp-lite checkout:
  HAA_LEGACY_REPO_DIR=/path/to/HAA-wt-exp-lite python tools/capture_golden_fixtures.py
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from typing import Any

REPO_ROOT_DEFAULT = Path(__file__).resolve().parents[1]
if str(REPO_ROOT_DEFAULT / "tools") not in sys.path:
    sys.path.insert(0, str(REPO_ROOT_DEFAULT / "tools"))

import verify_replay_gate as gate

_COMMIT_SHA_RE = re.compile(r"^[0-9a-f]{40}$")


def resolve_git_commit_sha(repo_dir: Path) -> str | None:
    try:
        proc = subprocess.run(
            ["git", "-C", str(repo_dir), "rev-parse", "HEAD"],
            capture_output=True,
            text=True,
            check=False,
            timeout=10,
        )
    except OSError:
        return None
    if proc.returncode != 0:
        return None
    sha = proc.stdout.strip().lower()
    return sha if _COMMIT_SHA_RE.match(sha) else None


def recompute_manifest_hashes(repo_root: Path, manifest: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    shared = manifest.get("shared_fixtures") or {}
    for key, entry in shared.items():
        fpath = (repo_root / entry["path"]).resolve()
        if not fpath.is_file():
            errors.append(f"Shared fixture missing: {entry['path']}")
            continue
        entry["sha256"] = gate.sha256_file(fpath)

    for wave in manifest.get("waves") or []:
        for h in wave.get("handlers") or []:
            fpath = (repo_root / h["fixture"]).resolve()
            if not fpath.is_file():
                errors.append(f"Handler fixture missing: {h['fixture']}")
                continue
            h["sha256"] = gate.sha256_file(fpath)
    return errors


def capture_golden_manifest(
    repo_root: Path,
    manifest_path: Path,
    legacy_repo_dir: Path | None = None,
    refresh_hashes_only: bool = False,
    commit_sha_override: str | None = None,
    check_only: bool = False,
) -> tuple[bool, dict[str, Any], list[str]]:
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    errors: list[str] = []

    errors.extend(recompute_manifest_hashes(repo_root, manifest))
    if errors:
        return False, manifest, errors

    if not refresh_hashes_only:
        if legacy_repo_dir is None:
            return False, manifest, [
                "Legacy repo path required: set HAA_LEGACY_REPO_DIR or pass --legacy-repo (or use --refresh-hashes)."
            ]
        if not legacy_repo_dir.is_dir():
            return False, manifest, [f"Legacy repository directory not found: {legacy_repo_dir}"]

        legacy_errors = gate.verify_legacy_repo(repo_root, manifest, legacy_repo_dir, strict=True)
        if legacy_errors:
            return False, manifest, legacy_errors

        sha = (commit_sha_override or "").strip().lower() or resolve_git_commit_sha(legacy_repo_dir)
        if not sha or not _COMMIT_SHA_RE.match(sha):
            return False, manifest, [
                f"Unable to determine 40-char git commit SHA from {legacy_repo_dir}; pass --commit-sha if non-git."
            ]

        decorators = sorted(gate.scan_legacy_decorators(legacy_repo_dir))
        manifest["legacy_repo"] = {
            "name": "HAA-wt-exp-lite",
            "commit_sha": sha,
            "captured_at_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "source": "legacy_checkout",
            "discovered_decorators": decorators,
        }

    rendered = json.dumps(manifest, indent=2, ensure_ascii=False) + "\n"
    if check_only:
        current = manifest_path.read_text(encoding="utf-8")
        if current != rendered:
            return False, manifest, [f"Manifest out of date: {manifest_path}"]
        return True, manifest, []

    manifest_path.write_text(rendered, encoding="utf-8", newline="\n")
    return True, manifest, []


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Capture/validate golden fixtures from HAA-wt-exp-lite and update tests/golden/manifest.json."
    )
    parser.add_argument("--repo-root", default=".", help="HAA-engine repository root")
    parser.add_argument("--manifest", default=None, help="Path to manifest.json")
    parser.add_argument(
        "--legacy-repo",
        default=os.environ.get("HAA_LEGACY_REPO_DIR"),
        help="Path to local HAA-wt-exp-lite checkout (defaults to HAA_LEGACY_REPO_DIR)",
    )
    parser.add_argument(
        "--refresh-hashes",
        action="store_true",
        help="Recompute fixture SHA-256 digests in manifest.json without requiring HAA_LEGACY_REPO_DIR",
    )
    parser.add_argument(
        "--commit-sha",
        default=None,
        help="Optional explicit 40-char legacy commit SHA (useful for non-git exports)",
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="Verify manifest is up-to-date without writing changes",
    )
    args = parser.parse_args(argv)

    repo_root = Path(args.repo_root).resolve()
    manifest_path = Path(args.manifest).resolve() if args.manifest else (repo_root / "tests" / "golden" / "manifest.json")
    legacy_dir = Path(args.legacy_repo).resolve() if args.legacy_repo else None

    ok, manifest, errors = capture_golden_manifest(
        repo_root=repo_root,
        manifest_path=manifest_path,
        legacy_repo_dir=legacy_dir,
        refresh_hashes_only=args.refresh_hashes,
        commit_sha_override=args.commit_sha,
        check_only=args.check,
    )
    if not ok:
        for err in errors:
            print(f"[FAIL] {err}", file=sys.stderr)
        return 1

    print(
        f"[OK] Golden manifest {'verified' if args.check else 'updated'}: {manifest_path} "
        f"(commit_sha={manifest['legacy_repo']['commit_sha']})"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
