"""Verify a published NativeAOT single-file `haa.exe` release artifact.

Checks enforced:
1. Single-file NativeAOT verification: `haa.exe` exists, begins with PE `MZ` header,
   and has no managed `haa.dll` companion in its directory.
2. Size gate: `haa.exe` byte size <= `--max-size-mb` (default 8.0 MB; reports `< 5.0 MB` ideal target).
3. Cold-start latency measurement for `haa.exe --help`, `haa.exe version`, and
   `haa.exe doctor --standalone [--agent-mode disabled]` (plus optional upper bound gate
   `--max-cold-start-ms`), executed under a Python-free child environment by default.
4. Optional `SHA256SUMS.txt` and release `.zip` archive verification.
5. Full live official MCP Python SDK E2E smoke test directly against the NativeAOT `haa.exe`
   binary (`tools/e2e_mcp_smoke.py`), using `--agent-mode disabled` and the scrubbed
   Python-free environment by default.
"""

from __future__ import annotations

import argparse
import asyncio
from collections.abc import Mapping
import hashlib
import json
import os
from pathlib import Path
import re
import statistics
import subprocess
import sys
import tempfile
import time
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[1]
if str(REPO_ROOT / "tools") not in sys.path:
    sys.path.insert(0, str(REPO_ROOT / "tools"))

import e2e_mcp_smoke  # noqa: E402

_PYTHON_ENV_VARS = frozenset({"PYTHON", "PYTHONHOME", "PYTHONPATH"})
_PYTHON_PATH_SEGMENTS = frozenset(
    {
        "pyenv",
        ".pyenv",
        "pyenv-win",
        "miniconda",
        "miniconda3",
        "anaconda",
        "anaconda3",
        "conda",
        "mambaforge",
        "miniforge3",
        "venv",
        ".venv",
        "virtualenv",
        "pipx",
        "poetry",
    }
)
_PYTHON_BIN_NAMES = ("python.exe", "python3.exe", "pythonw.exe", "py.exe", "python", "python3")
_DRIVE_PREFIX_RE = re.compile(r"^[a-z]:")


def _normalize_path_entry(entry: str) -> str:
    return entry.strip().strip('"').replace("\\", "/").rstrip("/").lower()


def _is_protected_system_dir(normalized: str) -> bool:
    if normalized in {"/bin", "/usr/bin", "/sbin", "/usr/sbin"}:
        return True
    without_drive = _DRIVE_PREFIX_RE.sub("", normalized)
    if without_drive in {
        "/windows",
        "/windows/system32",
        "/windows/syswow64",
        "/program files/dotnet",
        "/program files (x86)/dotnet",
    }:
        return True
    if without_drive.startswith("/windows/system32/") or without_drive.startswith("/windows/syswow64/"):
        return True
    return False


def _current_python_dirs() -> set[str]:
    dirs: set[str] = set()
    candidates = [
        Path(sys.executable).parent,
        Path(sys.executable).resolve().parent,
        Path(sys.prefix),
        Path(sys.prefix).resolve(),
        Path(sys.base_prefix),
        Path(sys.base_prefix).resolve(),
    ]
    for path in candidates:
        dirs.add(_normalize_path_entry(str(path)))
        for sub in ("Scripts", "bin"):
            dirs.add(_normalize_path_entry(str(path / sub)))
    return dirs


def _is_python_path_entry(entry: str, current_py_dirs: set[str]) -> bool:
    normalized = _normalize_path_entry(entry)
    if not normalized or _is_protected_system_dir(normalized):
        return False
    if normalized in current_py_dirs:
        return True
    if normalized.endswith("/microsoft/windowsapps"):
        return True

    segments = [seg for seg in _DRIVE_PREFIX_RE.sub("", normalized).split("/") if seg]
    for seg in segments:
        if seg.startswith("python") or seg in _PYTHON_PATH_SEGMENTS:
            return True

    try:
        candidate_dir = Path(entry.strip().strip('"'))
        if candidate_dir.is_dir():
            for bin_name in _PYTHON_BIN_NAMES:
                if (candidate_dir / bin_name).is_file():
                    return True
    except OSError:
        pass

    return False


def build_python_free_env(
    base_env: Mapping[str, str] | None = None,
    *,
    pathsep: str | None = None,
) -> dict[str, str]:
    """Return a child process environment with Python directories and env vars stripped.

    Preserves Windows system directories (such as System32) required for native DLL loading.
    """
    source = os.environ if base_env is None else base_env
    env: dict[str, str] = {}
    current_py_dirs = _current_python_dirs()

    for key, value in source.items():
        if key.upper() in _PYTHON_ENV_VARS:
            continue
        if key.upper() == "PATH":
            effective_sep = pathsep
            if effective_sep is None:
                if ";" in value and (":\\" in value or ":/" in value):
                    effective_sep = ";"
                else:
                    effective_sep = os.pathsep
            entries = [part for part in value.split(effective_sep) if part.strip()]
            kept = [part for part in entries if not _is_python_path_entry(part, current_py_dirs)]
            env[key] = effective_sep.join(kept)
        else:
            env[key] = value

    return env


