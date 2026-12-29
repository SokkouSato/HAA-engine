"""Pytest unit tests for tools/push_stitch_context.py."""

from __future__ import annotations

import json
from pathlib import Path
import sys
import tempfile
from unittest import mock

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

import push_stitch_context as stitch_ctx  # noqa: E402


def test_sanitizer_strips_paths_emails_secrets_middle_dots_and_emojis() -> None:
    dirty = {
        "rootDirectory": r"C:\Users\Administrator\AppData\Local\Temp\haa_ws",
        "assetsDirectory": r"D:\agywork\HAA-engine\assets",
        "authKey": "super-secret-authkey-value",
        "STITCH_API_KEY": "AIzaSySecretKey1234567890123456",
        "nested": {
            "note": "User alice@example.com ran /home/alice/haa with detail \u00b7 ok \U0001F680",
            "pipe": "Install hash FEF80D4014F1A1D4, pipe HAA_ENGINE_FEF80D4014F1A1D4",
            "unc": r"\\fileserver\share\secret.json",
        },
    }

    cleaned = stitch_ctx.sanitize_object(dirty)
    assert "authKey" not in cleaned
    assert "STITCH_API_KEY" not in cleaned
    assert r"C:\Users" not in json.dumps(cleaned)
    assert r"D:\agywork" not in json.dumps(cleaned)
    assert "/home/alice" not in json.dumps(cleaned)
    assert "alice@example.com" not in json.dumps(cleaned)
    assert "\u00b7" not in json.dumps(cleaned)
    assert "\U0001F680" not in json.dumps(cleaned)
    assert "FEF80D4014F1A1D4" not in json.dumps(cleaned)
    stitch_ctx.assert_payload_clean(cleaned)


def test_assert_payload_clean_rejects_leaks_and_disallowed_chars() -> None:
    bad_samples = [
        {"path": r"D:\agywork\HAA-engine\dist\haa.exe"},
        {"path": "/Users/dev/project"},
        {"email": "ops@example.com"},
        {"authKey": "abc"},
        {"note": "Bearer ghp_abcdefghijklmnopqrstuvwxyz123456"},
        {"note": "hello \u00b7 world"},
        {"note": "done \U0001F389"},
    ]
    for sample in bad_samples:
        with pytest.raises(ValueError, match="security/hygiene audit"):
            stitch_ctx.assert_payload_clean(sample)


def test_sanitize_doctor_report_extracts_handlers_and_strips_local_paths() -> None:
    raw = {
        "ok": True,
        "overallStatus": "degraded",
        "installHash": "FEF80D4014F1A1D4",
        "pipeName": "HAA_ENGINE_FEF80D4014F1A1D4",
        "rootDirectory": r"C:\Users\Administrator\AppData\Local\Temp\ws",
        "assetsDirectory": r"C:\Users\Administrator\AppData\Local\Temp\assets",
        "catalogLoaded": True,
        "catalogTaskCount": 5,
        "catalogOptionCount": 4,
        "appState": {"exists": False, "warnings": []},
        "inventory": {"playerSpaces": ["ps1"], "totalEventsApplied": 3},
        "ledger": {
            "totalIntents": 2,
            "activeCount": 0,
            "outcomeUnknownCount": 0,
            "failedCount": 0,
            "succeededCount": 2,
            "stoppedCount": 0,
            "cancelledCount": 0,
            "lastEventSeq": 9,
            "recentTerminalReceipts": [{"id": "r1"}],
            "recentErrorEvents": [],
        },
        "checks": [
            {
                "id": "runtime.identity",
                "category": "runtime",
                "status": "ok",
                "message": "Install hash FEF80D4014F1A1D4, pipe HAA_ENGINE_FEF80D4014F1A1D4.",
                "detail": r"C:\Users\Administrator\AppData\Local\Temp\ws",
            },
            {
                "id": "native_agent.handlers",
                "category": "native_agent",
                "status": "ok",
                "message": "Registered 11 native handler(s).",
                "detail": (
                    "mode=auto; actions=Counter,GoBack; recognizers=GroupAvatarInfo; "
                    r"modules=wave1,wave2; tiny_ocr=available (D:\agywork\HAA\bin\haa_ocr_tiny.dll)"
                ),
            },
        ],
    }

    sanitized = stitch_ctx.sanitize_doctor_report(raw)
    stitch_ctx.assert_payload_clean(sanitized)
    assert sanitized["ok"] is True
    assert sanitized["catalogTaskCount"] == 5
    assert sanitized["inventory"]["playerSpaceCount"] == 1
    assert sanitized["ledger"]["succeededCount"] == 2
    assert sanitized["nativeHandlers"]["actions"] == ["Counter", "GoBack"]
    assert sanitized["nativeHandlers"]["recognizers"] == ["GroupAvatarInfo"]
    assert sanitized["nativeHandlers"]["modules"] == ["wave1", "wave2"]
    assert "<redacted-path>" in sanitized["nativeHandlers"]["tinyOcr"]


