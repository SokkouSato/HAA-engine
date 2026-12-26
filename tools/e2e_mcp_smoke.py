"""Live E2E smoke test for `haa serve` + `haa mcp` using the official MCP Python SDK.

Tests:
1. Live `haa serve` Named Pipe host + `haa mcp` attached over Named Pipe
   (catalog_describe, state_snapshot, device_discover, device_capture_screen + auth block,
   run_preview strict reject + valid compile, run_submit + idempotent replay, events_read,
   inventory_import + duplicate dedup + inventory_query, diagnose_inspect, plan_ap -> preview).
2. Read-only default `haa mcp --standalone` permission negative tests
   (blocks run_submit, inventory_import, device_capture_screen, and AuthKey/shutdown;
   allows inventory_query, diagnose_inspect, plan_ap).

Supports running against either:
- a NativeAOT single-file `haa.exe` binary (`--haa-bin <path>` or `HAA_BIN`), or
- a framework-dependent `haa.dll` via `dotnet` (`DOTNET_EXE`).
When `--assets` is omitted or absent, generates a realistic self-contained synthetic
assets directory so CI runners without external repositories can run the full E2E suite.
"""

from __future__ import annotations

import argparse
import asyncio
from importlib.metadata import version
import json
import os
from pathlib import Path
import site
import subprocess
import sys
import tempfile
import uuid


def _bootstrap_sdk() -> None:
    extra = os.environ.get("MCP_SDK_PATH")
    if extra and Path(extra).is_dir():
        sys.path.insert(0, extra)
        site.addsitedir(extra)


def create_synthetic_assets(base_dir: Path) -> Path:
    assets_dir = base_dir / "assets"
    (assets_dir / "resource" / "base").mkdir(parents=True, exist_ok=True)
    (assets_dir / "resource" / "resource_en").mkdir(parents=True, exist_ok=True)
    (assets_dir / "data").mkdir(parents=True, exist_ok=True)

    interface_doc = {
        "interface_version": 2,
        "name": "HAA-Synthetic",
        "version": "v1.0.0-e2e",
        "languages": {
            "zh_cn": "resource/base/interface_zh.json",
            "en_us": "resource/resource_en/interface_en.json",
        },
        "resource": [
            {"name": "Official_CN", "label": "Official CN", "path": ["resource/base"], "controller": ["Android"]},
            {
                "name": "Official_EN",
                "label": "Official EN",
                "path": ["resource/base", "resource/resource_en"],
                "controller": ["Android"],
            },
        ],
        "controller": [
            {"name": "Android", "type": "Adb", "display_short_side": 720, "display_raw": False}
        ],
        "task": [
            {"name": "Startup", "label": "$start_game", "entry": "Startup.Entry", "default_check": True, "option": []},
            {"name": "Daily", "label": "$daily", "entry": "Daily.Entry", "default_check": True, "option": []},
            {"name": "Dungeon", "label": "$dungeon", "entry": "Dungeon.Entry", "default_check": False, "option": []},
            {"name": "Resource", "label": "$resource", "entry": "Resource.Entry", "default_check": True, "option": []},
            {
                "name": "AP Combat",
                "label": "$ap_combat",
                "entry": "Combat.Entry",
                "default_check": True,
                "option": ["choose_stage_AP", "challenge_goal"],
            },
        ],
        "option": {
            "choose_stage_AP": {
                "type": "select",
                "label": "Choose Stage",
                "default_case": "stage.coin.n3",
                "cases": [
                    {
                        "name": "stage.coin.n3",
                        "label": "Coin N3 (25 AP)",
                        "stable_id": "coin.n3",
                        "pipeline_override": {"Combat.StageSelect": {"roi": [10, 20, 30, 40]}},
                    },
                    {
                        "name": "stage.exp.n4",
                        "label": "EXP N4 (40 AP)",
                        "stable_id": "exp.n4",
                        "pipeline_override": {"Combat.StageSelect": {"roi": [50, 60, 70, 80]}},
                    },
                ],
            },
            "challenge_goal": {
                "type": "select",
                "label": "Challenge Goal",
                "default_case": "consume_ap",
                "cases": [
                    {
                        "name": "consume_ap",
                        "label": "Consume AP",
                        "option": ["challenge_goal_ap_value"],
                        "pipeline_override": {"Combat.Goal": {"mode": "consume_ap"}},
                    },
                    {
                        "name": "challenge_count",
                        "label": "Challenge Count",
                        "option": ["challenge_goal_count_value"],
                        "pipeline_override": {"Combat.Goal": {"mode": "challenge_count"}},
                    },
                ],
            },
            "challenge_goal_ap_value": {
                "type": "input",
                "label": "Target AP",
                "inputs": [
                    {
                        "name": "challenge_goal_value",
                        "label": "AP Amount",
                        "default": "50",
                        "pipeline_type": "int",
                        "verify": "^[0-9]+$",
                    }
                ],
                "pipeline_override": {"Combat.Goal": {"target_ap": "{challenge_goal_value}"}},
            },
            "challenge_goal_count_value": {
                "type": "input",
                "label": "Run Count",
                "inputs": [
                    {
                        "name": "challenge_goal_value",
                        "label": "Count",
                        "default": "2",
                        "pipeline_type": "int",
                        "verify": "^[0-9]+$",
                    }
                ],
                "pipeline_override": {"Combat.Goal": {"target_count": "{challenge_goal_value}"}},
            },
        },
    }

    (assets_dir / "interface.json").write_text(json.dumps(interface_doc, indent=2), encoding="utf-8")
    (assets_dir / "resource" / "base" / "interface_zh.json").write_text(
        json.dumps(
            {
                "start_game": "Startup",
                "daily": "Daily",
                "dungeon": "Dungeon",
                "resource": "Resource",
                "ap_combat": "AP Combat",
            }
        ),
        encoding="utf-8",
    )
    (assets_dir / "resource" / "resource_en" / "interface_en.json").write_text(
        json.dumps(
            {
                "start_game": "Start Game",
                "daily": "Daily Quests",
                "dungeon": "Dungeon",
                "resource": "Resource Record",
                "ap_combat": "AP Combat",
            }
        ),
        encoding="utf-8",
    )
    (assets_dir / "data" / "task_capabilities.json").write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "tasks": {
                    "Startup.Entry": {"isStartupPanel": True},
                    "Combat.Entry": {"supportsFormation": True, "supportsCombatScript": True},
                },
            },
            indent=2,
        ),
        encoding="utf-8",
    )
    return assets_dir