def compute_sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest().lower()


def verify_sha256sums(sums_path: Path, expected_files: list[Path]) -> dict[str, str]:
    if not sums_path.is_file():
        raise FileNotFoundError(f"SHA256SUMS file not found: {sums_path}")

    entries: dict[str, str] = {}
    for raw_line in sums_path.read_text(encoding="utf-8").splitlines():
        line = raw_line.strip()
        if not line:
            continue
        parts = line.split(None, 1)
        if len(parts) != 2:
            raise ValueError(f"Malformed SHA256SUMS line: {raw_line!r}")
        digest, name = parts[0].strip().lower(), parts[1].strip().lstrip("*")
        if len(digest) != 64:
            raise ValueError(f"Invalid SHA-256 digest length in {sums_path}: {digest!r}")
        entries[Path(name).name] = digest

    verified: dict[str, str] = {}
    for target in expected_files:
        if not target.is_file():
            raise FileNotFoundError(f"Expected hashed artifact missing: {target}")
        actual = compute_sha256(target)
        recorded = entries.get(target.name)
        if recorded is None:
            raise ValueError(f"Artifact '{target.name}' not listed in {sums_path}")
        if actual != recorded:
            raise ValueError(
                f"SHA-256 mismatch for '{target.name}': actual={actual}, recorded={recorded}"
            )
        verified[target.name] = actual

    return verified


def measure_command_ms(
    args: list[str],
    runs: int = 3,
    env: dict[str, str] | None = None,
) -> tuple[float, float, str]:
    samples: list[float] = []
    last_stdout = ""
    for _ in range(max(1, runs)):
        start = time.perf_counter()
        proc = subprocess.run(
            args,
            capture_output=True,
            text=True,
            encoding="utf-8",
            env=env,
            timeout=15,
            check=False,
        )
        elapsed_ms = (time.perf_counter() - start) * 1000.0
        if proc.returncode != 0:
            raise RuntimeError(
                f"Command failed (exit={proc.returncode}): {args}\nstderr={proc.stderr}\nstdout={proc.stdout}"
            )
        samples.append(elapsed_ms)
        last_stdout = proc.stdout
    return round(samples[0], 2), round(statistics.median(samples), 2), last_stdout


