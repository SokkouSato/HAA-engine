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


def _sample_maa_checks(
    *,
    native_status: str = "ok",
    maa_runtime_status: str = "warn",
    tiny_ocr_status: str = "warn",
    eager_load: bool = False,
) -> list[dict[str, str]]:
    detail = "mode=auto; modules=wave1,wave2,wave2b,wave3"
    if eager_load:
        detail += "; eager_load=true"
    return [
        {"id": "runtime.identity", "category": "runtime", "status": "ok", "message": "identity ok"},
        {"id": "maa.runtime", "category": "maa", "status": maa_runtime_status, "message": "MaaFramework.dll not found"},
        {"id": "maa.adb", "category": "adb", "status": "warn", "message": "ADB not found"},
        {"id": "maa.devices", "category": "device", "status": "info", "message": "No online devices"},
        {
            "id": "native_agent.handlers",
            "category": "native_agent",
            "status": native_status,
            "message": "Registered 17 native handler(s).",
            "detail": detail,
        },
        {
            "id": "native_agent.tiny_ocr",
            "category": "native_agent",
            "status": tiny_ocr_status,
            "message": "TinyOCR assets missing; falling back to pipeline OCR.",
            "detail": "tiny_ocr=fallback (missing: haa_ocr_tiny.dll); missing_files=haa_ocr_tiny.dll",
        },
    ]