def test_real_repo_collectors_produce_clean_schema_valid_payloads() -> None:
    git_info = {"headSha": "abc1234567890", "shortSha": "abc1234", "branch": "main", "commitDateUtc": "2026-12-25T19:00:00Z"}
    collected_at = "2026-12-25T19:30:00Z"

    mig = stitch_ctx.collect_migration_coverage(REPO_ROOT, git_info, collected_at)
    assert mig.data_source == "haa-engine-migration-audit"
    assert mig.data["frDpCompliance"]["valid"] is True
    assert mig.data["frDpCompliance"]["zeroNugetCompliant"] is True
    assert mig.data["migrationCoverage"]["legacyDecoratorTotal"] >= 17
    assert mig.data["migrationCoverage"]["coveredHandlerCount"] >= 11
    assert set(mig.data["migrationCoverage"]["coveredHandlers"]).issubset(
        set(mig.data["migrationCoverage"]["legacyDecorators"])
    )
    stitch_ctx.assert_payload_clean(mig.to_stitch_body())

    qual = stitch_ctx.collect_quality_and_perf(
        REPO_ROOT,
        git_info,
        collected_at,
        skip_gh=True,
        skip_replay_gate=True,
    )
    assert qual.data_source == "haa-engine-ci-and-aot-metrics"
    assert qual.data["nativeAot"]["budgetMb"] == stitch_ctx.verify_aot_release.DEFAULT_MAX_SIZE_MB
    assert qual.data["tests"]["goldenFixtures"]["waveFixtureCount"] >= 11
    assert qual.data["tests"]["goldenFixtures"]["supportRulesGoldenCases"] == 40
    assert qual.data["tests"]["goldenFixtures"]["supportReplayCases"] == 9
    stitch_ctx.assert_payload_clean(qual.to_stitch_body())


def test_build_context_command_create_upsert_and_dry_run() -> None:
    env = stitch_ctx.ContextEnvelope(
        stream_key="migration",
        stream_name="haa_engine_migration_coverage",
        data_source="haa-engine-migration-audit",
        description="Migration audit snapshot",
        schema="JSON object: {ok}",
        annotations={"repo": "SokkouSato/HAA-engine"},
        data={"ok": True},
    )

    action, args = stitch_ctx.build_context_command(
        mode="create",
        workspace="ws-123",
        envelope=env,
        existing_context_id="ctx-old",
        dry_run=True,
    )
    assert action == "create"
    assert args[:4] == ["create", "context", "-w", "ws-123"]
    assert "--dry-run" in args
    assert "--json" in args
    parsed = json.loads(args[args.index("--json") + 1])
    assert parsed["dataSource"] == "haa-engine-migration-audit"
    assert parsed["data"] == {"ok": True}

    action2, args2 = stitch_ctx.build_context_command(
        mode="upsert",
        workspace="ws-123",
        envelope=env,
        existing_context_id="ctx-old",
        dry_run=False,
    )
    assert action2 == "edit"
    assert args2[:5] == ["edit", "context", "ctx-old", "-w", "ws-123"]
    assert "--dry-run" not in args2