def verify_aot_release(
    haa_exe: Path,
    max_size_mb: float = 8.0,
    max_cold_start_ms: float = 2000.0,
    zip_path: Path | None = None,
    sha256sums_path: Path | None = None,
    assets_dir: Path | None = None,
    skip_mcp: bool = False,
    zero_python: bool = True,
) -> dict:
    haa_exe = haa_exe.resolve()
    if not haa_exe.is_file():
        raise FileNotFoundError(f"NativeAOT binary not found: {haa_exe}")

    # 1. Verify true NativeAOT PE single-file (no companion haa.dll)
    header = haa_exe.read_bytes()[:2]
    if header != b"MZ":
        raise ValueError(f"Expected Windows PE binary starting with MZ, got {header!r}")

    companion_dll = haa_exe.parent / "haa.dll"
    if companion_dll.exists():
        raise RuntimeError(
            f"Found managed companion '{companion_dll}' next to '{haa_exe}'; expected standalone NativeAOT single-file binary."
        )

    # 2. Enforce binary size gate
    size_bytes = haa_exe.stat().st_size
    size_mb = round(size_bytes / (1024 * 1024), 3)
    max_bytes = int(max_size_mb * 1024 * 1024)
    if size_bytes > max_bytes:
        raise RuntimeError(
            f"NativeAOT binary size {size_mb:.3f} MB ({size_bytes} bytes) exceeds limit {max_size_mb:.2f} MB ({max_bytes} bytes)."
        )

    child_env = build_python_free_env() if zero_python else None
    agent_mode = "disabled" if zero_python else None

    # 3. Cold-start latency checks (`--help`, `version`, `doctor --standalone [--agent-mode disabled]`)
    help_first_ms, help_median_ms, help_out = measure_command_ms(
        [str(haa_exe), "--help"],
        runs=3,
        env=child_env,
    )
    if "haa - HAA-engine CLI" not in help_out:
        raise RuntimeError(f"Unexpected --help output: {help_out!r}")

    ver_first_ms, ver_median_ms, ver_out = measure_command_ms(
        [str(haa_exe), "version"],
        runs=3,
        env=child_env,
    )
    if not ver_out.strip().startswith("haa-engine"):
        raise RuntimeError(f"Unexpected version output: {ver_out!r}")

    with tempfile.TemporaryDirectory(prefix="haa_aot_doctor_") as tmp:
        tmp_path = Path(tmp)
        syn_assets = (
            assets_dir
            if assets_dir is not None and (assets_dir / "interface.json").is_file()
            else e2e_mcp_smoke.create_synthetic_assets(tmp_path)
        )
        doctor_args = [
            str(haa_exe),
            "doctor",
            "--root",
            str(tmp_path / "ws"),
            "--assets",
            str(syn_assets),
            "--standalone",
        ]
        if agent_mode is not None:
            doctor_args.extend(["--agent-mode", agent_mode])
        doc_first_ms, doc_median_ms, doc_out = measure_command_ms(
            doctor_args,
            runs=3,
            env=child_env,
        )
        doc_report = json.loads(doc_out)
        if not doc_report.get("ok") or not doc_report.get("catalogLoaded"):
            raise RuntimeError(
                f"haa doctor failed on NativeAOT binary (cmd={doctor_args}): {doc_report}"
            )

    if help_median_ms > max_cold_start_ms:
        raise RuntimeError(
            f"Cold-start median latency for --help ({help_median_ms:.2f} ms) exceeds limit {max_cold_start_ms:.2f} ms."
        )

    # 4. Optional zip & SHA256SUMS verification
    zip_entries: list[str] = []
    if zip_path is not None:
        zip_path = zip_path.resolve()
        if not zip_path.is_file():
            raise FileNotFoundError(f"Release zip not found: {zip_path}")
        with zipfile.ZipFile(zip_path, "r") as zf:
            bad = zf.testzip()
            if bad is not None:
                raise RuntimeError(f"Corrupt entry in release zip: {bad}")
            zip_entries = zf.namelist()
            if not any(Path(n).name.lower() == "haa.exe" for n in zip_entries):
                raise RuntimeError(f"Release zip missing haa.exe: {zip_entries}")

    sha256_verified: dict[str, str] = {}
    if sha256sums_path is not None:
        targets = [haa_exe]
        if zip_path is not None:
            targets.append(zip_path)
        sha256_verified = verify_sha256sums(sha256sums_path.resolve(), targets)

    # 5. Live official MCP SDK E2E smoke directly against NativeAOT haa.exe
    mcp_summary: dict | None = None
    if not skip_mcp:
        mcp_summary = asyncio.run(
            asyncio.wait_for(
                e2e_mcp_smoke.run_e2e(
                    repo_root=REPO_ROOT,
                    dotnet_exe=os.environ.get("DOTNET_EXE", "dotnet"),
                    assets_dir=assets_dir,
                    haa_bin=haa_exe,
                    agent_mode=agent_mode,
                    child_env=child_env,
                ),
                timeout=60,
            )
        )
        if mcp_summary.get("launchMode") != "native-bin":
            raise RuntimeError(f"Expected native-bin launch mode, got {mcp_summary}")

    return {
        "ok": True,
        "haaExePath": str(haa_exe),
        "haaExeBytes": size_bytes,
        "haaExeMb": size_mb,
        "maxSizeMb": max_size_mb,
        "meetsIdealUnder5Mb": size_mb < 5.0,
        "haaExeSha256": compute_sha256(haa_exe),
        "coldStartHelpFirstMs": help_first_ms,
        "coldStartHelpMedianMs": help_median_ms,
        "coldStartVersionFirstMs": ver_first_ms,
        "coldStartVersionMedianMs": ver_median_ms,
        "coldStartDoctorFirstMs": doc_first_ms,
        "coldStartDoctorMedianMs": doc_median_ms,
        "zeroPythonVerified": bool(zero_python),
        "zipVerified": bool(zip_path),
        "zipEntryCount": len(zip_entries),
        "sha256Verified": bool(sha256_verified),
        "sha256Digests": sha256_verified,
        "mcpSmokeOk": mcp_summary is not None,
        "mcpToolCount": mcp_summary.get("toolCount") if mcp_summary else 0,
        "mcpNegotiatedProtocol": mcp_summary.get("negotiatedProtocol") if mcp_summary else None,
        "mcpSdkVersion": mcp_summary.get("mcpSdkVersion") if mcp_summary else None,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify NativeAOT single-file haa.exe release artifact.")
    parser.add_argument("--haa-exe", required=True, help="Path to published NativeAOT haa.exe")
    parser.add_argument("--max-size-mb", type=float, default=8.0, help="Hard max size gate in MiB (default: 8.0)")
    parser.add_argument(
        "--max-cold-start-ms",
        type=float,
        default=2000.0,
        help="Max allowed median cold-start latency for --help in ms (default: 2000.0)",
    )
    parser.add_argument("--zip", dest="zip_path", default=None, help="Optional release zip to verify")
    parser.add_argument("--sha256sums", default=None, help="Optional SHA256SUMS.txt to verify")
    parser.add_argument("--assets", default=None, help="Optional HAA assets directory")
    parser.add_argument("--skip-mcp", action="store_true", help="Skip MCP E2E smoke test")
    parser.add_argument(
        "--no-zero-python",
        action="store_true",
        help="Disable zero-Python environment scrubbing and --agent-mode disabled verification",
    )
    args = parser.parse_args(argv)

    result = verify_aot_release(
        haa_exe=Path(args.haa_exe),
        max_size_mb=args.max_size_mb,
        max_cold_start_ms=args.max_cold_start_ms,
        zip_path=Path(args.zip_path) if args.zip_path else None,
        sha256sums_path=Path(args.sha256sums) if args.sha256sums else None,
        assets_dir=Path(args.assets) if args.assets else None,
        skip_mcp=args.skip_mcp,
        zero_python=not args.no_zero_python,
    )
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