def test_verify_aot_release_reports_zero_python_verified(monkeypatch: pytest.MonkeyPatch) -> None:
    recorded_runs: list[tuple[list[str], dict[str, str] | None]] = []
    recorded_mcp_calls: list[dict] = []

    def fake_run_with_rss(args, env=None, timeout=15.0):
        recorded_runs.append((list(args), env))
        if "--help" in args:
            stdout = "haa - HAA-engine CLI and stdio MCP server\n"
        elif "version" in args:
            stdout = "haa-engine 0.1.0\n"
        elif "doctor" in args:
            is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
            stdout = json.dumps(
                {
                    "ok": True,
                    "catalogLoaded": True,
                    "checks": _sample_maa_checks(eager_load=is_eager),
                }
            )
        else:
            raise AssertionError(f"Unexpected command: {args}")
        return 0, stdout, "", 12 * 1024 * 1024  # 12.0 MiB peak RSS

    async def fake_run_e2e(
        repo_root,
        dotnet_exe,
        assets_dir,
        haa_bin=None,
        agent_mode=None,
        child_env=None,
        standalone_backend=None,
    ):
        recorded_mcp_calls.append(
            {
                "haa_bin": haa_bin,
                "agent_mode": agent_mode,
                "child_env": child_env,
                "standalone_backend": standalone_backend,
            }
        )
        return {
            "launchMode": "native-bin",
            "standaloneBackend": standalone_backend or "dry-run",
            "standaloneMaaChecksVerified": standalone_backend == "maa",
            "toolCount": 12,
            "negotiatedProtocol": "2025-03-26",
            "mcpSdkVersion": "1.0.0",
        }

    monkeypatch.setenv("PYTHON", "/fake/python")
    monkeypatch.setenv("PYTHONHOME", "/fake/pyhome")
    monkeypatch.setenv("PYTHONPATH", "/fake/pypath")
    monkeypatch.setenv("ANDROID_HOME", r"C:\Android\android-sdk")
    monkeypatch.setenv("ANDROID_SDK_ROOT", r"C:\Android\android-sdk")
    monkeypatch.setenv("HAA_ADB_PATH", r"C:\Android\android-sdk\platform-tools\adb.exe")
    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_with_rss)
    monkeypatch.setattr(aot_gate.e2e_mcp_smoke, "run_e2e", fake_run_e2e)

    with tempfile.TemporaryDirectory(prefix="haa_aot_zero_py_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)

        result = aot_gate.verify_aot_release(exe, max_size_mb=8.0, skip_mcp=False)

    assert result["ok"] is True
    assert result["binaryFormat"] == "pe"
    assert result["zeroPythonVerified"] is True
    assert result["maaBackendVerified"] is True
    assert result["eagerLoadVerified"] is True
    assert result["doctorBackend"] == "maa"
    assert result["maaDoctorChecks"] == {
        "maa.runtime": "warn",
        "maa.adb": "warn",
        "maa.devices": "info",
        "native_agent.handlers": "ok",
        "native_agent.tiny_ocr": "warn",
    }
    assert result["eagerDoctorChecks"] == {
        "maa.runtime": "warn",
        "maa.adb": "warn",
        "maa.devices": "info",
        "native_agent.handlers": "ok",
        "native_agent.tiny_ocr": "warn",
    }
    assert result["maxColdStartMs"] == 1500.0
    assert result["maxRssMb"] == 46.0
    assert result["peakRssMb"] == 12.0
    assert result["rssEagerDoctorPeakMb"] == 12.0
    assert result["rssWithinBudget"] is True
    assert result["bloatCheckPassed"] is True
    assert result["mcpSmokeOk"] is True
    assert result["mcpStandaloneMaaVerified"] is True

    doctor_invocations = [(args, env) for args, env in recorded_runs if "doctor" in args]
    # 3 idle doctor runs + 1 eager-loaded doctor run
    assert len(doctor_invocations) == 4
    idle_doctor = [(args, env) for args, env in doctor_invocations if not (env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")]
    eager_doctor = [(args, env) for args, env in doctor_invocations if env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1"]
    assert len(idle_doctor) == 3
    assert len(eager_doctor) == 1
    for doc_args, doc_env in doctor_invocations:
        assert "--standalone" in doc_args
        assert "--backend" in doc_args
        assert doc_args[doc_args.index("--backend") + 1] == "maa"
        assert "--agent-mode" in doc_args
        assert doc_args[doc_args.index("--agent-mode") + 1] == "disabled"
        assert doc_env is not None
        assert "PYTHON" not in doc_env
        assert "PYTHONHOME" not in doc_env
        assert "PYTHONPATH" not in doc_env
        assert "ANDROID_HOME" not in doc_env
        assert "ANDROID_SDK_ROOT" not in doc_env
        assert "HAA_ADB_PATH" not in doc_env

    assert len(recorded_mcp_calls) == 1
    assert recorded_mcp_calls[0]["agent_mode"] == "disabled"
    assert recorded_mcp_calls[0]["standalone_backend"] == "maa"
    assert recorded_mcp_calls[0]["child_env"] is not None
    assert "PYTHONPATH" not in recorded_mcp_calls[0]["child_env"]
    assert "ANDROID_HOME" not in recorded_mcp_calls[0]["child_env"]
    assert "ANDROID_SDK_ROOT" not in recorded_mcp_calls[0]["child_env"]
    assert "HAA_ADB_PATH" not in recorded_mcp_calls[0]["child_env"]

    # Opting out of zero_python reports zeroPythonVerified=False and omits --backend maa / --agent-mode disabled
    recorded_runs.clear()
    with tempfile.TemporaryDirectory(prefix="haa_aot_py_optout_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)

        optout_result = aot_gate.verify_aot_release(exe, max_size_mb=8.0, skip_mcp=True, zero_python=False)

    assert optout_result["zeroPythonVerified"] is False
    assert optout_result["maaBackendVerified"] is False
    assert optout_result["eagerLoadVerified"] is False
    assert optout_result["doctorBackend"] == "dry-run"
    doctor_optout = [args for args, _ in recorded_runs if "doctor" in args]
    assert doctor_optout
    assert all("--backend" not in args for args in doctor_optout)
    assert all("--agent-mode" not in args for args in doctor_optout)


def test_validate_maa_doctor_checks_accepts_warn_and_rejects_missing_or_error() -> None:
    # Standalone deployment without optional asset pack may emit warn on native_agent.handlers
    warn_ok = aot_gate.validate_maa_doctor_checks({"checks": _sample_maa_checks(native_status="warn")})
    assert warn_ok["native_agent.handlers"] == "warn"

    # Missing maa.runtime must fail
    missing_runtime = [c for c in _sample_maa_checks() if c["id"] != "maa.runtime"]
    with pytest.raises(RuntimeError, match="missing required diagnostic check"):
        aot_gate.validate_maa_doctor_checks({"checks": missing_runtime})

    # Missing native_agent.handlers must fail
    missing_handlers = [c for c in _sample_maa_checks() if c["id"] != "native_agent.handlers"]
    with pytest.raises(RuntimeError, match="missing required diagnostic check"):
        aot_gate.validate_maa_doctor_checks({"checks": missing_handlers})

    # Missing native_agent.tiny_ocr must fail
    missing_tiny_ocr = [c for c in _sample_maa_checks() if c["id"] != "native_agent.tiny_ocr"]
    with pytest.raises(RuntimeError, match="missing required diagnostic check"):
        aot_gate.validate_maa_doctor_checks({"checks": missing_tiny_ocr})

    # Error on native_agent.handlers must fail
    with pytest.raises(RuntimeError, match="status 'error'"):
        aot_gate.validate_maa_doctor_checks({"checks": _sample_maa_checks(native_status="error")})

    # Error on maa.runtime must fail
    with pytest.raises(RuntimeError, match="status 'error'"):
        aot_gate.validate_maa_doctor_checks({"checks": _sample_maa_checks(maa_runtime_status="error")})

    # Missing checks array altogether must fail
    with pytest.raises(RuntimeError, match="missing 'checks' array"):
        aot_gate.validate_maa_doctor_checks({"ok": True, "catalogLoaded": True})


def test_verify_aot_release_fails_when_peak_rss_exceeds_limit(monkeypatch: pytest.MonkeyPatch) -> None:
    def fake_run_high_rss(args, env=None, timeout=15.0):
        if "--help" in args:
            stdout = "haa - HAA-engine CLI\n"
            rss_bytes = 20 * 1024 * 1024
        elif "version" in args:
            stdout = "haa-engine 0.1.0\n"
            rss_bytes = 20 * 1024 * 1024
        else:
            is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
            stdout = json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=is_eager)})
            rss_bytes = 50 * 1024 * 1024  # 50 MiB > 46 MiB default limit
        return 0, stdout, "", rss_bytes

    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_high_rss)

    with tempfile.TemporaryDirectory(prefix="haa_aot_rss_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)
        with pytest.raises(RuntimeError, match="Peak resident memory"):
            aot_gate.verify_aot_release(exe, skip_mcp=True)


def test_verify_aot_release_fails_closed_when_rss_measurement_returns_none(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def fake_run_no_rss(args, env=None, timeout=15.0):
        if "--help" in args:
            stdout = "haa - HAA-engine CLI\n"
        elif "version" in args:
            stdout = "haa-engine 0.1.0\n"
        else:
            is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
            stdout = json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=is_eager)})
        return 0, stdout, "", None

    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_no_rss)

    with tempfile.TemporaryDirectory(prefix="haa_aot_rss_none_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)
        with pytest.raises(RuntimeError, match="Failed to measure peak RSS"):
            aot_gate.verify_aot_release(exe, skip_mcp=True)


def test_verify_aot_release_fails_when_doctor_latency_exceeds_limit(monkeypatch: pytest.MonkeyPatch) -> None:
    def fake_measure(args, runs=3, env=None):
        if "--help" in args:
            return 120.0, 100.0, 10.0, "haa - HAA-engine CLI\n"
        if "version" in args:
            return 90.0, 80.0, 10.0, "haa-engine 0.1.0\n"
        is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
        return 1700.0, 1600.0, 15.0, json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=is_eager)})

    monkeypatch.setattr(aot_gate, "measure_command_with_rss", fake_measure)

    with tempfile.TemporaryDirectory(prefix="haa_aot_latency_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)
        with pytest.raises(RuntimeError, match="Cold-start median latency for doctor"):
            aot_gate.verify_aot_release(exe, skip_mcp=True)


def test_verify_aot_release_rejects_forbidden_bloat_in_publish_dir_and_zip(monkeypatch: pytest.MonkeyPatch) -> None:
    found = aot_gate.find_forbidden_bloat_artifacts(
        [
            "haa.exe",
            "README.md",
            "skills/haa-operator/SKILL.md",
            "python312.dll",
            "bin/Python.exe",
            "libs/libopenblas64_.dll",
            "ext/cv2.pyd",
            "__pycache__/mod.pyc",
        ]
    )
    assert found == [
        "__pycache__/mod.pyc",
        "bin/Python.exe",
        "ext/cv2.pyd",
        "libs/libopenblas64_.dll",
        "python312.dll",
    ]

    # Publish directory bloat must fail before invoking binary
    with tempfile.TemporaryDirectory(prefix="haa_aot_pub_bloat_") as tmp:
        tmp_path = Path(tmp)
        exe = tmp_path / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)
        (tmp_path / "python312.dll").write_bytes(b"MZ")
        with pytest.raises(RuntimeError, match="Publish output directory contains forbidden"):
            aot_gate.verify_aot_release(exe, skip_mcp=True)

    # Zip archive bloat must fail
    def fake_measure(args, runs=3, env=None):
        if "--help" in args:
            return 50.0, 40.0, 10.0, "haa - HAA-engine CLI\n"
        if "version" in args:
            return 40.0, 35.0, 10.0, "haa-engine 0.1.0\n"
        is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
        return 80.0, 75.0, 12.0, json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=is_eager)})

    monkeypatch.setattr(aot_gate, "measure_command_with_rss", fake_measure)

    with tempfile.TemporaryDirectory(prefix="haa_aot_zip_bloat_") as tmp:
        tmp_path = Path(tmp)
        exe = tmp_path / "haa.exe"
        exe.write_bytes(b"MZ" + b"\x00" * 1024)
        zpath = tmp_path / "release.zip"
        with zipfile.ZipFile(zpath, "w") as zf:
            zf.write(exe, arcname="haa.exe")
            zf.writestr("deps/libopenblas_64.dll", b"fake-blas")
        with pytest.raises(RuntimeError, match="Release zip contains forbidden"):
            aot_gate.verify_aot_release(exe, zip_path=zpath, skip_mcp=True)


