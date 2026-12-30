"""Verify a published NativeAOT single-file `haa` / `haa.exe` release artifact.

Checks enforced:
1. Single-file NativeAOT verification: binary exists, begins with Windows PE (`MZ`) or
   Linux ELF (`\\x7fELF`) header, and has no managed companion files (`haa.dll`,
   `haa.runtimeconfig.json`, `haa.deps.json`) in its directory.
2. Size gate: binary byte size <= `--max-size-mb` / `HAA_MAX_AOT_SIZE_MB` (default 16.0 MiB; `<= 0` disables hard cap while still reporting byte/MiB size and `< 5.0 MiB` ideal target).
3. Cold-start latency and peak RSS measurement for `haa --help`, `haa version`,
   idle `haa doctor --standalone [--backend maa --agent-mode disabled]`, and an
   eager-loaded `haa doctor` pass (`HAA_DOCTOR_EAGER_LOAD_ASSETS=1`) against staged or
   fixture vision assets (enforcing `--max-cold-start-ms` default 1500.0 ms on `--help`
   and idle `doctor`, and `--max-rss-mb` default 46.0 MiB peak resident memory across all
   passes), executed under a Python-free and ADB-scrubbed child environment by default.
4. Bundle/publish bloat check (forbidding Python/OpenBLAS artifacts) and optional
   `SHA256SUMS.txt` + release `.zip` archive verification (including required bundle entries).
5. Full live official MCP Python SDK E2E smoke test directly against the NativeAOT binary
   (`tools/e2e_mcp_smoke.py`), using `--agent-mode disabled`, `--backend maa` on
   standalone read-only `haa mcp`, and the scrubbed Python-free environment by default.
"""

from __future__ import annotations

import argparse
import asyncio
from collections.abc import Iterable, Mapping
import ctypes
import fnmatch
import hashlib
import json
import os
from pathlib import Path
import re
import selectors
import statistics
import struct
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
_ADB_ENV_VARS = frozenset({"ANDROID_HOME", "ANDROID_SDK_ROOT", "HAA_ADB_PATH"})
_ADB_BIN_NAMES = ("adb.exe", "adb")
_DRIVE_PREFIX_RE = re.compile(r"^[a-z]:")

REQUIRED_MAA_DOCTOR_CHECKS = (
    "maa.runtime",
    "maa.adb",
    "maa.devices",
    "native_agent.handlers",
    "native_agent.tiny_ocr",
)
REQUIRED_HAA32_MULTI_ZIP_ENTRIES = (
    "assets/model/ocr_tiny/haa_text.dll",
    "assets/model/ocr_tiny/multi.bin",
)
REQUIRED_TINY_OCR_ZIP_ENTRIES = (
    "assets/model/ocr_tiny/haa_ocr_tiny.dll",
    "assets/model/ocr_tiny/rec_v6_tiny.f16.bin",
    "assets/model/ocr_tiny/keys_v6_tiny.txt",
)
FORBIDDEN_BLOAT_PATTERNS = (
    "python*.dll",
    "python*.exe",
    "*openblas*",
    "*.pyd",
    "*.pyc",
)
DEFAULT_MAX_SIZE_MB = 16.0
DEFAULT_MAX_COLD_START_MS = 1500.0
DEFAULT_MAX_RSS_MB = 46.0
EAGER_LOAD_ASSETS_ENV_VAR = "HAA_DOCTOR_EAGER_LOAD_ASSETS"


def resolve_default_max_size_mb(env: Mapping[str, str] | None = None) -> float:
    raw = (os.environ if env is None else env).get("HAA_MAX_AOT_SIZE_MB", "").strip()
    return float(raw) if raw else DEFAULT_MAX_SIZE_MB


def detect_binary_format(binary_path: Path) -> str:
    """Detect whether a published NativeAOT binary is Windows PE (`MZ`) or Linux ELF (`\\x7fELF`)."""
    with binary_path.open("rb") as f:
        header = f.read(4)
    if header.startswith(b"MZ"):
        return "pe"
    if header == b"\x7fELF":
        return "elf"
    raise ValueError(
        f"Expected Windows PE (MZ) or Linux ELF (\\x7fELF) binary, got {header!r}"
    )


def check_no_managed_companions(binary_path: Path) -> None:
    """Reject framework-dependent managed companion artifacts next to a NativeAOT binary."""
    stems = {binary_path.stem.lower(), "haa"}
    candidates: list[str] = []
    for stem in sorted(stems):
        candidates.extend(
            [
                f"{stem}.dll",
                f"{stem}.runtimeconfig.json",
                f"{stem}.deps.json",
            ]
        )
    for name in candidates:
        companion = binary_path.parent / name
        if companion.exists():
            raise RuntimeError(
                f"Found managed companion '{companion}' next to '{binary_path}'; "
                "expected standalone NativeAOT single-file binary."
            )