def test_push_telemetry_upsert_persists_ids_and_updates_on_second_run() -> None:
    calls: list[list[str]] = []

    def fake_run_stitch_json(stitch_cmd: list[str], args: list[str], cwd: Path, timeout_s: int = 60) -> dict:
        calls.append(list(args))
        if args[:2] == ["find", "contexts"]:
            return {"success": True, "data": {"items": []}}
        if args[:2] == ["create", "context"] and "--schema" in args:
            return {"title": "create context payload schema", "properties": {"body": {"required": ["data", "description"]}}}
        if args[:2] == ["edit", "context"] and "--schema" in args:
            return {"title": "edit context payload schema", "properties": {"body": {"required": []}}}
        if args[:2] == ["create", "context"]:
            return {"success": True, "data": {"id": f"ctx-{len(calls)}"}}
        if args[:2] == ["edit", "context"]:
            return {"success": True, "data": {"id": args[2]}}
        if args[:2] == ["upload", "file"]:
            return {"success": True, "fileId": "file-1"}
        if args[:2] == ["find", "loops"]:
            return {"success": True, "data": {"items": [{"id": "loop-1"}]}}
        if args[:2] == ["generate", "insights"]:
            return {"success": True, "data": {"status": "queued"}}
        raise AssertionError(f"Unexpected stitch call: {args}")

    with tempfile.TemporaryDirectory(prefix="haa_stitch_test_") as tmp:
        state_file = Path(tmp) / ".stitch-context-ids.json"
        doctor_file = Path(tmp) / "doctor.json"
        doctor_file.write_text(json.dumps({"ok": True, "overallStatus": "healthy", "catalogLoaded": True, "checks": []}), encoding="utf-8")

        with mock.patch.object(stitch_ctx, "resolve_stitch_command", return_value=["stitch"]), mock.patch.object(
            stitch_ctx, "run_stitch_json", side_effect=fake_run_stitch_json
        ):
            # 1st live upsert creates contexts and persists IDs
            res1 = stitch_ctx.push_telemetry(
                repo_root=REPO_ROOT,
                workspace="ws-test",
                mode="upsert",
                dry_run=False,
                streams=("migration", "health"),
                state_file=state_file,
                doctor_json=doctor_file,
                skip_gh=True,
                skip_replay_gate=True,
            )
            assert res1["ok"] is True
            assert [c["action"] for c in res1["contexts"]] == ["create", "create"]
            saved = stitch_ctx.load_context_state(state_file)
            assert saved["workspace"] == "ws-test"
            assert set(saved["contexts"].keys()) == {
                "haa_engine_migration_coverage",
                "haa_engine_runtime_health",
            }

            # 2nd dry-run upsert validates create+edit schemas and calls edit --dry-run
            res2 = stitch_ctx.push_telemetry(
                repo_root=REPO_ROOT,
                workspace="ws-test",
                mode="upsert",
                dry_run=True,
                streams=("migration", "health"),
                state_file=state_file,
                doctor_json=doctor_file,
                skip_gh=True,
                skip_replay_gate=True,
                upload_docs=True,
                trigger_loop=True,
            )
            assert res2["ok"] is True
            assert res2["schemaCheck"]["editSchemaTitle"] == "edit context payload schema"
            assert [c["action"] for c in res2["contexts"]] == ["edit", "edit"]
            assert len(res2["uploadedDocs"]) == 2
            assert res2["loopTrigger"]["priorities"] == ["loop-1"]