def test_parse_proc_status_rss_and_real_subprocess_rss_measurement() -> None:
    sample_status = "Name:\thaa\nVmPeak:\t   65536 kB\nVmHWM:\t   18432 kB\nVmRSS:\t   12288 kB\n"
    assert aot_gate._parse_proc_status_rss_bytes(sample_status) == 18432 * 1024

    rss_only = "Name:\thaa\nVmRSS:\t   10240 kB\n"
    assert aot_gate._parse_proc_status_rss_bytes(rss_only) == 10240 * 1024

    rc, stdout, stderr, peak_rss_bytes = aot_gate._run_command_with_rss(
        [sys.executable, "-c", "print('haa-rss-ok')"]
    )
    assert rc == 0
    assert stdout.strip() == "haa-rss-ok"
    assert stderr == ""
    assert peak_rss_bytes is not None and peak_rss_bytes > 0


def test_strip_adb_env_strips_android_vars_and_platform_tools_preserving_system_dirs() -> None:
    base_env = {
        "Path": ";".join(
            [
                r"C:\Android\android-sdk\platform-tools",
                r"C:\Users\runneradmin\AppData\Local\Android\Sdk\platform-tools",
                r"D:\tools\adb.exe",
                r"C:\Program Files\dotnet",
                r"C:\Windows\System32",
                r"C:\Windows",
                r"C:\Windows\System32\Wbem",
            ]
        ),
        "ANDROID_HOME": r"C:\Android\android-sdk",
        "ANDROID_SDK_ROOT": r"C:\Android\android-sdk",
        "HAA_ADB_PATH": r"C:\Android\android-sdk\platform-tools\adb.exe",
        "SYSTEMROOT": r"C:\Windows",
        "DOTNET_ROOT": r"C:\Program Files\dotnet",
    }

    scrubbed = aot_gate.strip_adb_env(base_env, pathsep=";")

    assert "ANDROID_HOME" not in scrubbed
    assert "ANDROID_SDK_ROOT" not in scrubbed
    assert "HAA_ADB_PATH" not in scrubbed
    assert scrubbed["SYSTEMROOT"] == r"C:\Windows"
    assert scrubbed["DOTNET_ROOT"] == r"C:\Program Files\dotnet"

    entries = scrubbed["Path"].split(";")
    assert entries == [
        r"C:\Program Files\dotnet",
        r"C:\Windows\System32",
        r"C:\Windows",
        r"C:\Windows\System32\Wbem",
    ]