def _encode_npy(dtype_descr: str, shape: tuple[int, ...], payload: bytes) -> bytes:
    """Encode a NumPy .npy v1.0 binary buffer using Python stdlib only."""
    shape_str = f"({shape[0]},)" if len(shape) == 1 else "(" + ", ".join(str(d) for d in shape) + ")"
    header_dict = f"{{'descr': '{dtype_descr}', 'fortran_order': False, 'shape': {shape_str}, }}"
    header_bytes = header_dict.encode("latin-1") + b"\n"
    # Total preamble (6 magic + 2 version + 2 header_len + len(header_bytes)) must be 64-byte aligned
    preamble_len = 10 + len(header_bytes)
    pad = (64 - (preamble_len % 64)) % 64
    padded_header = header_bytes[:-1] + (b" " * pad) + b"\n"
    return b"\x93NUMPY\x01\x00" + struct.pack("<H", len(padded_header)) + padded_header + payload


def _encode_u_strings(values: list[str], width: int) -> bytes:
    buf = bytearray()
    for val in values:
        encoded = val.encode("utf-32-le")
        target_len = width * 4
        if len(encoded) > target_len:
            encoded = encoded[:target_len]
        buf.extend(encoded.ljust(target_len, b"\x00"))
    return bytes(buf)


def create_synthetic_vision_assets(assets_dir: Path) -> Path:
    """Populate minimal valid vision/metadata assets under `assets_dir` for eager-load verification."""
    index_dir = assets_dir / "index"
    image_dir = assets_dir / "resource" / "base" / "image"
    index_dir.mkdir(parents=True, exist_ok=True)
    image_dir.mkdir(parents=True, exist_ok=True)

    npz_path = index_dir / "avatar_descriptors_v2.npz"
    svd_dim = 4
    arrays: dict[str, bytes] = {
        "format_version.npy": _encode_npy("<i2", (1,), struct.pack("<h", 2)),
        "char_y24.npy": _encode_npy("|u1", (1, 576), bytes(576)),
        "char_c8.npy": _encode_npy("|i1", (1, 128), bytes(128)),
        "svd_basis.npy": _encode_npy("<f4", (704, svd_dim), bytes(704 * svd_dim * 4)),
        "ar_svd_basis.npy": _encode_npy("<f4", (704, svd_dim), bytes(704 * svd_dim * 4)),
        "char_proj.npy": _encode_npy("|i1", (1, svd_dim), bytes(svd_dim)),
        "char_proj_scale.npy": _encode_npy("<f4", (1,), struct.pack("<f", 1.0)),
        "ar_y24.npy": _encode_npy("|u1", (1, 576), bytes(576)),
        "ar_c8.npy": _encode_npy("|i1", (1, 128), bytes(128)),
        "ar_proj.npy": _encode_npy("|i1", (1, svd_dim), bytes(svd_dim)),
        "ar_proj_scale.npy": _encode_npy("<f4", (1,), struct.pack("<f", 1.0)),
        "char_name_vocab.npy": _encode_npy("<U8", (1,), _encode_u_strings(["Kyouma"], 8)),
        "char_name_idx.npy": _encode_npy("<u2", (1,), struct.pack("<H", 0)),
        "char_ids.npy": _encode_npy("<i2", (1,), struct.pack("<h", 1001)),
        "char_elem_vocab.npy": _encode_npy("<U8", (1,), _encode_u_strings(["fire"], 8)),
        "char_elem_idx.npy": _encode_npy("|u1", (1,), bytes([0])),
        "char_skin_vocab.npy": _encode_npy("<U8", (1,), _encode_u_strings(["default"], 8)),
        "char_skin_idx.npy": _encode_npy("|u1", (1,), bytes([0])),
        "char_is_lowstar.npy": _encode_npy("|b1", (1,), bytes([0])),
        "char_templates.npy": _encode_npy("<U16", (1,), _encode_u_strings(["char/kyouma.png"], 16)),
        "char_group_ids.npy": _encode_npy("<i2", (1,), struct.pack("<h", 0)),
        "char_family_ids.npy": _encode_npy("<i2", (1,), struct.pack("<h", 0)),
        "char_identity_ids.npy": _encode_npy("<i2", (1,), struct.pack("<h", 0)),
        "group_member_offsets.npy": _encode_npy("<i4", (2,), struct.pack("<ii", 0, 1)),
        "group_member_indices.npy": _encode_npy("<i4", (1,), struct.pack("<i", 0)),
        "group_keys.npy": _encode_npy("<U8", (1,), _encode_u_strings(["grp0"], 8)),
        "family_keys.npy": _encode_npy("<U8", (1,), _encode_u_strings(["fam0"], 8)),
        "bank_group_ids.npy": _encode_npy("<i4", (0,), b""),
        "bank_yx.npy": _encode_npy("|u1", (0, 1, 2), b""),
        "bank_n_pts.npy": _encode_npy("<i4", (0,), b""),
        "bank_member_offsets.npy": _encode_npy("<i4", (1,), struct.pack("<i", 0)),
        "bank_member_char_idx.npy": _encode_npy("<i4", (0,), b""),
        "bank_member_protos.npy": _encode_npy("|i1", (0, 1, 2), b""),
        "colorcheck_char_idx.npy": _encode_npy("<i4", (0,), b""),
        "colorcheck_mask_bits.npy": _encode_npy("|u1", (0, 32), b""),
        "colorcheck_ref_energy.npy": _encode_npy("<f4", (0,), b""),
        "ar_keys.npy": _encode_npy("<U16", (1,), _encode_u_strings(["ar_alpha"], 16)),
        "ar_templates.npy": _encode_npy("<U16", (1,), _encode_u_strings(["ar/ar_alpha.png"], 16)),
    }
    with zipfile.ZipFile(npz_path, "w", compression=zipfile.ZIP_STORED) as zf:
        for name, data in arrays.items():
            zf.writestr(name, data)

    (index_dir / "characters.json").write_text(
        json.dumps(
            {
                "Kyouma": {
                    "1001": {
                        "path": "char/kyouma.png",
                        "element": "fire",
                        "weapon": "slash",
                        "rarity": 5,
                    }
                }
            },
            indent=2,
        ),
        encoding="utf-8",
    )
    (index_dir / "characters_lowstar.json").write_text("{}", encoding="utf-8")
    (index_dir / "ar.json").write_text(
        json.dumps(
            {
                "ar_alpha": {
                    "path": "ar/ar_alpha.png",
                    "effects": ["coin_bonus"],
                }
            },
            indent=2,
        ),
        encoding="utf-8",
    )
    (index_dir / "ui.json").write_text("{}", encoding="utf-8")
    return assets_dir