def test_resolve_stitch_command_prefers_node_for_windows_cmd_shim() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_stitch_shim_") as tmp:
        root = Path(tmp)
        shim = root / "stitch.CMD"
        shim.write_text("@echo off\n", encoding="ascii")
        node = root / "node.exe"
        node.write_bytes(b"MZ")
        js = root / "node_modules" / "@google" / "stitch" / "dist" / "stitch.js"
        js.parent.mkdir(parents=True, exist_ok=True)
        js.write_text("// stub\n", encoding="ascii")

        resolved = stitch_ctx.resolve_stitch_command(str(shim))
        assert resolved == [str(node), str(js)]


def test_push_telemetry_upsert_resolves_remote_contexts_and_picks_newest_duplicate() -> None:
    calls: list[list[str]] = []

    remote_contexts = [
        # Unrelated repo should be ignored even with matching stream name
        {
            "id": "ctx-other-repo",
            "dataSource": "haa-engine-migration-audit",
            "annotations": {"repo": "OtherOrg/OtherRepo", "stream": "haa_engine_migration_coverage"},
            "updatedAt": "2026-12-30T00:00:00Z",
        },
        # Older duplicate for migration stream
        {
            "id": "ctx-mig-old",
            "dataSource": "haa-engine-migration-audit",
            "annotations": {"repo": stitch_ctx.DEFAULT_REPO_SLUG, "stream": "haa_engine_migration_coverage"},
            "updatedAt": "2026-12-20T00:00:00Z",
        },
        # Newer duplicate for migration stream (must win deterministically)
        {
            "id": "ctx-mig-new",
            "dataSource": "haa-engine-migration-audit",
            "annotations": {"repo": stitch_ctx.DEFAULT_REPO_SLUG, "stream": "haa_engine_migration_coverage"},
            "updatedAt": "2026-12-25T12:00:00Z",
        },
        # Existing context for health stream
        {
            "id": "ctx-health-1",
            "dataSource": "haa-engine-doctor-and-ledger",
            "annotations": {"repo": stitch_ctx.DEFAULT_REPO_SLUG, "stream": "haa_engine_runtime_health"},
            "createdAt": "2026-12-24T00:00:00Z",
        },
    ]

    def fake_run_stitch_json(stitch_cmd: list[str], args: list[str], cwd: Path, timeout_s: int = 60) -> dict:
        calls.append(list(args))
        if args[:2] == ["find", "contexts"]:
            return {"success": True, "data": {"items": remote_contexts}}
        if args[:2] == ["create", "context"] and "--schema" in args:
            return {"title": "create schema", "properties": {"body": {"required": ["data", "description"]}}}
        if args[:2] == ["edit", "context"] and "--schema" in args:
            return {"title": "edit schema", "properties": {"body": {"required": []}}}
        if args[:2] == ["edit", "context"]:
            return {"success": True, "data": {"id": args[2]}}
        raise AssertionError(f"Unexpected stitch call: {args}")

    with tempfile.TemporaryDirectory(prefix="haa_stitch_remote_") as tmp:
        # Missing state file (simulates ephemeral CI runner)
        state_file = Path(tmp) / ".stitch-context-ids.json"
        doctor_file = Path(tmp) / "doctor.json"
        doctor_file.write_text(
            json.dumps({"ok": True, "overallStatus": "healthy", "catalogLoaded": True, "checks": []}),
            encoding="utf-8",
        )

        with mock.patch.object(stitch_ctx, "resolve_stitch_command", return_value=["stitch"]), mock.patch.object(
            stitch_ctx, "run_stitch_json", side_effect=fake_run_stitch_json
        ):
            dry_res = stitch_ctx.push_telemetry(
                repo_root=REPO_ROOT,
                workspace="ws-ci",
                mode="upsert",
                dry_run=True,
                streams=("migration", "health"),
                state_file=state_file,
                doctor_json=doctor_file,
                skip_gh=True,
                skip_replay_gate=True,
            )
            assert dry_res["ok"] is True
            assert dry_res["schemaCheck"]["editSchemaTitle"] == "edit schema"
            assert [(c["stream"], c["action"], c["contextId"]) for c in dry_res["contexts"]] == [
                ("haa_engine_migration_coverage", "edit", "ctx-mig-new"),
                ("haa_engine_runtime_health", "edit", "ctx-health-1"),
            ]
            assert any(c[:2] == ["find", "contexts"] for c in calls)

            live_res = stitch_ctx.push_telemetry(
                repo_root=REPO_ROOT,
                workspace="ws-ci",
                mode="upsert",
                dry_run=False,
                streams=("migration", "health"),
                state_file=state_file,
                doctor_json=doctor_file,
                skip_gh=True,
                skip_replay_gate=True,
            )
            assert [(c["stream"], c["action"], c["contextId"]) for c in live_res["contexts"]] == [
                ("haa_engine_migration_coverage", "edit", "ctx-mig-new"),
                ("haa_engine_runtime_health", "edit", "ctx-health-1"),
            ]
            saved = stitch_ctx.load_context_state(state_file)
            assert saved["contexts"] == {
                "haa_engine_migration_coverage": "ctx-mig-new",
                "haa_engine_runtime_health": "ctx-health-1",
            }


