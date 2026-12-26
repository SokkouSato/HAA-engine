"""Pytest unit tests for tools/verify_aot_release.py helper gates."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import subprocess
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


def test_build_python_free_env_strips_python_and_preserves_windows_system_dirs() -> None:
    base_env = {
        "Path": ";".join(
            [
                r"C:\hostedtoolcache\windows\Python\3.12.9\x64\Scripts",
                r"C:\hostedtoolcache\windows\Python\3.12.9\x64",
                r"C:\Python312",
                r"C:\Python312\Scripts",
                r"C:\Users\runneradmin\AppData\Local\Programs\Python\Python312",
                r"C:\Users\runneradmin\AppData\Local\Microsoft\WindowsApps",
                r"C:\Miniconda3\Scripts",
                r"D:\work\repo\.venv\Scripts",
                r"C:\Program Files\dotnet",
                r"C:\Windows\System32",
                r"C:\Windows",
                r"C:\Windows\System32\Wbem",
            ]
        ),
        "PYTHON": r"C:\Python312\python.exe",
        "PYTHONHOME": r"C:\Python312",
        "PythonPath": r"D:\custom\pylibs",
        "SYSTEMROOT": r"C:\Windows",
        "DOTNET_ROOT": r"C:\Program Files\dotnet",
    }

    scrubbed = aot_gate.build_python_free_env(base_env, pathsep=";")

    assert "PYTHON" not in scrubbed
    assert "PYTHONHOME" not in scrubbed
    assert "PythonPath" not in scrubbed
    assert scrubbed["SYSTEMROOT"] == r"C:\Windows"
    assert scrubbed["DOTNET_ROOT"] == r"C:\Program Files\dotnet"

    entries = scrubbed["Path"].split(";")
    assert entries == [
        r"C:\Program Files\dotnet",
        r"C:\Windows\System32",
        r"C:\Windows",
        r"C:\Windows\System32\Wbem",
    ]


def test_build_python_free_env_strips_on_disk_python_executable_dir() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_py_dir_") as tmp:
        tmp_path = Path(tmp)
        py_dir = tmp_path / "custom_runtime"
        keep_dir = tmp_path / "native_tools"
        py_dir.mkdir()
        keep_dir.mkdir()
        (py_dir / "python.exe").write_bytes(b"MZ")

        base_env = {
            "PATH": f"{py_dir}{';'}{keep_dir}{';'}{r'C:\Windows\System32'}",
        }
        scrubbed = aot_gate.build_python_free_env(base_env, pathsep=";")
        entries = scrubbed["PATH"].split(";")
        assert str(py_dir) not in entries
        assert str(keep_dir) in entries
        assert r"C:\Windows\System32" in entries


def test_verify_aot_release_reports_zero_python_verified(monkeypatch: pytest.MonkeyPatch) -> None:
    recorded_runs: list[tuple[list[str], dict[str, str] | None]] = []
    recorded_mcp_calls: list[dict] = []

    def fake_run(args, **kwargs):
        recorded_runs.append((list(args), kwargs.get("env")))
        if "--help" in args:
            stdout = "haa - HAA-engine CLI and stdio MCP server\n"
        elif "version" in args:
            stdout = "haa-engine 0.1.0\n"
        elif "doctor" in args:
            stdout = json.dumps({"ok": True, "catalogLoaded": True})
        else:
            raise AssertionError(f"Unexpected command: {args}")
        return subprocess.CompletedProcess(args=args, returncode=0, stdout=stdout, stderr="")

    async def fake_run_e2e(repo_root, dotnet_exe, assets_dir, haa_bin=None, agent_mode=None, child_env=None):
        recorded_mcp_calls.append(
            {
                "haa_bin": haa_bin,
                "agent_mode": agent_mode,
                "child_env": child_env,
            }
        )
        return {
            "launchMode": "native-bin",
            "toolCount": 12,
            "negotiatedProtocol": "2025-03-26",
            "mcpSdkVersion": "1.0.0",
        }

    monkeypatch.setenv("PYTHON", "/fake/python")
    monkeypatch.setenv("PYTHONHOME", "/fake/pyhome")
    monkeypatch.setenv("PYTHONPATH", "/fake/pypath")
    monkeypatch.setattr(aot_gate.subprocess, "run", fake_run)
    monkeypatch.setattr(aot_gate.e2e_mcp_smoke, "run_e2e", fake_run_e2e)

    with tempfile.TemporaryDirectory(prefix="haa_aot_zero_py_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)

        result = aot_gate.verify_aot_release(exe, max_size_mb=8.0, skip_mcp=False)

    assert result["ok"] is True
    assert result["zeroPythonVerified"] is True
    assert result["mcpSmokeOk"] is True

    doctor_invocations = [(args, env) for args, env in recorded_runs if "doctor" in args]
    assert len(doctor_invocations) == 3
    for doc_args, doc_env in doctor_invocations:
        assert "--standalone" in doc_args
        assert "--agent-mode" in doc_args
        assert doc_args[doc_args.index("--agent-mode") + 1] == "disabled"
        assert doc_env is not None
        assert "PYTHON" not in doc_env
        assert "PYTHONHOME" not in doc_env
        assert "PYTHONPATH" not in doc_env

    assert len(recorded_mcp_calls) == 1
    assert recorded_mcp_calls[0]["agent_mode"] == "disabled"
    assert recorded_mcp_calls[0]["child_env"] is not None
    assert "PYTHONPATH" not in recorded_mcp_calls[0]["child_env"]

    # Opting out of zero_python reports zeroPythonVerified=False and omits --agent-mode disabled
    recorded_runs.clear()
    with tempfile.TemporaryDirectory(prefix="haa_aot_py_optout_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)

        optout_result = aot_gate.verify_aot_release(exe, max_size_mb=8.0, skip_mcp=True, zero_python=False)

    assert optout_result["zeroPythonVerified"] is False
    doctor_optout = [args for args, _ in recorded_runs if "doctor" in args]
    assert doctor_optout
    assert all("--agent-mode" not in args for args in doctor_optout)