def has_staged_vision_assets(assets_dir: Path) -> bool:
    """Return True if `assets_dir` has required native vision/metadata asset paths."""
    index_dir = assets_dir / "index"
    has_avatar = (index_dir / "avatar_descriptors_v2.npz").is_file()
    has_meta = any((index_dir / name).is_file() for name in ("characters.json", "ar.json", "ui.json"))
    has_images = (assets_dir / "resource" / "base" / "image").is_dir() or (assets_dir / "resource" / "image").is_dir()
    return has_avatar and has_meta and has_images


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


def _is_adb_path_entry(entry: str) -> bool:
    normalized = _normalize_path_entry(entry)
    if not normalized or _is_protected_system_dir(normalized):
        return False
    if "platform-tools" in normalized or "adb.exe" in normalized:
        return True

    try:
        candidate_dir = Path(entry.strip().strip('"'))
        if candidate_dir.is_dir():
            for bin_name in _ADB_BIN_NAMES:
                if (candidate_dir / bin_name).is_file():
                    return True
    except OSError:
        pass

    return False


def strip_adb_env(
    base_env: Mapping[str, str] | None = None,
    pathsep: str | None = None,
) -> dict[str, str]:
    """Return a child process environment with Android SDK / ADB env vars and PATH entries stripped.

    Preserves Windows system directories (such as System32) required for native DLL loading.
    """
    source = os.environ if base_env is None else base_env
    env: dict[str, str] = {}

    for key, value in source.items():
        if key.upper() in _ADB_ENV_VARS:
            continue
        if key.upper() == "PATH":
            effective_sep = pathsep
            if effective_sep is None:
                if ";" in value and (":\\" in value or ":/" in value):
                    effective_sep = ";"
                else:
                    effective_sep = os.pathsep
            entries = [part for part in value.split(effective_sep) if part.strip()]
            kept = [part for part in entries if not _is_adb_path_entry(part)]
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


class _ProcessMemoryCounters(ctypes.Structure):
    _fields_ = [
        ("cb", ctypes.c_ulong),
        ("PageFaultCount", ctypes.c_ulong),
        ("PeakWorkingSetSize", ctypes.c_size_t),
        ("WorkingSetSize", ctypes.c_size_t),
        ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
        ("QuotaPagedPoolUsage", ctypes.c_size_t),
        ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
        ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
        ("PagefileUsage", ctypes.c_size_t),
        ("PeakPagefileUsage", ctypes.c_size_t),
    ]


def _get_windows_peak_rss_bytes(process_handle: int) -> int | None:
    if sys.platform != "win32":
        return None
    try:
        from ctypes import wintypes

        counters = _ProcessMemoryCounters()
        counters.cb = ctypes.sizeof(counters)
        try:
            func = ctypes.WinDLL("psapi", use_last_error=True).GetProcessMemoryInfo
        except OSError:
            func = ctypes.WinDLL("kernel32", use_last_error=True).K32GetProcessMemoryInfo
        func.argtypes = [wintypes.HANDLE, ctypes.POINTER(_ProcessMemoryCounters), wintypes.DWORD]
        func.restype = wintypes.BOOL
        ok = func(wintypes.HANDLE(process_handle), ctypes.byref(counters), counters.cb)
        if not ok:
            return None
        return int(counters.PeakWorkingSetSize)
    except Exception:
        return None


def _parse_proc_status_rss_bytes(status_text: str) -> int | None:
    vm_hwm_kb: int | None = None
    vm_rss_kb: int | None = None
    for line in status_text.splitlines():
        if line.startswith("VmHWM:"):
            parts = line.split()
            if len(parts) >= 2 and parts[1].isdigit():
                vm_hwm_kb = int(parts[1])
        elif line.startswith("VmRSS:"):
            parts = line.split()
            if len(parts) >= 2 and parts[1].isdigit():
                vm_rss_kb = int(parts[1])
    chosen_kb = vm_hwm_kb if vm_hwm_kb is not None else vm_rss_kb
    return chosen_kb * 1024 if chosen_kb is not None else None


def _read_linux_proc_peak_rss_bytes(pid: int) -> int | None:
    status_path = Path(f"/proc/{pid}/status")
    try:
        return _parse_proc_status_rss_bytes(status_path.read_text(encoding="utf-8", errors="replace"))
    except OSError:
        return None


