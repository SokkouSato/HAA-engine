"""Pytest unit tests for tools/verify_aot_release.py helper gates."""

from __future__ import annotations

import hashlib
from pathlib import Path
import sys
import tempfile
import zipfile

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

import verify_aot_release as aot_gate  # noqa: E402


def test_verify_sha256sums_valid_and_mismatch() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_aot_sha_") as tmp:
        tmp_path = Path(tmp)
        exe = tmp_path / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)
        zpath = tmp_path / "HAA-engine-v0.1.0-win-x64.zip"
        with zipfile.ZipFile(zpath, "w") as zf:
            zf.write(exe, arcname="haa.exe")

        exe_hash = hashlib.sha256(exe.read_bytes()).hexdigest()
        zip_hash = hashlib.sha256(zpath.read_bytes()).hexdigest()
        sums = tmp_path / "SHA256SUMS.txt"
        sums.write_text(f"{exe_hash}  haa.exe\n{zip_hash}  {zpath.name}\n", encoding="ascii")

        verified = aot_gate.verify_sha256sums(sums, [exe, zpath])
        assert verified["haa.exe"] == exe_hash
        assert verified[zpath.name] == zip_hash

        # Corrupt digest must fail
        sums.write_text(f"{'0' * 64}  haa.exe\n{zip_hash}  {zpath.name}\n", encoding="ascii")
        with pytest.raises(ValueError, match="SHA-256 mismatch"):
            aot_gate.verify_sha256sums(sums, [exe, zpath])


def test_rejects_companion_dll_and_oversize_binary() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_aot_size_") as tmp:
        tmp_path = Path(tmp)
        exe = tmp_path / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 2048)

        # Companion managed haa.dll must be rejected (not single-file NativeAOT)
        dll = tmp_path / "haa.dll"
        dll.write_bytes(b"MZ")
        with pytest.raises(RuntimeError, match="managed companion"):
            aot_gate.verify_aot_release(exe, max_size_mb=8.0, skip_mcp=True)
        dll.unlink()

        # Oversize binary must be rejected by size gate
        with pytest.raises(RuntimeError, match="exceeds limit"):
            aot_gate.verify_aot_release(exe, max_size_mb=0.001, skip_mcp=True)
