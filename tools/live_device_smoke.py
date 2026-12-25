"""Strictly read-only live verification smoke script for MaaFramework + LDPlayer9/ADB.

SAFETY IRON RULE:
- Strictly READ-ONLY:
  1. `haa doctor --backend maa` (native MaaFramework.dll load + MaaVersion + ADB discovery)
  2. MCP `haa_diagnose_inspect`, `haa_device_discover`, negative `AuthKey` & `haa_run_submit`
     gates, and gated ADB `haa_device_capture_screen --allow-screen` (temp PNG verified & deleted)
  3. Real MaaFramework native pipeline probe (`haa maa-probe --probe-agent`):
     `MaaResourceCreate -> MaaResourcePostBundle -> MaaAdbControllerCreate -> PostConnection
     -> PostScreencap -> CachedImage -> MaaAgentClientCreateTcp -> clean Destroy`
- NEVER taps the screen, NEVER sends input events (inputsSent == 0), NEVER calls `haa_run_submit`,
  NEVER modifies game files/AuthKey/user state.json. Always uses a temp `--root` and cleans it up.
"""

from __future__ import annotations

import argparse
import asyncio
import base64
import json
import os
from pathlib import Path
import re
import site
import struct
import subprocess
import sys
import tempfile


def _bootstrap_sdk() -> None:
    extra = os.environ.get("MCP_SDK_PATH")
    if extra and Path(extra).is_dir():
        sys.path.insert(0, extra)
        site.addsitedir(extra)


_bootstrap_sdk()
from mcp import ClientSession, StdioServerParameters  # noqa: E402
from mcp.client.stdio import stdio_client  # noqa: E402

PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def _structured(res) -> dict:
    return res.structuredContent if hasattr(res, "structuredContent") else res.structured_content


def _is_error(res) -> bool:
    return bool(res.isError) if hasattr(res, "isError") else bool(getattr(res, "is_error", False))


def _protocol_version(init_res) -> str:
    return init_res.protocolVersion if hasattr(init_res, "protocolVersion") else init_res.protocol_version


def _parse_png_header(png_bytes: bytes) -> tuple[int, int]:
    if len(png_bytes) < 24:
        raise ValueError(f"PNG payload too short: {len(png_bytes)} bytes")
    if png_bytes[:8] != PNG_SIGNATURE:
        raise ValueError(f"Invalid PNG signature: {png_bytes[:8]!r}")
    if png_bytes[12:16] != b"IHDR":
        raise ValueError(f"Missing IHDR chunk: {png_bytes[12:16]!r}")
    width, height = struct.unpack(">II", png_bytes[16:24])
    if width == 0 or height == 0:
        raise ValueError(f"Invalid PNG dimensions: {width}x{height}")
    return width, height


def _extract_maa_version(checks: list[dict]) -> str | None:
    for chk in checks:
        if chk.get("id") == "maa.runtime":
            msg = chk.get("message", "")
            m = re.search(r"MaaVersion=([^)\s]+)", msg)
            if m:
                return m.group(1)
    return None