def _run_command_with_rss(
    args: list[str],
    env: dict[str, str] | None = None,
    timeout: float = 15.0,
) -> tuple[int, str, str, int | None]:
    if sys.platform == "win32":
        with tempfile.TemporaryFile() as stdout_file, tempfile.TemporaryFile() as stderr_file:
            with subprocess.Popen(
                args,
                stdout=stdout_file,
                stderr=stderr_file,
                env=env,
            ) as proc:
                try:
                    proc.wait(timeout=timeout)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    try:
                        proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        pass
                    raise
                peak_rss_bytes = _get_windows_peak_rss_bytes(int(proc._handle))
                returncode = proc.returncode
            stdout_file.seek(0)
            stderr_file.seek(0)
            stdout = stdout_file.read().decode("utf-8", errors="replace")
            stderr = stderr_file.read().decode("utf-8", errors="replace")
            return returncode, stdout, stderr, peak_rss_bytes

    # POSIX / Linux fallback: drain pipes with selectors, sample /proc/<pid>/status,
    # and reap with os.wait4 for accurate kernel-reported peak RSS (ru_maxrss).
    proc = subprocess.Popen(
        args,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        env=env,
    )
    stdout_chunks: list[bytes] = []
    stderr_chunks: list[bytes] = []
    proc_rss_bytes = _read_linux_proc_peak_rss_bytes(proc.pid)
    deadline = time.monotonic() + timeout
    sel = selectors.DefaultSelector()
    try:
        assert proc.stdout is not None and proc.stderr is not None
        sel.register(proc.stdout, selectors.EVENT_READ, data="stdout")
        sel.register(proc.stderr, selectors.EVENT_READ, data="stderr")
        while sel.get_map():
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                proc.kill()
                try:
                    os.wait4(proc.pid, 0)
                except ChildProcessError:
                    pass
                raise subprocess.TimeoutExpired(args, timeout)
            events = sel.select(timeout=min(remaining, 0.05))
            sampled = _read_linux_proc_peak_rss_bytes(proc.pid)
            if sampled is not None:
                proc_rss_bytes = max(proc_rss_bytes or 0, sampled)
            for key, _ in events:
                stream = key.fileobj
                chunk = os.read(stream.fileno(), 65536)
                if not chunk:
                    sel.unregister(stream)
                    continue
                if key.data == "stdout":
                    stdout_chunks.append(chunk)
                else:
                    stderr_chunks.append(chunk)
    finally:
        sel.close()
        if proc.stdout is not None:
            proc.stdout.close()
        if proc.stderr is not None:
            proc.stderr.close()

    wait4_rss_bytes: int | None = None
    try:
        _, status, rusage = os.wait4(proc.pid, 0)
        proc.returncode = os.waitstatus_to_exitcode(status)
        if rusage.ru_maxrss > 0:
            wait4_rss_bytes = int(rusage.ru_maxrss) if sys.platform == "darwin" else int(rusage.ru_maxrss) * 1024
    except ChildProcessError:
        proc.wait(timeout=1)

    rss_candidates = [v for v in (proc_rss_bytes, wait4_rss_bytes) if v is not None and v > 0]
    peak_rss_bytes = max(rss_candidates) if rss_candidates else None
    stdout_text = b"".join(stdout_chunks).decode("utf-8", errors="replace")
    stderr_text = b"".join(stderr_chunks).decode("utf-8", errors="replace")
    return proc.returncode, stdout_text, stderr_text, peak_rss_bytes


def measure_command_with_rss(
    args: list[str],
    runs: int = 3,
    env: dict[str, str] | None = None,
) -> tuple[float, float, float | None, str]:
    samples: list[float] = []
    rss_bytes_samples: list[int] = []
    last_stdout = ""
    for _ in range(max(1, runs)):
        start = time.perf_counter()
        returncode, stdout, stderr, peak_rss_bytes = _run_command_with_rss(args, env=env, timeout=15.0)
        elapsed_ms = (time.perf_counter() - start) * 1000.0
        if returncode != 0:
            raise RuntimeError(
                f"Command failed (exit={returncode}): {args}\nstderr={stderr}\nstdout={stdout}"
            )
        samples.append(elapsed_ms)
        if peak_rss_bytes is not None:
            rss_bytes_samples.append(peak_rss_bytes)
        last_stdout = stdout
    peak_rss_mb = round(max(rss_bytes_samples) / (1024 * 1024), 3) if rss_bytes_samples else None
    return round(samples[0], 2), round(statistics.median(samples), 2), peak_rss_mb, last_stdout


def measure_command_ms(
    args: list[str],
    runs: int = 3,
    env: dict[str, str] | None = None,
) -> tuple[float, float, str]:
    first_ms, median_ms, _, last_stdout = measure_command_with_rss(args, runs=runs, env=env)
    return first_ms, median_ms, last_stdout