def test_strip_adb_env_strips_on_disk_adb_executable_dir() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_adb_dir_") as tmp:
        tmp_path = Path(tmp)
        adb_dir = tmp_path / "custom_adb"
        keep_dir = tmp_path / "native_tools"
        adb_dir.mkdir()
        keep_dir.mkdir()
        (adb_dir / "adb.exe").write_bytes(b"MZ")

        base_env = {
            "PATH": f"{adb_dir};{keep_dir};{r'C:\Windows\System32'}",
        }
        scrubbed = aot_gate.strip_adb_env(base_env, pathsep=";")
        entries = scrubbed["PATH"].split(";")
        assert str(adb_dir) not in entries
        assert str(keep_dir) in entries
        assert r"C:\Windows\System32" in entries


def test_run_command_with_rss_windows_uses_temp_files_and_bounded_timeout(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    events: list[str] = []

    class FakePopenOk:
        def __init__(self, args, stdout=None, stderr=None, env=None):
            assert stdout is not subprocess.PIPE
            assert stderr is not subprocess.PIPE
            self._stdout = stdout
            self._stderr = stderr
            self._handle = 12345
            self.returncode = 0

        def __enter__(self):
            return self

        def __exit__(self, exc_type, exc, tb):
            events.append("exit_popen")

        def wait(self, timeout=None):
            events.append(f"wait:{timeout}")
            self._stdout.write(b"ok-stdout\n")
            self._stderr.write(b"ok-stderr\n")
            return 0

        def communicate(self, *args, **kwargs):
            raise AssertionError("communicate() must not be called on Windows")

    monkeypatch.setattr(aot_gate.sys, "platform", "win32")
    monkeypatch.setattr(aot_gate.subprocess, "Popen", FakePopenOk)
    monkeypatch.setattr(
        aot_gate,
        "_get_windows_peak_rss_bytes",
        lambda handle: (events.append(f"rss:{handle}") or 16 * 1024 * 1024),
    )

    rc, stdout, stderr, peak_rss = aot_gate._run_command_with_rss(["haa.exe", "doctor"], timeout=15.0)
    assert rc == 0
    assert stdout == "ok-stdout\n"
    assert stderr == "ok-stderr\n"
    assert peak_rss == 16 * 1024 * 1024
    assert events == ["wait:15.0", "rss:12345", "exit_popen"]

    # Timeout path must kill() and wait(timeout=5), never calling communicate()
    timeout_events: list[str] = []

    class FakePopenTimeout:
        def __init__(self, args, stdout=None, stderr=None, env=None):
            self._args = args
            self._handle = 99999
            self.returncode = None
            self._killed = False

        def __enter__(self):
            return self

        def __exit__(self, exc_type, exc, tb):
            timeout_events.append("exit_popen")

        def wait(self, timeout=None):
            timeout_events.append(f"wait:{timeout}")
            if not self._killed:
                raise subprocess.TimeoutExpired(self._args, timeout)
            return -9

        def kill(self):
            timeout_events.append("kill")
            self._killed = True

        def communicate(self, *args, **kwargs):
            raise AssertionError("communicate() must not be called on Windows timeout")

    monkeypatch.setattr(aot_gate.subprocess, "Popen", FakePopenTimeout)
    with pytest.raises(subprocess.TimeoutExpired):
        aot_gate._run_command_with_rss(["haa.exe", "doctor"], timeout=15.0)
    assert timeout_events == ["wait:15.0", "kill", "wait:5", "exit_popen"]


def test_detect_binary_format_accepts_pe_and_elf_and_rejects_invalid() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_aot_hdr_") as tmp:
        tmp_path = Path(tmp)
        pe = tmp_path / "haa.exe"
        pe.write_bytes(b"MZ\x90\x00" + b"\x00" * 64)
        assert aot_gate.detect_binary_format(pe) == "pe"

        elf = tmp_path / "haa"
        elf.write_bytes(b"\x7fELF\x02\x01\x01\x00" + b"\x00" * 64)
        assert aot_gate.detect_binary_format(elf) == "elf"

        bad = tmp_path / "bad.bin"
        bad.write_bytes(b"#!/bin/sh\necho hi\n")
        with pytest.raises(ValueError, match=r"Expected Windows PE \(MZ\) or Linux ELF"):
            aot_gate.detect_binary_format(bad)


def test_verify_aot_release_accepts_linux_elf_and_rejects_managed_companions(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def fake_run_ok(args, env=None, timeout=15.0):
        if "--help" in args:
            return 0, "haa - HAA-engine CLI\n", "", 10 * 1024 * 1024
        if "version" in args:
            return 0, "haa-engine 0.1.0\n", "", 10 * 1024 * 1024
        is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
        return 0, json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=is_eager)}), "", 18 * 1024 * 1024

    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_ok)

    with tempfile.TemporaryDirectory(prefix="haa_aot_elf_") as tmp:
        tmp_path = Path(tmp)
        elf = tmp_path / "haa"
        elf.write_bytes(b"\x7fELF\x02\x01\x01\x00" + b"\x00" * 1024)

        # Managed companion runtimeconfig.json must be rejected on Linux
        rcfg = tmp_path / "haa.runtimeconfig.json"
        rcfg.write_text("{}", encoding="utf-8")
        with pytest.raises(RuntimeError, match="managed companion"):
            aot_gate.verify_aot_release(elf, skip_mcp=True)
        rcfg.unlink()

        # Managed companion deps.json must also be rejected
        deps = tmp_path / "haa.deps.json"
        deps.write_text("{}", encoding="utf-8")
        with pytest.raises(RuntimeError, match="managed companion"):
            aot_gate.verify_aot_release(elf, skip_mcp=True)
        deps.unlink()

        result = aot_gate.verify_aot_release(elf, skip_mcp=True)
        assert result["ok"] is True
        assert result["binaryFormat"] == "elf"
        assert result["eagerLoadVerified"] is True
        assert result["peakRssMb"] == 18.0