def _structured(res) -> dict:
    if hasattr(res, "structuredContent"):
        return res.structuredContent
    return res.structured_content


def _is_error(res) -> bool:
    if hasattr(res, "isError"):
        return bool(res.isError)
    return bool(getattr(res, "is_error", False))


def _protocol_version(init_res) -> str:
    if hasattr(init_res, "protocolVersion"):
        return init_res.protocolVersion
    return init_res.protocol_version


def resolve_cli_invocation(repo_root: Path, dotnet_exe: str, haa_bin: Path | None) -> tuple[str, list[str], str]:
    if haa_bin is not None:
        if not haa_bin.is_file():
            raise FileNotFoundError(f"Native CLI binary not found: {haa_bin}")
        return str(haa_bin.resolve()), [], "native-bin"

    haa_dll = repo_root / "src" / "Haa.Cli" / "bin" / "Release" / "net10.0" / "haa.dll"
    if not haa_dll.is_file():
        raise FileNotFoundError(f"Built CLI not found: {haa_dll}")
    return dotnet_exe, [str(haa_dll)], "dotnet-dll"


async def run_e2e(
    repo_root: Path,
    dotnet_exe: str,
    assets_dir: Path | None,
    haa_bin: Path | None = None,
    agent_mode: str | None = None,
    child_env: dict[str, str] | None = None,
    standalone_backend: str | None = None,
) -> dict:
    _bootstrap_sdk()
    from mcp import ClientSession, StdioServerParameters
    from mcp.client.stdio import stdio_client

    cmd_exe, cmd_prefix, launch_mode = resolve_cli_invocation(repo_root, dotnet_exe, haa_bin)
    agent_mode_args = ["--agent-mode", agent_mode] if agent_mode else []
    standalone_backend_args = ["--backend", standalone_backend] if standalone_backend else []

    with tempfile.TemporaryDirectory(prefix="haa_engine_e2e_") as tmp:
        tmp_path = Path(tmp)
        root_dir = tmp_path / "workspace"
        root_dir.mkdir(parents=True, exist_ok=True)

        if assets_dir is not None and (assets_dir / "interface.json").is_file():
            effective_assets = assets_dir
            assets_source = "external"
        else:
            effective_assets = create_synthetic_assets(tmp_path)
            assets_source = "synthetic"

        pipe_name = f"HAA_ENGINE_E2E_{uuid.uuid4().hex[:12].upper()}"

        # Start live `haa serve` Named Pipe host
        host_proc = subprocess.Popen(
            [
                cmd_exe,
                *cmd_prefix,
                "serve",
                "--root",
                str(root_dir),
                "--assets",
                str(effective_assets),
                "--pipe",
                pipe_name,
                "--demo-devices",
                *agent_mode_args,
            ],
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            env=child_env,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )

        try:
            ready_line = host_proc.stdout.readline().strip() if host_proc.stdout else ""
            if ready_line != f"READY {pipe_name}":
                stderr_out = host_proc.stderr.read() if host_proc.stderr else ""
                raise RuntimeError(f"Host failed to start: stdout={ready_line!r}, stderr={stderr_out!r}")

            # Session 1: Attached to live pipe with opt-in flags
            params_full = StdioServerParameters(
                command=cmd_exe,
                args=[
                    *cmd_prefix,
                    "mcp",
                    "--root",
                    str(root_dir),
                    "--assets",
                    str(effective_assets),
                    "--pipe",
                    pipe_name,
                    "--allow-run",
                    "--allow-config-write",
                    "--allow-screen",
                    *agent_mode_args,
                ],
                env=child_env,
                cwd=str(repo_root),
            )

            async with stdio_client(params_full) as (rx, tx):
                async with ClientSession(rx, tx) as session:
                    init_res = await session.initialize()
                    tools_res = await session.list_tools()
                    tool_names = [t.name for t in tools_res.tools]
                    assert len(tool_names) == 12, f"Expected 12 tools, got {tool_names}"
                    assert "haa_inventory_query" in tool_names
                    assert "haa_diagnose_inspect" in tool_names
                    assert "haa_plan_ap" in tool_names

                    async def call(name: str, **kwargs):
                        res = await session.call_tool(name, arguments=kwargs)
                        parsed_text = json.loads(res.content[0].text)
                        sc = _structured(res)
                        assert sc == parsed_text, (
                            f"structuredContent mismatch for {name}: {sc} != {parsed_text}"
                        )
                        return res

                    # 1. Real catalog describe
                    cat_res = await call("haa_catalog_describe", languageCode="en_us")
                    assert not _is_error(cat_res)
                    cat = _structured(cat_res)
                    assert len(cat["tasks"]) >= 5
                    choose_stage = cat["options"]["choose_stage_AP"]
                    leaf_stage = next(c["name"] for c in choose_stage["cases"] if not c["childOptions"])

                    # 2. Strict preview negative: top-level misplaced challenge_goal_value=50 MUST fail
                    bad_preview = await call(
                        "haa_run_preview",
                        draft={
                            "tasks": [
                                {
                                    "taskEntry": "Combat.Entry",
                                    "options": {
                                        "choose_stage_AP": {"value": leaf_stage},
                                        "challenge_goal": {"value": "consume_ap"},
                                        "challenge_goal_value": {"value": "50"},
                                    },
                                }
                            ]
                        },
                    )
                    assert _is_error(bad_preview)
                    assert any(e["code"] == "UNCONSUMED_OPTION_KEY" for e in _structured(bad_preview)["errors"])

                    # 3. Valid preview -> submit -> idempotent replay -> terminal events
                    good_preview = await call(
                        "haa_run_preview",
                        draft={
                            "tasks": [
                                {
                                    "taskEntry": "Combat.Entry",
                                    "options": {
                                        "choose_stage_AP": {"value": leaf_stage},
                                        "challenge_goal": {
                                            "value": "consume_ap",
                                            "children": {
                                                "challenge_goal_ap_value": {
                                                    "inputs": {"challenge_goal_value": "50"}
                                                }
                                            },
                                        },
                                    },
                                }
                            ],
                            "budget": {
                                "maxSpentAp": 50,
                                "maxRuns": 2,
                                "allowPremium": False,
                                "maxMiniPotions": 0,
                                "maxHalfPotions": 0,
                                "maxFullPotions": 0,
                            },
                        },
                    )
                    assert not _is_error(good_preview)
                    digest = _structured(good_preview)["commitment"]["contentDigest"]
                    assert digest.startswith("sha256:")

                    sub1 = await call("haa_run_submit", previewDigest=digest, idempotencyKey="sdk-e2e-key-1")
                    assert not _is_error(sub1)
                    assert not _structured(sub1)["idempotentReplay"]
                    intent_id = _structured(sub1)["intentId"]

                    sub2 = await call("haa_run_submit", previewDigest=digest, idempotencyKey="sdk-e2e-key-1")
                    assert not _is_error(sub2)
                    assert _structured(sub2)["idempotentReplay"]
                    assert _structured(sub2)["intentId"] == intent_id

                    # Poll monotonic events until terminal receipt
                    receipt = None
                    events_seen = []
                    cursor = 0
                    for _ in range(50):
                        ev_res = await call("haa_events_read", afterSeq=cursor, limit=50, intentId=intent_id)
                        payload = _structured(ev_res)
                        events_seen.extend(payload["events"])
                        cursor = payload["nextAfterSeq"]
                        receipt = payload.get("latestReceipt")
                        if receipt is not None:
                            break
                        await asyncio.sleep(0.05)

                    assert receipt is not None, "Expected terminal receipt"
                    assert receipt["terminalState"] == "Succeeded"

                    # 4. Device discover + screen capture + auth screen block
                    devs = await call("haa_device_discover")
                    assert not _is_error(devs)
                    assert len(_structured(devs)["devices"]) == 2

                    scr_ok = await call("haa_device_capture_screen", deviceId="emu-1", reason="inspect")
                    assert not _is_error(scr_ok)
                    assert _structured(scr_ok)["ok"]

                    scr_auth = await call("haa_device_capture_screen", deviceId="emu-auth", reason="inspect")
                    assert _is_error(scr_auth)
                    assert _structured(scr_auth)["errorCode"] == "AUTH_SCREEN_BLOCKED"

                    # 5. haa.inventory.v1 import + duplicate dedup
                    inv_snap = {
                        "schemaVersion": 1,
                        "eventId": "e2e-inv-001",
                        "capturedAtUtc": "2026-12-25T08:00:00Z",
                        "source": "e2e-test",
                        "playerSpaceId": "p1",
                        "scope": "full",
                        "resources": {"coin": {"value": 12345}},
                        "items": {"item_1": {"quantity": 7, "name": "Seed", "category": "mat"}},
                        "characters": [{"cardId": "c_100", "level": 60, "limitBreak": 3, "skillLevel": 100}],
                        "arCards": [{"arId": "ar_10", "level": 50, "limitBreak": 1}],
                    }
                    inv1 = await call("haa_inventory_import", snapshot=inv_snap)
                    assert not _is_error(inv1)
                    assert not _structured(inv1)["duplicate"]
                    inv2 = await call("haa_inventory_import", snapshot=inv_snap)
                    assert not _is_error(inv2)
                    assert _structured(inv2)["duplicate"]

                    # 5b. Fine-grained read-only inventory query via haa_inventory_query
                    inv_q = await call(
                        "haa_inventory_query",
                        playerSpaceId="p1",
                        nameContains="seed",
                        category="mat",
                        minQuantity=5,
                        cardId="c_100",
                        arId="ar_10",
                        includeResources=True,
                        includeItems=True,
                        includeCharacters=True,
                        includeArCards=True,
                        limit=50,
                    )
                    assert not _is_error(inv_q)
                    inv_q_data = _structured(inv_q)
                    assert inv_q_data["ok"] is True
                    assert inv_q_data["totalSpacesMatched"] == 1
                    assert inv_q_data["returnedResourceCount"] == 1
                    assert inv_q_data["returnedItemCount"] == 1
                    assert inv_q_data["returnedCharacterCount"] == 1
                    assert inv_q_data["returnedArCardCount"] == 1
                    assert inv_q_data["spaces"][0]["items"][0]["itemId"] == "item_1"

                    # 6. State snapshot reflects inventory + recent run
                    state_res = await call("haa_state_snapshot")
                    assert not _is_error(state_res)
                    assert _structured(state_res)["inventory"]["totalEventsApplied"] == 1

                    # 7. Engine diagnostics via haa_diagnose_inspect
                    diag_res = await call("haa_diagnose_inspect")
                    assert not _is_error(diag_res)
                    diag = _structured(diag_res)
                    assert diag["ok"] is True
                    assert diag["catalogLoaded"] is True
                    assert diag["ledger"]["succeededCount"] >= 1

                    # 8. AP planning via haa_plan_ap -> preview suggestedDraft via haa_run_preview
                    plan_res = await call(
                        "haa_plan_ap",
                        currentAp=60,
                        maxAp=120,
                        playerSpaceId="p1",
                        materialTargets={"item_1": 10},
                        stages=[
                            {
                                "stageId": leaf_stage,
                                "label": f"Stage {leaf_stage}",
                                "apCost": 25,
                                "utility": 25.0,
                                "dropRates": {"item_1": 1.5},
                                "taskEntry": "Combat.Entry",
                                "taskOptions": {
                                    "choose_stage_AP": {"value": leaf_stage}
                                },
                            }
                        ],
                    )
                    assert not _is_error(plan_res)
                    plan = _structured(plan_res)
                    assert plan["ok"] is True
                    assert plan["totalSpentAp"] == 50
                    assert plan["materialGaps"][0]["ownedQuantity"] == 7
                    assert plan["materialGaps"][0]["deficit"] == 3
                    assert plan["suggestedDraft"] is not None

                    plan_preview = await call("haa_run_preview", draft=plan["suggestedDraft"])
                    assert not _is_error(plan_preview)
                    assert _structured(plan_preview)["commitment"]["contentDigest"].startswith("sha256:")

                    # 9. Cancel check (unknown intent returns clean error without crashing)
                    cancel_res = await call("haa_run_cancel", intentId="run_nonexistent", force=False)
                    assert _is_error(cancel_res)
                    assert _structured(cancel_res)["errorCode"] == "INTENT_NOT_FOUND"

            # Session 2: Standalone --read-only precedence over --allow-* flags + negative gates
            params_ro = StdioServerParameters(
                command=cmd_exe,
                args=[
                    *cmd_prefix,
                    "mcp",
                    "--root",
                    str(root_dir),
                    "--assets",
                    str(effective_assets),
                    "--standalone",
                    "--allow-run",
                    "--allow-config-write",
                    "--allow-screen",
                    "--read-only",
                    *standalone_backend_args,
                    *agent_mode_args,
                ],
                env=child_env,
                cwd=str(repo_root),
            )
            async with stdio_client(params_ro) as (rx, tx):
                async with ClientSession(rx, tx) as ro_session:
                    await ro_session.initialize()
                    ro_sub = await ro_session.call_tool(
                        "haa_run_submit",
                        arguments={"previewDigest": "sha256:0", "idempotencyKey": "k"},
                    )
                    assert _is_error(ro_sub)
                    assert _structured(ro_sub)["errorCode"] == "PERMISSION_DENIED"

                    ro_imp = await ro_session.call_tool(
                        "haa_inventory_import",
                        arguments={"snapshot": inv_snap},
                    )
                    assert _is_error(ro_imp)
                    assert _structured(ro_imp)["errorCode"] == "PERMISSION_DENIED"

                    ro_scr = await ro_session.call_tool(
                        "haa_device_capture_screen",
                        arguments={"deviceId": "emu-1"},
                    )
                    assert _is_error(ro_scr)
                    assert _structured(ro_scr)["errorCode"] == "PERMISSION_DENIED"

                    # haa_inventory_query, haa_diagnose_inspect, and haa_plan_ap MUST succeed in --read-only mode
                    ro_qry = await ro_session.call_tool(
                        "haa_inventory_query",
                        arguments={"playerSpaceId": "p1", "itemId": "item_1"},
                    )
                    assert not _is_error(ro_qry)
                    assert _structured(ro_qry)["ok"] is True
                    assert _structured(ro_qry)["returnedItemCount"] == 1

                    ro_diag = await ro_session.call_tool("haa_diagnose_inspect", arguments={})
                    assert not _is_error(ro_diag)
                    ro_diag_data = _structured(ro_diag)
                    assert ro_diag_data["ok"] is True
                    standalone_maa_verified = False
                    if standalone_backend == "maa":
                        ro_checks = ro_diag_data.get("checks")
                        assert isinstance(ro_checks, list), f"Expected checks list in standalone maa diagnose: {ro_diag_data}"
                        ro_check_map = {
                            str(c.get("id", "")).strip(): str(c.get("status", "")).strip().lower()
                            for c in ro_checks
                            if isinstance(c, dict) and c.get("id")
                        }
                        assert "maa.runtime" in ro_check_map, f"Missing maa.runtime check: {ro_check_map}"
                        assert "native_agent.handlers" in ro_check_map, (
                            f"Missing native_agent.handlers check: {ro_check_map}"
                        )
                        assert all(st != "error" for st in ro_check_map.values()), (
                            f"Unexpected error check in standalone maa diagnose: {ro_check_map}"
                        )
                        assert ro_check_map["native_agent.handlers"] in {"ok", "warn"}, (
                            f"Unexpected native_agent.handlers status: {ro_check_map['native_agent.handlers']!r}"
                        )
                        standalone_maa_verified = True

                    ro_plan = await ro_session.call_tool(
                        "haa_plan_ap",
                        arguments={
                            "currentAp": 40,
                            "maxAp": 120,
                            "stages": [{"stageId": "s1", "label": "S1", "apCost": 20}],
                        },
                    )
                    assert not _is_error(ro_plan)
                    assert _structured(ro_plan)["totalSpentAp"] == 40

                    ro_forbidden = await ro_session.call_tool(
                        "haa_run_preview",
                        arguments={
                            "draft": {
                                "tasks": [{"taskEntry": "Combat.Entry"}],
                                "policy": {"shutdown": True},
                            }
                        },
                    )
                    assert _is_error(ro_forbidden)
                    assert _structured(ro_forbidden)["errorCode"] == "PERMANENTLY_FORBIDDEN"

            return {
                "launchMode": launch_mode,
                "agentMode": agent_mode or "auto",
                "standaloneBackend": standalone_backend or "dry-run",
                "standaloneMaaChecksVerified": standalone_maa_verified,
                "assetsSource": assets_source,
                "mcpSdkVersion": version("mcp"),
                "negotiatedProtocol": _protocol_version(init_res),
                "toolCount": len(tool_names),
                "tools": tool_names,
                "catalogTasks": len(cat["tasks"]),
                "intentId": intent_id,
                "terminalState": receipt["terminalState"],
                "eventCount": len(events_seen),
                "inventoryQueryMatchedItems": inv_q_data["returnedItemCount"],
                "diagnoseOverallStatus": diag["overallStatus"],
                "planTotalSpentAp": plan["totalSpentAp"],
                "planSuggestedDraftPreviewOk": _structured(plan_preview)["ok"],
                "readOnlyPrecedenceAndNegativeGatesPassed": True,
            }
        finally:
            host_proc.terminate()
            try:
                host_proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                host_proc.kill()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Live E2E MCP smoke test for HAA-engine.")
    parser.add_argument(
        "--haa-bin",
        default=os.environ.get("HAA_BIN"),
        help="Optional path to NativeAOT haa.exe binary (defaults to dotnet + built haa.dll).",
    )
    parser.add_argument(
        "--assets",
        default=os.environ.get("HAA_ASSETS_DIR", r"D:\agywork\HAA-wt-exp-lite\assets"),
        help="Path to HAA assets directory (falls back to synthetic assets if missing).",
    )
    parser.add_argument(
        "--agent-mode",
        choices=["auto", "required", "disabled"],
        default=None,
        help="Optional --agent-mode value passed to haa serve and haa mcp (e.g. disabled).",
    )
    parser.add_argument(
        "--standalone-backend",
        choices=["dry-run", "maa"],
        default=None,
        help="Optional --backend value passed to standalone read-only haa mcp in Session 2 (e.g. maa).",
    )
    args = parser.parse_args(argv)

    repo_root = Path(__file__).resolve().parents[1]
    dotnet_exe = os.environ.get("DOTNET_EXE", "dotnet")
    haa_bin = Path(args.haa_bin) if args.haa_bin else None
    assets_dir = Path(args.assets) if args.assets else None

    summary = asyncio.run(
        asyncio.wait_for(
            run_e2e(
                repo_root,
                dotnet_exe,
                assets_dir,
                haa_bin=haa_bin,
                agent_mode=args.agent_mode,
                standalone_backend=args.standalone_backend,
            ),
            timeout=60,
        )
    )
    print(json.dumps(summary, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