def test_push_telemetry_upsert_fails_closed_when_find_contexts_errors() -> None:
    def failing_run_stitch_json(stitch_cmd: list[str], args: list[str], cwd: Path, timeout_s: int = 60) -> dict:
        if args[:2] == ["find", "contexts"]:
            raise RuntimeError("Stitch CLI failed (exit=1): find contexts")
        raise AssertionError(f"Should not proceed after find contexts error: {args}")

    with tempfile.TemporaryDirectory(prefix="haa_stitch_fail_") as tmp:
        state_file = Path(tmp) / ".stitch-context-ids.json"
        with mock.patch.object(stitch_ctx, "resolve_stitch_command", return_value=["stitch"]), mock.patch.object(
            stitch_ctx, "run_stitch_json", side_effect=failing_run_stitch_json
        ):
            with pytest.raises(RuntimeError, match="find contexts"):
                stitch_ctx.push_telemetry(
                    repo_root=REPO_ROOT,
                    workspace="ws-ci",
                    mode="upsert",
                    dry_run=False,
                    streams=("migration",),
                    state_file=state_file,
                    skip_gh=True,
                    skip_replay_gate=True,
                )


def test_collect_aot_metrics_propagates_rss_bloat_and_maa_fields() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_stitch_aot_") as tmp:
        metrics_path = Path(tmp) / "aot-metrics.json"
        metrics_path.write_text(
            json.dumps(
                {
                    "ok": True,
                    "haaExeBytes": 4 * 1024 * 1024,
                    "haaExeMb": 4.0,
                    "maxSizeMb": 8.0,
                    "meetsIdealUnder5Mb": True,
                    "maxColdStartMs": 1500.0,
                    "coldStartHelpFirstMs": 45.0,
                    "coldStartHelpMedianMs": 32.0,
                    "coldStartDoctorFirstMs": 110.0,
                    "coldStartDoctorMedianMs": 95.0,
                    "maxRssMb": 46.0,
                    "peakRssMb": 18.5,
                    "rssWithinBudget": True,
                    "bloatCheckPassed": True,
                    "doctorBackend": "maa",
                    "maaBackendVerified": True,
                    "zeroPythonVerified": True,
                    "mcpSmokeOk": True,
                    "mcpToolCount": 12,
                }
            ),
            encoding="utf-8",
        )
        metrics = stitch_ctx._collect_aot_metrics(haa_exe=None, aot_metrics_json=metrics_path)
        stitch_ctx.assert_payload_clean(metrics)
        assert metrics["measured"] is True
        assert metrics["maxColdStartMs"] == 1500.0
        assert metrics["maxRssMb"] == 46.0
        assert metrics["peakRssMb"] == 18.5
        assert metrics["rssWithinBudget"] is True
        assert metrics["bloatCheckPassed"] is True
        assert metrics["doctorBackend"] == "maa"
        assert metrics["maaBackendVerified"] is True
        assert metrics["zeroPythonVerified"] is True