def test_validate_maa_doctor_checks_strict_mode_rejects_warn() -> None:
    # Strict native assets mode must reject warn on native_agent.handlers
    with pytest.raises(RuntimeError, match="strict mode expected 'native_agent.handlers' status 'ok'"):
        aot_gate.validate_maa_doctor_checks(
            {"checks": _sample_maa_checks(native_status="warn")},
            strict_native_assets=True,
        )

    ok_strict = aot_gate.validate_maa_doctor_checks(
        {"checks": _sample_maa_checks(native_status="ok")},
        strict_native_assets=True,
    )
    assert ok_strict["native_agent.handlers"] == "ok"

    # Strict maa.runtime requirement must reject warn on maa.runtime
    with pytest.raises(RuntimeError, match="strict mode expected 'maa.runtime' status 'ok'"):
        aot_gate.validate_maa_doctor_checks(
            {"checks": _sample_maa_checks(native_status="ok", maa_runtime_status="warn")},
            strict_native_assets=True,
            require_maa_runtime=True,
        )

    ok_runtime = aot_gate.validate_maa_doctor_checks(
        {"checks": _sample_maa_checks(native_status="ok", maa_runtime_status="ok")},
        strict_native_assets=True,
        require_maa_runtime=True,
    )
    assert ok_runtime["maa.runtime"] == "ok"


def test_verify_aot_release_fails_when_eager_load_rss_exceeds_limit(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def fake_run_eager_spike(args, env=None, timeout=15.0):
        if "--help" in args:
            return 0, "haa - HAA-engine CLI\n", "", 12 * 1024 * 1024
        if "version" in args:
            return 0, "haa-engine 0.1.0\n", "", 12 * 1024 * 1024
        is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
        rss_bytes = (49 if is_eager else 16) * 1024 * 1024  # eager spikes over 46 MiB
        return 0, json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=is_eager)}), "", rss_bytes

    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_eager_spike)

    with tempfile.TemporaryDirectory(prefix="haa_aot_eager_rss_") as tmp:
        elf = Path(tmp) / "haa"
        elf.write_bytes(b"\x7fELF\x02\x01\x01\x00" + b"\x00" * 1024)
        with pytest.raises(RuntimeError, match="Peak resident memory"):
            aot_gate.verify_aot_release(elf, skip_mcp=True)


def test_verify_aot_release_fails_when_eager_doctor_warns_under_strict_assets(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def fake_run_eager_warn(args, env=None, timeout=15.0):
        if "--help" in args:
            return 0, "haa - HAA-engine CLI\n", "", 10 * 1024 * 1024
        if "version" in args:
            return 0, "haa-engine 0.1.0\n", "", 10 * 1024 * 1024
        # Idle doctor warns (allowed); eager doctor ALSO warns (must fail strict check)
        return 0, json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(native_status="warn")}), "", 14 * 1024 * 1024

    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_eager_warn)

    with tempfile.TemporaryDirectory(prefix="haa_aot_eager_warn_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ\x90\x00" + b"\x00" * 1024)
        with pytest.raises(RuntimeError, match="strict mode expected 'native_agent.handlers' status 'ok'"):
            aot_gate.verify_aot_release(exe, skip_mcp=True)