def validate_maa_doctor_checks(
    doc_report: dict,
    *,
    strict_native_assets: bool = False,
    require_maa_runtime: bool = False,
    require_eager_load_detail: bool = False,
    require_tiny_ocr: bool = False,
) -> dict[str, str]:
    """Validate `haa doctor --backend maa` checks array.

    Requires `maa.runtime`, `maa.adb`, `maa.devices`, `native_agent.handlers`, and
    `native_agent.tiny_ocr` to be present, and requires zero checks to have status `error`.
    By default accepts `ok` or `warn` on `native_agent.handlers` and `ok`, `warn`, or `info`
    on `native_agent.tiny_ocr`; when `strict_native_assets=True`, requires
    `native_agent.handlers` to report `ok`. When `require_maa_runtime=True`, requires
    `maa.runtime` to report `ok`. When `require_eager_load_detail=True`, requires
    `native_agent.handlers` detail to contain `eager_load=true`. When `require_tiny_ocr=True`,
    requires `tiny_ocr=loaded` in `native_agent.handlers` detail and `native_agent.tiny_ocr`
    to report `ok` without fallback.
    """
    checks = doc_report.get("checks")
    if not isinstance(checks, list):
        raise RuntimeError(
            f"haa doctor --backend maa output missing 'checks' array: {doc_report}"
        )

    status_by_id: dict[str, str] = {}
    detail_by_id: dict[str, str] = {}
    error_checks: list[str] = []
    for chk in checks:
        if not isinstance(chk, dict):
            continue
        cid = str(chk.get("id", "")).strip()
        status = str(chk.get("status", "")).strip().lower()
        detail = str(chk.get("detail", "") or "")
        if cid:
            status_by_id[cid] = status
            detail_by_id[cid] = detail
        if status == "error":
            error_checks.append(cid or "<unnamed>")

    if error_checks:
        raise RuntimeError(
            f"haa doctor --backend maa reported check(s) with status 'error': {sorted(error_checks)}"
        )

    missing = [cid for cid in REQUIRED_MAA_DOCTOR_CHECKS if cid not in status_by_id]
    if missing:
        raise RuntimeError(
            f"haa doctor --backend maa missing required diagnostic check(s): {missing} "
            f"(present={sorted(status_by_id.keys())})"
        )

    native_status = status_by_id["native_agent.handlers"]
    if strict_native_assets:
        if native_status != "ok":
            raise RuntimeError(
                f"haa doctor --backend maa strict mode expected 'native_agent.handlers' status 'ok', "
                f"got {native_status!r}"
            )
    elif native_status not in {"ok", "warn"}:
        raise RuntimeError(
            f"haa doctor --backend maa expected 'native_agent.handlers' status in {{'ok', 'warn'}}, "
            f"got {native_status!r}"
        )

    native_detail = detail_by_id.get("native_agent.handlers", "")
    if require_eager_load_detail:
        if "eager_load=true" not in native_detail:
            raise RuntimeError(
                "haa doctor eager-load pass expected 'native_agent.handlers' detail to contain "
                f"'eager_load=true', got {native_detail!r}"
            )

    tiny_ocr_status = status_by_id["native_agent.tiny_ocr"]
    tiny_ocr_detail = detail_by_id.get("native_agent.tiny_ocr", "")
    if require_tiny_ocr:
        if "tiny_ocr=loaded" not in native_detail or "tiny_ocr=fallback" in native_detail:
            raise RuntimeError(
                "haa doctor --require-tiny-ocr expected 'native_agent.handlers' detail to contain "
                f"'tiny_ocr=loaded' (not fallback), got {native_detail!r}"
            )
        if tiny_ocr_status != "ok":
            raise RuntimeError(
                "haa doctor --require-tiny-ocr expected 'native_agent.tiny_ocr' status 'ok', "
                f"got {tiny_ocr_status!r}"
            )
        if "tiny_ocr=fallback" in tiny_ocr_detail:
            raise RuntimeError(
                "haa doctor --require-tiny-ocr rejected 'native_agent.tiny_ocr' fallback detail: "
                f"{tiny_ocr_detail!r}"
            )
    elif tiny_ocr_status not in {"ok", "warn", "info"}:
        raise RuntimeError(
            "haa doctor --backend maa expected 'native_agent.tiny_ocr' status in "
            f"{{'ok', 'warn', 'info'}}, got {tiny_ocr_status!r}"
        )

    if require_maa_runtime:
        runtime_status = status_by_id["maa.runtime"]
        if runtime_status != "ok":
            raise RuntimeError(
                f"haa doctor --backend maa strict mode expected 'maa.runtime' status 'ok', "
                f"got {runtime_status!r}"
            )

    return {cid: status_by_id[cid] for cid in REQUIRED_MAA_DOCTOR_CHECKS}


def find_forbidden_bloat_artifacts(names: Iterable[str]) -> list[str]:
    """Return sorted list of entries matching forbidden Python/OpenBLAS artifact patterns."""
    offending: set[str] = set()
    for raw in names:
        normalized = str(raw).replace("\\", "/")
        basename = Path(normalized).name.lower()
        if not basename:
            continue
        if any(fnmatch.fnmatch(basename, pat) for pat in FORBIDDEN_BLOAT_PATTERNS):
            offending.add(normalized)
    return sorted(offending)