def test_main_wires_run_dotnet_tests_flag() -> None:
    captured: dict = {}

    def fake_push_telemetry(**kwargs):
        captured.update(kwargs)
        return {"ok": True}

    with mock.patch.object(stitch_ctx, "push_telemetry", side_effect=fake_push_telemetry):
        rc = stitch_ctx.main(
            [
                "--workspace",
                "ws-1",
                "--dry-run",
                "--run-dotnet-tests",
                "--streams",
                "quality",
            ]
        )
    assert rc == 0
    assert captured["run_dotnet_tests"] is True
    assert captured["dry_run"] is True
    assert captured["streams"] == ("quality",)


def test_find_remote_contexts_paginates_with_page_size_and_page_token() -> None:
    calls: list[list[str]] = []

    def fake_run_stitch_json(stitch_cmd: list[str], args: list[str], cwd: Path, timeout_s: int = 60) -> dict:
        calls.append(list(args))
        if "--page-token" not in args:
            return {
                "success": True,
                "data": {
                    "items": [
                        {
                            "id": "ctx-mig-p1",
                            "dataSource": "haa-engine-migration-audit",
                            "annotations": {
                                "repo": stitch_ctx.DEFAULT_REPO_SLUG,
                                "stream": "haa_engine_migration_coverage",
                            },
                            "updatedAt": "2026-12-25T10:00:00Z",
                        }
                    ],
                    "nextPageToken": "tok-page-2",
                },
            }
        return {
            "success": True,
            "data": {
                "items": [
                    {
                        "id": "ctx-health-p2",
                        "dataSource": "haa-engine-doctor-and-ledger",
                        "annotations": {
                            "repo": stitch_ctx.DEFAULT_REPO_SLUG,
                            "stream": "haa_engine_runtime_health",
                        },
                        "updatedAt": "2026-12-25T11:00:00Z",
                    }
                ],
                "nextPageToken": "tok-page-2",  # Repeated token must terminate loop safely
            },
        }

    envelopes = [
        stitch_ctx.ContextEnvelope(
            stream_key="migration",
            stream_name="haa_engine_migration_coverage",
            data_source="haa-engine-migration-audit",
            description="mig",
            schema="{}",
            annotations={"repo": stitch_ctx.DEFAULT_REPO_SLUG, "stream": "haa_engine_migration_coverage"},
            data={},
        ),
        stitch_ctx.ContextEnvelope(
            stream_key="health",
            stream_name="haa_engine_runtime_health",
            data_source="haa-engine-doctor-and-ledger",
            description="health",
            schema="{}",
            annotations={"repo": stitch_ctx.DEFAULT_REPO_SLUG, "stream": "haa_engine_runtime_health"},
            data={},
        ),
    ]

    with mock.patch.object(stitch_ctx, "run_stitch_json", side_effect=fake_run_stitch_json):
        found = stitch_ctx.find_remote_contexts_by_stream(
            ["stitch"],
            "ws-paged",
            stitch_ctx.DEFAULT_REPO_SLUG,
            envelopes,
            REPO_ROOT,
        )

    assert found == {
        "haa_engine_migration_coverage": "ctx-mig-p1",
        "haa_engine_runtime_health": "ctx-health-p2",
    }
    assert len(calls) == 2
    assert "--page-size" in calls[0]
    assert calls[0][calls[0].index("--page-size") + 1] == "100"
    assert "--page-token" not in calls[0]
    assert "--page-token" in calls[1]
    assert calls[1][calls[1].index("--page-token") + 1] == "tok-page-2"