def test_verify_aot_release_checks_required_zip_bundle_entries(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def fake_run_ok(args, env=None, timeout=15.0):
        if "--help" in args:
            return 0, "haa - HAA-engine CLI\n", "", 10 * 1024 * 1024
        if "version" in args:
            return 0, "haa-engine 0.1.0\n", "", 10 * 1024 * 1024
        is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
        return 0, json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=is_eager)}), "", 15 * 1024 * 1024

    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_ok)

    with tempfile.TemporaryDirectory(prefix="haa_aot_bundle_") as tmp:
        tmp_path = Path(tmp)
        exe = tmp_path / "haa.exe"
        exe.write_bytes(b"MZ\x90\x00" + b"\x00" * 1024)
        zpath = tmp_path / "HAA-engine-v0.1.0-win-x64.zip"
        with zipfile.ZipFile(zpath, "w") as zf:
            zf.write(exe, arcname="haa.exe")
            zf.writestr("README.md", b"# HAA-engine\n")
            zf.writestr("skills/haa-operator/SKILL.md", b"# Skill\n")

        ok = aot_gate.verify_aot_release(
            exe,
            zip_path=zpath,
            skip_mcp=True,
            required_zip_entries=["README.md", "skills/haa-operator/SKILL.md"],
        )
        assert ok["zipVerified"] is True
        assert ok["zipEntryCount"] == 3

        with pytest.raises(RuntimeError, match="missing required bundle entry"):
            aot_gate.verify_aot_release(
                exe,
                zip_path=zpath,
                skip_mcp=True,
                required_zip_entries=["README.md", "assets/index/avatar_descriptors_v2.npz"],
            )


def test_verify_aot_release_fails_closed_when_eager_rss_is_none(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def fake_run_eager_rss_none(args, env=None, timeout=15.0):
        if "--help" in args:
            return 0, "haa - HAA-engine CLI\n", "", 10 * 1024 * 1024
        if "version" in args:
            return 0, "haa-engine 0.1.0\n", "", 10 * 1024 * 1024
        is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
        rss_bytes = None if is_eager else 14 * 1024 * 1024
        return (
            0,
            json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=is_eager)}),
            "",
            rss_bytes,
        )

    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_eager_rss_none)

    with tempfile.TemporaryDirectory(prefix="haa_aot_eager_rss_none_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ\x90\x00" + b"\x00" * 1024)
        with pytest.raises(RuntimeError, match="Failed to measure peak RSS .* eager-loaded"):
            aot_gate.verify_aot_release(exe, skip_mcp=True)