def verify_aot_release(
    haa_exe: Path,
    max_size_mb: float = DEFAULT_MAX_SIZE_MB,
    max_cold_start_ms: float = DEFAULT_MAX_COLD_START_MS,
    max_rss_mb: float = DEFAULT_MAX_RSS_MB,
    zip_path: Path | None = None,
    sha256sums_path: Path | None = None,
    assets_dir: Path | None = None,
    skip_mcp: bool = False,
    zero_python: bool = True,
    strict_native_assets: bool = False,
    require_maa_runtime: bool = False,
    require_tiny_ocr: bool = False,
    required_zip_entries: Iterable[str] | None = None,
) -> dict:
    haa_exe = haa_exe.resolve()
    if not haa_exe.is_file():
        raise FileNotFoundError(f"NativeAOT binary not found: {haa_exe}")

    if require_tiny_ocr and not zero_python:
        raise RuntimeError(
            "--require-tiny-ocr requires zero-Python eager-load doctor verification "
            "(cannot be combined with --no-zero-python)."
        )

    # 1. Verify true NativeAOT PE or ELF single-file (no managed companion files)
    binary_format = detect_binary_format(haa_exe)
    check_no_managed_companions(haa_exe)

    # 2. Enforce binary size gate when enabled (max_size_mb > 0)
    size_bytes = haa_exe.stat().st_size
    size_mb = round(size_bytes / (1024 * 1024), 3)
    if max_size_mb is not None and max_size_mb > 0:
        max_bytes = int(max_size_mb * 1024 * 1024)
        if size_bytes > max_bytes:
            raise RuntimeError(
                f"NativeAOT binary size {size_mb:.3f} MB ({size_bytes} bytes) exceeds limit {max_size_mb:.2f} MB ({max_bytes} bytes)."
            )

    # 2b. Publish output directory bloat check (zero Python / OpenBLAS artifacts)
    publish_rel_files = sorted(
        str(p.relative_to(haa_exe.parent)).replace("\\", "/")
        for p in haa_exe.parent.rglob("*")
        if p.is_file()
    )
    publish_bloat = find_forbidden_bloat_artifacts(publish_rel_files)
    if publish_bloat:
        raise RuntimeError(
            f"Publish output directory contains forbidden Python/OpenBLAS artifact(s): {publish_bloat}"
        )

    child_env = strip_adb_env(build_python_free_env()) if zero_python else None
    agent_mode = "disabled" if zero_python else None
    doctor_backend = "maa" if zero_python else "dry-run"

    # 3. Cold-start latency and peak RSS checks (`--help`, `version`, `doctor --standalone [--backend maa --agent-mode disabled]`)
    help_first_ms, help_median_ms, help_rss_mb, help_out = measure_command_with_rss(
        [str(haa_exe), "--help"],
        runs=3,
        env=child_env,
    )
    if "haa - HAA-engine CLI" not in help_out:
        raise RuntimeError(f"Unexpected --help output: {help_out!r}")

    ver_first_ms, ver_median_ms, ver_rss_mb, ver_out = measure_command_with_rss(
        [str(haa_exe), "version"],
        runs=3,
        env=child_env,
    )
    if not ver_out.strip().startswith("haa-engine"):
        raise RuntimeError(f"Unexpected version output: {ver_out!r}")

    maa_backend_verified = False
    maa_doctor_checks: dict[str, str] = {}
    eager_load_verified = False
    eager_doctor_checks: dict[str, str] = {}
    eager_doc_first_ms: float | None = None
    eager_doc_rss_mb: float | None = None

    with tempfile.TemporaryDirectory(prefix="haa_aot_doctor_") as tmp:
        tmp_path = Path(tmp)
        using_caller_assets = assets_dir is not None and (assets_dir / "interface.json").is_file()
        syn_assets = (
            assets_dir
            if using_caller_assets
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
        if zero_python:
            doctor_args.extend(["--backend", "maa"])
        if agent_mode is not None:
            doctor_args.extend(["--agent-mode", agent_mode])
        doc_first_ms, doc_median_ms, doc_rss_mb, doc_out = measure_command_with_rss(
            doctor_args,
            runs=3,
            env=child_env,
        )
        doc_report = json.loads(doc_out)
        if not doc_report.get("ok") or not doc_report.get("catalogLoaded"):
            raise RuntimeError(
                f"haa doctor failed on NativeAOT binary (cmd={doctor_args}): {doc_report}"
            )
        if zero_python:
            maa_doctor_checks = validate_maa_doctor_checks(
                doc_report,
                strict_native_assets=strict_native_assets,
                require_maa_runtime=require_maa_runtime,
            )
            maa_backend_verified = True

        # 3b. Eager-loaded asset RSS pass (`HAA_DOCTOR_EAGER_LOAD_ASSETS=1`)
        if using_caller_assets:
            eager_assets = syn_assets
            eager_strict = strict_native_assets or has_staged_vision_assets(eager_assets)
        else:
            eager_assets = create_synthetic_vision_assets(syn_assets)
            eager_strict = True

        eager_env = dict(child_env) if child_env is not None else dict(os.environ)
        eager_env[EAGER_LOAD_ASSETS_ENV_VAR] = "1"
        eager_doctor_args = [
            str(haa_exe),
            "doctor",
            "--root",
            str(tmp_path / "ws_eager"),
            "--assets",
            str(eager_assets),
            "--standalone",
        ]
        if zero_python:
            eager_doctor_args.extend(["--backend", "maa"])
        if agent_mode is not None:
            eager_doctor_args.extend(["--agent-mode", agent_mode])

        eager_doc_first_ms, _, eager_doc_rss_mb, eager_doc_out = measure_command_with_rss(
            eager_doctor_args,
            runs=1,
            env=eager_env,
        )
        eager_doc_report = json.loads(eager_doc_out)
        if not eager_doc_report.get("ok") or not eager_doc_report.get("catalogLoaded"):
            raise RuntimeError(
                f"Eager-loaded haa doctor failed on NativeAOT binary (cmd={eager_doctor_args}): {eager_doc_report}"
            )
        if zero_python:
            eager_doctor_checks = validate_maa_doctor_checks(
                eager_doc_report,
                strict_native_assets=eager_strict,
                require_maa_runtime=require_maa_runtime,
                require_eager_load_detail=True,
                require_tiny_ocr=require_tiny_ocr,
            )
            eager_load_verified = True

    if require_tiny_ocr and not eager_load_verified:
        raise RuntimeError(
            "--require-tiny-ocr requires verified eager-loaded TinyOCR doctor checks, "
            "but eager-load verification did not complete."
        )

    if help_median_ms > max_cold_start_ms:
        raise RuntimeError(
            f"Cold-start median latency for --help ({help_median_ms:.2f} ms) exceeds limit {max_cold_start_ms:.2f} ms."
        )
    if doc_median_ms > max_cold_start_ms:
        raise RuntimeError(
            f"Cold-start median latency for doctor ({doc_median_ms:.2f} ms) exceeds limit {max_cold_start_ms:.2f} ms."
        )

    if eager_doc_rss_mb is None:
        raise RuntimeError(
            "Failed to measure peak RSS (resident memory) for eager-loaded doctor pass."
        )
    rss_samples = [v for v in (help_rss_mb, ver_rss_mb, doc_rss_mb, eager_doc_rss_mb) if v is not None]
    peak_rss_mb = round(max(rss_samples), 3) if rss_samples else None
    if peak_rss_mb is None:
        raise RuntimeError(
            "Failed to measure peak RSS (resident memory) for NativeAOT commands."
        )
    if peak_rss_mb > max_rss_mb:
        raise RuntimeError(
            f"Peak resident memory ({peak_rss_mb:.3f} MiB) exceeds limit {max_rss_mb:.2f} MiB."
        )

    # 4. Optional zip & SHA256SUMS verification + zip bloat check + required bundle entries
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
            expected_bin_name = haa_exe.name.lower()
            if not any(Path(n).name.lower() == expected_bin_name for n in zip_entries):
                raise RuntimeError(f"Release zip missing {haa_exe.name}: {zip_entries}")
            zip_bloat = find_forbidden_bloat_artifacts(zip_entries)
            if zip_bloat:
                raise RuntimeError(
                    f"Release zip contains forbidden Python/OpenBLAS artifact(s): {zip_bloat}"
                )
            normalized_entries = {
                entry.replace("\\", "/").lstrip("./").lower()
                for entry in zip_entries
            }
            if require_tiny_ocr:
                has_haa32_multi = all(
                    req.lower() in normalized_entries
                    for req in REQUIRED_HAA32_MULTI_ZIP_ENTRIES
                )
                has_legacy_tiny = all(
                    req.lower() in normalized_entries
                    for req in REQUIRED_TINY_OCR_ZIP_ENTRIES
                )
                if not has_haa32_multi and not has_legacy_tiny:
                    has_partial_multi = any(
                        req.lower() in normalized_entries
                        for req in REQUIRED_HAA32_MULTI_ZIP_ENTRIES
                    )
                    has_partial_legacy = any(
                        req.lower() in normalized_entries
                        for req in REQUIRED_TINY_OCR_ZIP_ENTRIES
                    )
                    expected_set = (
                        REQUIRED_HAA32_MULTI_ZIP_ENTRIES
                        if has_partial_multi and not has_partial_legacy
                        else REQUIRED_TINY_OCR_ZIP_ENTRIES
                    )
                    missing_tiny = [
                        req for req in expected_set if req.lower() not in normalized_entries
                    ]
                    raise RuntimeError(
                        f"Release zip missing required TinyOCR bundle entry/entries: {missing_tiny}"
                    )

            effective_required_zip_entries = list(required_zip_entries or [])
            if effective_required_zip_entries:
                missing_bundle = [
                    req
                    for req in effective_required_zip_entries
                    if req.replace("\\", "/").lstrip("./").lower() not in normalized_entries
                ]
                if missing_bundle:
                    raise RuntimeError(
                        f"Release zip missing required bundle entry/entries: {missing_bundle}"
                    )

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
                    standalone_backend="maa" if zero_python else None,
                ),
                timeout=60,
            )
        )
        if mcp_summary.get("launchMode") != "native-bin":
            raise RuntimeError(f"Expected native-bin launch mode, got {mcp_summary}")

    zero_python_verified = bool(zero_python and maa_backend_verified)

    return {
        "ok": True,
        "binaryFormat": binary_format,
        "haaExePath": str(haa_exe),
        "haaExeBytes": size_bytes,
        "haaExeMb": size_mb,
        "maxSizeMb": max_size_mb,
        "meetsIdealUnder5Mb": size_mb < 5.0,
        "haaExeSha256": compute_sha256(haa_exe),
        "maxColdStartMs": max_cold_start_ms,
        "coldStartHelpFirstMs": help_first_ms,
        "coldStartHelpMedianMs": help_median_ms,
        "coldStartVersionFirstMs": ver_first_ms,
        "coldStartVersionMedianMs": ver_median_ms,
        "coldStartDoctorFirstMs": doc_first_ms,
        "coldStartDoctorMedianMs": doc_median_ms,
        "coldStartEagerDoctorMs": eager_doc_first_ms,
        "maxRssMb": max_rss_mb,
        "peakRssMb": peak_rss_mb,
        "rssHelpPeakMb": help_rss_mb,
        "rssVersionPeakMb": ver_rss_mb,
        "rssDoctorPeakMb": doc_rss_mb,
        "rssEagerDoctorPeakMb": eager_doc_rss_mb,
        "rssWithinBudget": peak_rss_mb <= max_rss_mb,
        "eagerLoadVerified": eager_load_verified,
        "eagerDoctorChecks": eager_doctor_checks,
        "tinyOcrRequired": require_tiny_ocr,
        "tinyOcrVerified": bool(require_tiny_ocr and eager_load_verified),
        "bloatCheckPassed": True,
        "forbiddenArtifactsFound": [],
        "publishDirFileCount": len(publish_rel_files),
        "doctorBackend": doctor_backend,
        "maaBackendVerified": maa_backend_verified,
        "maaDoctorChecks": maa_doctor_checks,
        "zeroPythonVerified": zero_python_verified,
        "zipVerified": bool(zip_path),
        "zipEntryCount": len(zip_entries),
        "sha256Verified": bool(sha256_verified),
        "sha256Digests": sha256_verified,
        "mcpSmokeOk": mcp_summary is not None,
        "mcpStandaloneMaaVerified": bool(mcp_summary.get("standaloneMaaChecksVerified")) if mcp_summary else False,
        "mcpToolCount": mcp_summary.get("toolCount") if mcp_summary else 0,
        "mcpNegotiatedProtocol": mcp_summary.get("negotiatedProtocol") if mcp_summary else None,
        "mcpSdkVersion": mcp_summary.get("mcpSdkVersion") if mcp_summary else None,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify NativeAOT single-file haa.exe release artifact.")
    parser.add_argument("--haa-exe", required=True, help="Path to published NativeAOT haa.exe")
    parser.add_argument(
        "--max-size-mb",
        type=float,
        default=None,
        help=f"Optional max size gate in MiB (default: HAA_MAX_AOT_SIZE_MB or {DEFAULT_MAX_SIZE_MB}; <= 0 disables hard limit)",
    )
    parser.add_argument(
        "--max-cold-start-ms",
        type=float,
        default=DEFAULT_MAX_COLD_START_MS,
        help=f"Max allowed median cold-start latency for --help and doctor in ms (default: {DEFAULT_MAX_COLD_START_MS})",
    )
    parser.add_argument(
        "--max-rss-mb",
        type=float,
        default=DEFAULT_MAX_RSS_MB,
        help=f"Max allowed peak resident memory (RSS / working set) in MiB (default: {DEFAULT_MAX_RSS_MB})",
    )
    parser.add_argument("--zip", dest="zip_path", default=None, help="Optional release zip to verify")
    parser.add_argument("--sha256sums", default=None, help="Optional SHA256SUMS.txt to verify")
    parser.add_argument("--assets", default=None, help="Optional HAA assets directory")
    parser.add_argument("--skip-mcp", action="store_true", help="Skip MCP E2E smoke test")
    parser.add_argument(
        "--no-zero-python",
        action="store_true",
        help="Disable zero-Python environment scrubbing and --backend maa --agent-mode disabled verification",
    )
    parser.add_argument(
        "--strict-native-assets",
        action="store_true",
        help="Require native_agent.handlers check to report status 'ok' (reject 'warn')",
    )
    parser.add_argument(
        "--require-maa-runtime",
        action="store_true",
        help="Require maa.runtime check to report status 'ok' (reject 'warn')",
    )
    parser.add_argument(
        "--require-tiny-ocr",
        action="store_true",
        help="Require all three TinyOCR sidecar entries in --zip and tiny_ocr=loaded during eager-load doctor pass",
    )
    parser.add_argument(
        "--require-zip-entry",
        action="append",
        default=[],
        help="Require relative path entry to exist inside --zip archive (repeatable)",
    )
    args = parser.parse_args(argv)

    effective_max_size_mb = (
        resolve_default_max_size_mb() if args.max_size_mb is None else args.max_size_mb
    )
    result = verify_aot_release(
        haa_exe=Path(args.haa_exe),
        max_size_mb=effective_max_size_mb,
        max_cold_start_ms=args.max_cold_start_ms,
        max_rss_mb=args.max_rss_mb,
        zip_path=Path(args.zip_path) if args.zip_path else None,
        sha256sums_path=Path(args.sha256sums) if args.sha256sums else None,
        assets_dir=Path(args.assets) if args.assets else None,
        skip_mcp=args.skip_mcp,
        zero_python=not args.no_zero_python,
        strict_native_assets=args.strict_native_assets,
        require_maa_runtime=args.require_maa_runtime,
        require_tiny_ocr=args.require_tiny_ocr,
        required_zip_entries=args.require_zip_entry or None,
    )
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