async def run_live_smoke(
    repo_root: Path,
    dotnet_exe: str,
    assets_dir: Path,
    maa_dir: Path,
    adb_path: str | None,
) -> dict:
    haa_dll = repo_root / "src" / "Haa.Cli" / "bin" / "Release" / "net10.0" / "haa.dll"
    if not haa_dll.is_file():
        raise FileNotFoundError(f"Built CLI not found: {haa_dll}")
    if not maa_dir.is_dir():
        raise FileNotFoundError(f"MaaFramework runtime directory not found: {maa_dir}")

    with tempfile.TemporaryDirectory(prefix="haa_live_ro_smoke_") as tmp:
        root_dir = Path(tmp)

        # 1. CLI `haa doctor --backend maa` (strictly read-only)
        doctor_cmd = [
            dotnet_exe,
            str(haa_dll),
            "doctor",
            "--root",
            str(root_dir),
            "--assets",
            str(assets_dir),
            "--backend",
            "maa",
            "--maa-dir",
            str(maa_dir),
            "--standalone",
        ]
        if adb_path:
            doctor_cmd.extend(["--adb", adb_path])

        doctor_proc = subprocess.run(
            doctor_cmd,
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=20,
            check=False,
        )
        if doctor_proc.returncode != 0:
            raise RuntimeError(
                f"haa doctor failed (exit={doctor_proc.returncode}): stderr={doctor_proc.stderr}"
            )
        doctor_report = json.loads(doctor_proc.stdout)
        assert doctor_report["ok"] is True
        checks_by_id = {c["id"]: c for c in doctor_report["checks"]}
        assert checks_by_id["maa.runtime"]["status"] == "ok", f"maa.runtime not ok: {checks_by_id['maa.runtime']}"
        assert checks_by_id["maa.adb"]["status"] == "ok", f"maa.adb not ok: {checks_by_id['maa.adb']}"
        assert checks_by_id["maa.devices"]["status"] == "ok", f"maa.devices not ok: {checks_by_id['maa.devices']}"
        maa_version = _extract_maa_version(doctor_report["checks"])
        assert maa_version and maa_version != "unknown", f"Could not extract MaaVersion: {checks_by_id['maa.runtime']}"

        # 2. MCP read-only + --allow-screen ONLY (NO --allow-run, NO --allow-config-write)
        mcp_args = [
            str(haa_dll),
            "mcp",
            "--root",
            str(root_dir),
            "--assets",
            str(assets_dir),
            "--standalone",
            "--backend",
            "maa",
            "--maa-dir",
            str(maa_dir),
            "--allow-screen",
        ]
        if adb_path:
            mcp_args.extend(["--adb", adb_path])

        params = StdioServerParameters(
            command=dotnet_exe,
            args=mcp_args,
            cwd=str(repo_root),
        )

        async with stdio_client(params) as (rx, tx):
            async with ClientSession(rx, tx) as session:
                init_res = await session.initialize()

                async def call(name: str, **kwargs):
                    res = await session.call_tool(name, arguments=kwargs)
                    parsed_text = json.loads(res.content[0].text)
                    assert _structured(res) == parsed_text, (
                        f"structuredContent mismatch for {name}"
                    )
                    return res

                # 2a. haa_diagnose_inspect
                diag_res = await call("haa_diagnose_inspect")
                assert not _is_error(diag_res)
                mcp_maa_version = _extract_maa_version(_structured(diag_res)["checks"])
                assert mcp_maa_version == maa_version

                # 2b. haa_device_discover
                disc_res = await call("haa_device_discover")
                assert not _is_error(disc_res)
                devices = _structured(disc_res)["devices"]
                online_devices = [d for d in devices if d.get("online")]
                assert online_devices, f"No online ADB devices detected: {devices}"
                target = online_devices[0]
                device_id = target["deviceId"]

                # 2c. Negative safety gates: AuthKey reason blocked, run_submit denied (0 inputs sent)
                auth_res = await call(
                    "haa_device_capture_screen",
                    deviceId=device_id,
                    reason="inspect AuthKey",
                )
                assert _is_error(auth_res)
                assert _structured(auth_res)["errorCode"] == "PERMANENTLY_FORBIDDEN"

                submit_res = await call(
                    "haa_run_submit",
                    previewDigest="sha256:0",
                    idempotencyKey="live-smoke-must-deny",
                )
                assert _is_error(submit_res)
                assert _structured(submit_res)["errorCode"] == "PERMISSION_DENIED"

                # 2d. Gated read-only screen capture -> verify PNG header & dimensions -> delete temp file
                cap_res = await call(
                    "haa_device_capture_screen",
                    deviceId=device_id,
                    reason="live_read_only_smoke",
                )
                assert not _is_error(cap_res), f"Screen capture failed: {_structured(cap_res)}"
                cap = _structured(cap_res)
                assert cap["ok"] is True
                assert cap["mimeType"] == "image/png"
                raw_png = base64.b64decode(cap["imageBase64"])

                temp_png = root_dir / "live_smoke_frame.png"
                temp_png_deleted = False
                try:
                    temp_png.write_bytes(raw_png)
                    disk_bytes = temp_png.read_bytes()
                    hdr_w, hdr_h = _parse_png_header(disk_bytes)
                    assert hdr_w == cap["width"] and hdr_h == cap["height"], (
                        f"PNG header {hdr_w}x{hdr_h} != metadata {cap['width']}x{cap['height']}"
                    )
                finally:
                    if temp_png.exists():
                        temp_png.unlink()
                    temp_png_deleted = not temp_png.exists()

                assert temp_png_deleted is True

        # 3. Real MaaFramework Controller + Resource Bundle + Screencap + AgentClient handle probe (0 taps)
        probe_cmd = [
            dotnet_exe,
            str(haa_dll),
            "maa-probe",
            "--root",
            str(root_dir),
            "--assets",
            str(assets_dir),
            "--maa-dir",
            str(maa_dir),
            "--device",
            device_id,
            "--probe-agent",
        ]
        if adb_path:
            probe_cmd.extend(["--adb", adb_path])

        probe_proc = subprocess.run(
            probe_cmd,
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=35,
            check=False,
        )
        if probe_proc.returncode != 0:
            raise RuntimeError(
                f"haa maa-probe failed (exit={probe_proc.returncode}): stdout={probe_proc.stdout}, stderr={probe_proc.stderr}"
            )
        maa_probe = json.loads(probe_proc.stdout)
        assert maa_probe["ok"] is True, f"haa maa-probe not ok: {maa_probe}"
        assert maa_probe["inputsSent"] == 0
        assert maa_probe["resourceLoaded"] is True
        assert maa_probe["controllerConnected"] is True
        assert maa_probe["taskerInited"] is True
        assert maa_probe["screencapSucceeded"] is True
        assert maa_probe["frameWidth"] > 0 and maa_probe["frameHeight"] > 0 and maa_probe["frameByteCount"] > 0
        assert maa_probe["agentClientPrepared"] is True
        assert maa_probe["handlesDestroyedCleanly"] is True

        return {
            "ok": True,
            "readOnlyVerified": True,
            "inputsSent": 0,
            "negotiatedProtocol": _protocol_version(init_res),
            "overallStatus": doctor_report["overallStatus"],
            "maaVersion": maa_version,
            "adbPath": checks_by_id["maa.adb"]["detail"],
            "deviceId": device_id,
            "deviceName": target.get("name"),
            "deviceResolution": target.get("resolution"),
            "screenTag": cap.get("screenTag"),
            "adbPngWidth": hdr_w,
            "adbPngHeight": hdr_h,
            "adbPngBytes": len(raw_png),
            "tempPngDeleted": temp_png_deleted,
            "maaProbe": {
                "resourceName": maa_probe.get("resourceName"),
                "loadedBundleCount": len(maa_probe.get("loadedBundles") or []),
                "controllerConnected": maa_probe["controllerConnected"],
                "controllerResolution": maa_probe.get("controllerResolution"),
                "deviceUuid": maa_probe.get("deviceUuid"),
                "taskerInited": maa_probe["taskerInited"],
                "screencapSucceeded": maa_probe["screencapSucceeded"],
                "frameWidth": maa_probe["frameWidth"],
                "frameHeight": maa_probe["frameHeight"],
                "frameChannels": maa_probe["frameChannels"],
                "frameByteCount": maa_probe["frameByteCount"],
                "agentClientPrepared": maa_probe["agentClientPrepared"],
                "handlesDestroyedCleanly": maa_probe["handlesDestroyedCleanly"],
                "timingsMs": maa_probe.get("timingsMs"),
            },
        }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Strictly read-only live verification against local MaaFramework DLLs and LDPlayer9/ADB."
    )
    parser.add_argument(
        "--maa-dir",
        default=os.environ.get(
            "MAAFW_BINARY_PATH",
            r"D:\agywork\HAA\.venv\Lib\site-packages\maa\bin",
        ),
        help="Directory containing MaaFramework.dll",
    )
    parser.add_argument(
        "--assets",
        default=os.environ.get("HAA_ASSETS_DIR", r"D:\agywork\HAA-wt-exp-lite\assets"),
        help="Path to HAA assets directory",
    )
    parser.add_argument(
        "--adb",
        default=os.environ.get("HAA_ADB_PATH"),
        help="Optional explicit adb.exe path",
    )
    args = parser.parse_args(argv)

    repo_root = Path(__file__).resolve().parents[1]
    dotnet_exe = os.environ.get("DOTNET_EXE", "dotnet")
    summary = asyncio.run(
        asyncio.wait_for(
            run_live_smoke(
                repo_root=repo_root,
                dotnet_exe=dotnet_exe,
                assets_dir=Path(args.assets),
                maa_dir=Path(args.maa_dir),
                adb_path=args.adb,
            ),
            timeout=60,
        )
    )
    print(json.dumps(summary, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