def test_verify_aot_release_fails_when_eager_doctor_missing_eager_load_detail(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def fake_run_missing_detail(args, env=None, timeout=15.0):
        if "--help" in args:
            return 0, "haa - HAA-engine CLI\n", "", 10 * 1024 * 1024
        if "version" in args:
            return 0, "haa-engine 0.1.0\n", "", 10 * 1024 * 1024
        # Never includes eager_load=true even on eager pass
        return (
            0,
            json.dumps({"ok": True, "catalogLoaded": True, "checks": _sample_maa_checks(eager_load=False)}),
            "",
            14 * 1024 * 1024,
        )

    monkeypatch.setattr(aot_gate, "_run_command_with_rss", fake_run_missing_detail)

    with tempfile.TemporaryDirectory(prefix="haa_aot_eager_detail_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ\x90\x00" + b"\x00" * 1024)
        with pytest.raises(RuntimeError, match="eager_load=true"):
            aot_gate.verify_aot_release(exe, skip_mcp=True)


def _sample_maa_checks_with_tiny_ocr(
    *,
    native_status: str = "ok",
    tiny_ocr_status: str = "ok",
    tiny_ocr_loaded: bool = True,
    eager_load: bool = True,
) -> list[dict[str, str]]:
    checks = _sample_maa_checks(
        native_status=native_status,
        tiny_ocr_status=tiny_ocr_status,
        eager_load=eager_load,
    )
    tiny_detail_token = "tiny_ocr=loaded (Loaded haa_ocr_tiny.dll)" if tiny_ocr_loaded else "tiny_ocr=fallback (haa_ocr_tiny.dll not found)"
    for chk in checks:
        if chk["id"] == "native_agent.handlers":
            chk["detail"] = f"{chk['detail']}; {tiny_detail_token}"
        elif chk["id"] == "native_agent.tiny_ocr":
            chk["message"] = "TinyOCR diagnostic check."
            chk["detail"] = f"{tiny_detail_token}; missing_files={'none' if tiny_ocr_loaded else 'haa_ocr_tiny.dll'}"
    return checks


def test_validate_maa_doctor_checks_tiny_ocr_default_and_strict_modes() -> None:
    # Default non-strict CI mode accepts native_agent.tiny_ocr warn (Windows) and info (Linux)
    win_warn = aot_gate.validate_maa_doctor_checks(
        {
            "checks": _sample_maa_checks_with_tiny_ocr(
                tiny_ocr_status="warn",
                tiny_ocr_loaded=False,
                eager_load=True,
            )
        },
        strict_native_assets=True,
        require_eager_load_detail=True,
        require_tiny_ocr=False,
    )
    assert win_warn["native_agent.tiny_ocr"] == "warn"

    linux_info = aot_gate.validate_maa_doctor_checks(
        {
            "checks": _sample_maa_checks_with_tiny_ocr(
                tiny_ocr_status="info",
                tiny_ocr_loaded=False,
                eager_load=True,
            )
        },
        strict_native_assets=True,
        require_eager_load_detail=True,
        require_tiny_ocr=False,
    )
    assert linux_info["native_agent.tiny_ocr"] == "info"

    # --require-tiny-ocr passes when tiny_ocr=loaded and native_agent.tiny_ocr is ok
    strict_ok = aot_gate.validate_maa_doctor_checks(
        {
            "checks": _sample_maa_checks_with_tiny_ocr(
                tiny_ocr_status="ok",
                tiny_ocr_loaded=True,
                eager_load=True,
            )
        },
        strict_native_assets=True,
        require_eager_load_detail=True,
        require_tiny_ocr=True,
    )
    assert strict_ok["native_agent.tiny_ocr"] == "ok"

    # --require-tiny-ocr rejects tiny_ocr=fallback in native_agent.handlers detail
    with pytest.raises(RuntimeError, match="tiny_ocr=loaded"):
        aot_gate.validate_maa_doctor_checks(
            {
                "checks": _sample_maa_checks_with_tiny_ocr(
                    tiny_ocr_status="ok",
                    tiny_ocr_loaded=False,
                    eager_load=True,
                )
            },
            require_tiny_ocr=True,
        )

    # --require-tiny-ocr rejects warn/info on native_agent.tiny_ocr even if handlers detail claims loaded
    with pytest.raises(RuntimeError, match="expected 'native_agent.tiny_ocr' status 'ok'"):
        aot_gate.validate_maa_doctor_checks(
            {
                "checks": _sample_maa_checks_with_tiny_ocr(
                    tiny_ocr_status="warn",
                    tiny_ocr_loaded=True,
                    eager_load=True,
                )
            },
            require_tiny_ocr=True,
        )

    # --require-tiny-ocr rejects missing native_agent.tiny_ocr even if handlers detail claims loaded
    missing_tiny_strict = [
        c
        for c in _sample_maa_checks_with_tiny_ocr(
            tiny_ocr_status="ok",
            tiny_ocr_loaded=True,
            eager_load=True,
        )
        if c["id"] != "native_agent.tiny_ocr"
    ]
    with pytest.raises(RuntimeError, match="missing required diagnostic check"):
        aot_gate.validate_maa_doctor_checks(
            {"checks": missing_tiny_strict},
            require_tiny_ocr=True,
        )


def test_verify_aot_release_require_tiny_ocr_zip_and_doctor_gates(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    def make_fake_runner(*, tiny_ocr_loaded: bool, tiny_ocr_status: str):
        def fake_run(args, env=None, timeout=15.0):
            if "--help" in args:
                return 0, "haa - HAA-engine CLI\n", "", 10 * 1024 * 1024
            if "version" in args:
                return 0, "haa-engine 0.1.0\n", "", 10 * 1024 * 1024
            is_eager = bool(env and env.get("HAA_DOCTOR_EAGER_LOAD_ASSETS") == "1")
            checks = _sample_maa_checks_with_tiny_ocr(
                tiny_ocr_status=tiny_ocr_status,
                tiny_ocr_loaded=tiny_ocr_loaded if is_eager else False,
                eager_load=is_eager,
            )
            return 0, json.dumps({"ok": True, "catalogLoaded": True, "checks": checks}), "", 15 * 1024 * 1024

        return fake_run

    with tempfile.TemporaryDirectory(prefix="haa_aot_tiny_ocr_") as tmp:
        tmp_path = Path(tmp)
        exe = tmp_path / "haa.exe"
        exe.write_bytes(b"MZ\x90\x00" + b"\x00" * 1024)

        full_zip = tmp_path / "HAA-engine-v0.2.2-win-x64.zip"
        with zipfile.ZipFile(full_zip, "w") as zf:
            zf.write(exe, arcname="haa.exe")
            zf.writestr("README.md", b"# HAA-engine\n")
            zf.writestr("assets/model/ocr_tiny/haa_ocr_tiny.dll", b"MZ-stub")
            zf.writestr("assets/model/ocr_tiny/rec_v6_tiny.f16.bin", b"weights")
            zf.writestr("assets/model/ocr_tiny/keys_v6_tiny.txt", b"0\n1\n")

        incomplete_zip = tmp_path / "HAA-engine-v0.2.2-incomplete.zip"
        with zipfile.ZipFile(incomplete_zip, "w") as zf:
            zf.write(exe, arcname="haa.exe")
            zf.writestr("README.md", b"# HAA-engine\n")
            zf.writestr("assets/model/ocr_tiny/haa_ocr_tiny.dll", b"MZ-stub")
            zf.writestr("assets/model/ocr_tiny/rec_v6_tiny.f16.bin", b"weights")
            # Missing keys_v6_tiny.txt

        # Pass path: all 3 TinyOCR zip entries + tiny_ocr=loaded + native_agent.tiny_ocr=ok
        monkeypatch.setattr(
            aot_gate,
            "_run_command_with_rss",
            make_fake_runner(tiny_ocr_loaded=True, tiny_ocr_status="ok"),
        )
        ok = aot_gate.verify_aot_release(
            exe,
            zip_path=full_zip,
            skip_mcp=True,
            require_tiny_ocr=True,
            required_zip_entries=["README.md"],
        )
        assert ok["ok"] is True
        assert ok["tinyOcrRequired"] is True
        assert ok["tinyOcrVerified"] is True
        assert ok["eagerDoctorChecks"]["native_agent.tiny_ocr"] == "ok"

        # Fail path 1: missing TinyOCR zip entry rejected under --require-tiny-ocr
        with pytest.raises(RuntimeError, match="keys_v6_tiny.txt"):
            aot_gate.verify_aot_release(
                exe,
                zip_path=incomplete_zip,
                skip_mcp=True,
                require_tiny_ocr=True,
            )

        # Pass path 2: 2-file HAA32-multi bundle (haa_text.dll + multi.bin) accepted under --require-tiny-ocr
        multi_zip = tmp_path / "HAA-engine-v0.4.0-multi-win-x64.zip"
        with zipfile.ZipFile(multi_zip, "w") as zf:
            zf.write(exe, arcname="haa.exe")
            zf.writestr("README.md", b"# HAA-engine\n")
            zf.writestr("assets/model/ocr_tiny/haa_text.dll", b"MZ-stub")
            zf.writestr("assets/model/ocr_tiny/multi.bin", b"HAMT-v3")

        ok_multi = aot_gate.verify_aot_release(
            exe,
            zip_path=multi_zip,
            skip_mcp=True,
            require_tiny_ocr=True,
            required_zip_entries=["README.md"],
        )
        assert ok_multi["ok"] is True
        assert ok_multi["tinyOcrVerified"] is True

        # Fail path 1b: partial HAA32-multi zip missing multi.bin rejected under --require-tiny-ocr
        incomplete_multi_zip = tmp_path / "HAA-engine-v0.4.0-multi-incomplete.zip"
        with zipfile.ZipFile(incomplete_multi_zip, "w") as zf:
            zf.write(exe, arcname="haa.exe")
            zf.writestr("assets/model/ocr_tiny/haa_text.dll", b"MZ-stub")

        with pytest.raises(RuntimeError, match="multi.bin"):
            aot_gate.verify_aot_release(
                exe,
                zip_path=incomplete_multi_zip,
                skip_mcp=True,
                require_tiny_ocr=True,
            )

        # Fail path 2: tiny_ocr=fallback rejected under --require-tiny-ocr
        monkeypatch.setattr(
            aot_gate,
            "_run_command_with_rss",
            make_fake_runner(tiny_ocr_loaded=False, tiny_ocr_status="warn"),
        )
        with pytest.raises(RuntimeError, match="tiny_ocr=loaded"):
            aot_gate.verify_aot_release(
                exe,
                zip_path=full_zip,
                skip_mcp=True,
                require_tiny_ocr=True,
            )

        # Default non-strict CI mode allows warn/info and missing TinyOCR zip entries
        non_strict = aot_gate.verify_aot_release(
            exe,
            zip_path=incomplete_zip,
            skip_mcp=True,
            require_tiny_ocr=False,
        )
        assert non_strict["ok"] is True
        assert non_strict["tinyOcrRequired"] is False
        assert non_strict["tinyOcrVerified"] is False
        assert non_strict["eagerDoctorChecks"]["native_agent.tiny_ocr"] == "warn"


def test_verify_aot_release_require_tiny_ocr_with_no_zero_python_fails_closed() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_aot_tiny_no_zp_") as tmp:
        exe = Path(tmp) / "haa.exe"
        exe.write_bytes(b"MZ\x90\x00" + b"\x00" * 1024)

        with pytest.raises(RuntimeError, match="--require-tiny-ocr"):
            aot_gate.verify_aot_release(
                exe,
                skip_mcp=True,
                zero_python=False,
                require_tiny_ocr=True,
            )


def test_resolve_default_max_size_mb_and_opt_out(monkeypatch: pytest.MonkeyPatch) -> None:
    assert aot_gate.resolve_default_max_size_mb({}) == aot_gate.DEFAULT_MAX_SIZE_MB
    assert aot_gate.resolve_default_max_size_mb({"HAA_MAX_AOT_SIZE_MB": "20.5"}) == 20.5

    with tempfile.TemporaryDirectory(prefix="haa_aot_unbounded_") as tmp:
        tmp_path = Path(tmp)
        exe = tmp_path / "haa.exe"
        exe.write_bytes(b"MZ\x90\x00" + b"\x00" * 4096)

        # Fake doctor JSON output when invoked by verify_aot_release
        def fake_measure(cmd: list[str], runs: int = 3, env=None):
            if "--help" in cmd:
                return (10.0, 10.0, 12.0, "haa - HAA-engine CLI")
            if "version" in cmd:
                return (10.0, 10.0, 12.0, "haa-engine 0.1.0")
            return (
                15.0,
                15.0,
                14.0,
                json.dumps(
                    {
                        "ok": True,
                        "catalogLoaded": True,
                        "backend": "maa",
                        "checks": [
                            {"id": "maa.runtime", "status": "warn"},
                            {"id": "maa.adb", "status": "warn"},
                            {"id": "maa.devices", "status": "info"},
                            {"id": "native_agent.handlers", "status": "ok", "detail": "eager_load=true"},
                            {"id": "native_agent.tiny_ocr", "status": "warn"},
                        ],
                    }
                ),
            )

        monkeypatch.setattr(aot_gate, "measure_command_with_rss", fake_measure)
        res = aot_gate.verify_aot_release(exe, max_size_mb=0, skip_mcp=True)
        assert res["ok"] is True
        assert res["maxSizeMb"] == 0
        assert res["haaExeBytes"] > 4096



