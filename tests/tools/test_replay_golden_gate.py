"""Tests for the versioned support_replay.v1, Wave 1 golden fixtures, and capture/replay CI gate."""

from __future__ import annotations

import json
from pathlib import Path
import shutil
import sys
from typing import Any

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
TOOLS_DIR = REPO_ROOT / "tools"
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import capture_golden_fixtures as capture
import verify_replay_gate as gate
import test_support_rules_golden as rules_test


def _copy_golden_and_native_agent(dst: Path) -> None:
    shutil.copytree(REPO_ROOT / "tests" / "golden", dst / "tests" / "golden")
    shutil.copytree(
        REPO_ROOT / "src" / "Haa.Engine.NativeAgent",
        dst / "src" / "Haa.Engine.NativeAgent",
        ignore=shutil.ignore_patterns("bin", "obj"),
    )


def _write_synthetic_legacy_repo(legacy_root: Path) -> None:
    agent_root = legacy_root / "src" / "agent"
    action_dir = agent_root / "custom" / "action"
    reco_dir = agent_root / "custom" / "reco"
    utils_dir = agent_root / "utils"
    action_dir.mkdir(parents=True, exist_ok=True)
    reco_dir.mkdir(parents=True, exist_ok=True)
    utils_dir.mkdir(parents=True, exist_ok=True)

    handlers = {
        "src/agent/custom/action/counter.py": ("custom_action", ["Counter"]),
        "src/agent/custom/action/debug.py": ("custom_action", ["Debug"]),
        "src/agent/custom/action/dungeon_fail.py": ("custom_action", ["DungeonFail"]),
        "src/agent/utils/info_share.py": ("custom_action", ["InfoShareAction"]),
        "src/agent/custom/action/missions_logic.py": ("custom_action", ["MissionLogic"]),
        "src/agent/custom/action/resource_record.py": ("custom_action", ["ResourceRecord"]),
        "src/agent/custom/action/go_back.py": ("custom_action", ["GoBack"]),
        "src/agent/custom/action/weekly_mission.py": ("custom_action", ["WeeklyMission"]),
        "src/agent/custom/action/team_select.py": ("custom_action", ["TeamSelect", "CloseTeamSelect"]),
        "src/agent/custom/action/quest_select.py": ("custom_action", ["QuestSelect"]),
        "src/agent/custom/reco/recutils.py": ("custom_recognition", ["TraverseMatch", "GroupAvatarInfo"]),
    }
    for rel, (decorator_kind, names) in handlers.items():
        body = "".join(
            f'@AgentServer.{decorator_kind}("{name}")\nclass {name}:\n    pass\n\n'
            for name in names
        )
        (legacy_root / rel).write_text(body, encoding="utf-8")

    # Provide a legacy support_rules.py delegating to the reference semantics.
    (utils_dir / "support_rules.py").write_text(
        f"import sys\n"
        f"sys.path.insert(0, {str(TOOLS_DIR)!r})\n"
        f"from verify_replay_gate import ref_eval_score as eval_score_expression\n"
        f"from verify_replay_gate import ref_eval_filter as eval_filter_expression\n",
        encoding="utf-8",
    )


def test_real_repo_replay_and_wave1_gate_passes() -> None:
    ok, summary, errors = gate.run_replay_gate(REPO_ROOT)
    assert ok, f"Replay gate failed: {errors}"
    assert errors == []
    assert summary["registered_handlers"] == [
        "CloseTeamSelect",
        "Counter",
        "Debug",
        "DungeonFail",
        "GoBack",
        "GroupAvatarInfo",
        "InfoShareAction",
        "MissionLogic",
        "QuestSelect",
        "ResourceRecord",
        "TeamSelect",
        "TraverseMatch",
        "WeeklyMission",
    ]


def test_gate_fails_closed_when_registered_handler_missing_from_manifest(tmp_path: Path) -> None:
    _copy_golden_and_native_agent(tmp_path)
    manifest_path = tmp_path / "tests" / "golden" / "manifest.json"
    manifest: dict[str, Any] = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["waves"][0]["handlers"] = [
        h for h in manifest["waves"][0]["handlers"] if h["name"] != "DungeonFail"
    ]
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    ok, _, errors = gate.run_replay_gate(tmp_path)
    assert not ok
    assert any("DungeonFail" in err and "missing from golden manifest" in err for err in errors)


def test_gate_fails_closed_on_fixture_sha256_drift(tmp_path: Path) -> None:
    _copy_golden_and_native_agent(tmp_path)
    replay_path = tmp_path / "tests" / "golden" / "support_replay_v1.json"
    replay_path.write_text(replay_path.read_text(encoding="utf-8") + "\n", encoding="utf-8")

    ok, _, errors = gate.run_replay_gate(tmp_path)
    assert not ok
    assert any("sha256 mismatch" in err for err in errors)


def test_gate_accepts_windows_crlf_line_endings_in_golden_fixtures(tmp_path: Path) -> None:
    _copy_golden_and_native_agent(tmp_path)
    for fixture in (tmp_path / "tests" / "golden").rglob("*.json"):
        raw = fixture.read_bytes().replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
        fixture.write_bytes(raw)

    ok, _, errors = gate.run_replay_gate(tmp_path)
    assert ok, f"Replay gate should tolerate Windows CRLF line endings: {errors}"
    assert errors == []


def test_gate_fails_closed_on_replay_behavior_mismatch(tmp_path: Path) -> None:
    _copy_golden_and_native_agent(tmp_path)
    replay_path = tmp_path / "tests" / "golden" / "support_replay_v1.json"
    data = json.loads(replay_path.read_text(encoding="utf-8"))
    data["episodes"][0]["expected"]["selected_candidate_id"] = "cand_cthugha"
    replay_path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")

    # Refresh manifest hash so we specifically test behavioral drift detection.
    ok_refresh, _, refresh_errors = capture.capture_golden_manifest(
        repo_root=tmp_path,
        manifest_path=tmp_path / "tests" / "golden" / "manifest.json",
        refresh_hashes_only=True,
    )
    assert ok_refresh, refresh_errors

    ok, _, errors = gate.run_replay_gate(tmp_path)
    assert not ok
    assert any("selected_candidate_id" in err for err in errors)


def test_strict_legacy_mode_fails_without_legacy_repo_dir(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("HAA_LEGACY_REPO_DIR", raising=False)
    monkeypatch.setenv("HAA_STRICT_LEGACY", "1")

    ok, _, errors = gate.run_replay_gate(REPO_ROOT, strict_legacy=True)
    assert not ok
    assert any("HAA_STRICT_LEGACY" in err for err in errors)

    with pytest.raises(pytest.fail.Exception):
        rules_test.test_support_rules_golden_matches_legacy_python_or_in_repo_golden()


def test_capture_golden_manifest_against_synthetic_legacy_repo(tmp_path: Path) -> None:
    repo_copy = tmp_path / "haa_engine"
    legacy_copy = tmp_path / "HAA-wt-exp-lite"
    _copy_golden_and_native_agent(repo_copy)
    _write_synthetic_legacy_repo(legacy_copy)

    commit_sha = "1234567890abcdef1234567890abcdef12345678"
    manifest_path = repo_copy / "tests" / "golden" / "manifest.json"
    ok, manifest, errors = capture.capture_golden_manifest(
        repo_root=repo_copy,
        manifest_path=manifest_path,
        legacy_repo_dir=legacy_copy,
        commit_sha_override=commit_sha,
    )
    assert ok, errors
    assert manifest["legacy_repo"]["commit_sha"] == commit_sha
    assert manifest["legacy_repo"]["source"] == "legacy_checkout"
    assert set(manifest["legacy_repo"]["discovered_decorators"]) == {
        "CloseTeamSelect",
        "Counter",
        "Debug",
        "DungeonFail",
        "GoBack",
        "GroupAvatarInfo",
        "InfoShareAction",
        "MissionLogic",
        "QuestSelect",
        "ResourceRecord",
        "TeamSelect",
        "TraverseMatch",
        "WeeklyMission",
    }

    # Strict legacy gate must now pass against the synthetic legacy checkout.
    gate_ok, summary, gate_errors = gate.run_replay_gate(
        repo_root=repo_copy,
        legacy_repo_dir=legacy_copy,
        strict_legacy=True,
    )
    assert gate_ok, gate_errors
    assert summary["legacy_repo_checked"] is True


def test_support_replay_jsonl_detects_selection_drift(tmp_path: Path) -> None:
    _copy_golden_and_native_agent(tmp_path)
    jsonl_path = tmp_path / "tests" / "golden" / "support_replay_dump_v1.jsonl"
    lines = [json.loads(line) for line in jsonl_path.read_text(encoding="utf-8").splitlines() if line.strip()]
    lines[0]["selected"] = lines[0]["candidates"][1]
    jsonl_path.write_text("\n".join(json.dumps(x) for x in lines) + "\n", encoding="utf-8")

    ok_refresh, _, refresh_errors = capture.capture_golden_manifest(
        repo_root=tmp_path,
        manifest_path=tmp_path / "tests" / "golden" / "manifest.json",
        refresh_hashes_only=True,
    )
    assert ok_refresh, refresh_errors

    ok, _, errors = gate.run_replay_gate(tmp_path)
    assert not ok
    assert any("support_replay_jsonl[0]: selected mismatch" in err for err in errors)


def test_discover_handlers_scans_recognizers_and_catalog(tmp_path: Path) -> None:
    native_root = tmp_path / "src" / "Haa.Engine.NativeAgent"
    (native_root / "Actions").mkdir(parents=True)
    (native_root / "Recognizers").mkdir(parents=True)
    (native_root / "Actions" / "MultiAction.cs").write_text(
        'public sealed class FirstAct { public const string HandlerName = "FirstAct"; }\n'
        'public sealed class SecondAct { public const string HandlerName = "SecondAct"; }\n',
        encoding="utf-8",
    )
    (native_root / "Recognizers" / "CustomReco.cs").write_text(
        'public sealed class CustomReco { public const string HandlerName = "TraverseMatch"; }\n',
        encoding="utf-8",
    )
    (native_root / "NativeAgentCatalog.cs").write_text(
        'new NativeHandlerDescriptor("DirectCatalogReco", NativeHandlerKind.Recognizer, "wave2")\n',
        encoding="utf-8",
    )

    discovered = gate.discover_registered_native_handlers(tmp_path)
    assert discovered == {"FirstAct", "SecondAct", "TraverseMatch", "DirectCatalogReco"}


def test_gate_fails_closed_on_wave2a_clicked_boxes_drift(tmp_path: Path) -> None:
    _copy_golden_and_native_agent(tmp_path)
    fixture_path = tmp_path / "tests" / "golden" / "wave2" / "go_back.v1.json"
    data = json.loads(fixture_path.read_text(encoding="utf-8"))
    data["cases"][1]["expected"]["clicked_boxes"] = [[99, 99, 80, 40]]
    fixture_path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")

    ok_refresh, _, refresh_errors = capture.capture_golden_manifest(
        repo_root=tmp_path,
        manifest_path=tmp_path / "tests" / "golden" / "manifest.json",
        refresh_hashes_only=True,
    )
    assert ok_refresh, refresh_errors

    ok, _, errors = gate.run_replay_gate(tmp_path)
    assert not ok
    assert any("wave2/GoBack" in err and "clicked_boxes" in err for err in errors)


def test_gate_fails_closed_on_wave2a_session_and_weekly_missions_drift(tmp_path: Path) -> None:
    _copy_golden_and_native_agent(tmp_path)
    quest_path = tmp_path / "tests" / "golden" / "wave2" / "quest_select.v1.json"
    q_data = json.loads(quest_path.read_text(encoding="utf-8"))
    q_data["cases"][0]["expected"]["session"]["stage_ap_cost"] = 999
    quest_path.write_text(json.dumps(q_data, indent=2) + "\n", encoding="utf-8")

    wm_path = tmp_path / "tests" / "golden" / "wave2" / "weekly_mission.v1.json"
    w_data = json.loads(wm_path.read_text(encoding="utf-8"))
    w_data["cases"][0]["expected"]["weekly_missions"]["完成攻略3次地城"]["current"] = 99
    wm_path.write_text(json.dumps(w_data, indent=2) + "\n", encoding="utf-8")

    ok_refresh, _, refresh_errors = capture.capture_golden_manifest(
        repo_root=tmp_path,
        manifest_path=tmp_path / "tests" / "golden" / "manifest.json",
        refresh_hashes_only=True,
    )
    assert ok_refresh, refresh_errors

    ok, _, errors = gate.run_replay_gate(tmp_path)
    assert not ok
    assert any("wave2/QuestSelect" in err and "session.stage_ap_cost" in err for err in errors)
    assert any("wave2/WeeklyMission" in err and "weekly_missions" in err for err in errors)


def test_gate_fails_closed_on_wave2b_detail_and_box_drift(tmp_path: Path) -> None:
    _copy_golden_and_native_agent(tmp_path)
    tm_path = tmp_path / "tests" / "golden" / "wave2b" / "traverse_match.v1.json"
    tm_data = json.loads(tm_path.read_text(encoding="utf-8"))
    tm_data["cases"][1]["expected"]["detail"]["res_0"]["count"] = 999
    tm_path.write_text(json.dumps(tm_data, indent=2) + "\n", encoding="utf-8")

    gai_path = tmp_path / "tests" / "golden" / "wave2b" / "group_avatar_info.v1.json"
    gai_data = json.loads(gai_path.read_text(encoding="utf-8"))
    gai_data["cases"][0]["expected"]["box"] = [1, 2, 3, 4]
    gai_path.write_text(json.dumps(gai_data, indent=2) + "\n", encoding="utf-8")

    ok_refresh, _, refresh_errors = capture.capture_golden_manifest(
        repo_root=tmp_path,
        manifest_path=tmp_path / "tests" / "golden" / "manifest.json",
        refresh_hashes_only=True,
    )
    assert ok_refresh, refresh_errors

    ok, _, errors = gate.run_replay_gate(tmp_path)
    assert not ok
    assert any("wave2b/TraverseMatch" in err and "detail.res_0.count" in err for err in errors)
    assert any("wave2b/GroupAvatarInfo" in err and "box expected" in err for err in errors)


def test_gate_fails_closed_on_unregistered_wave2_handler() -> None:
    act_errors = gate._verify_wave2_action_fixture("UnregisteredWave2Action", {"cases": []})
    assert any("no registered Python reference model" in err for err in act_errors)

    reco_errors = gate._verify_wave2b_recognizer_fixture("UnregisteredWave2BReco", {"cases": []})
    assert any("no registered Python reference model" in err for err in reco_errors)


def test_wave2b_recognizers_do_not_default_missing_name_or_id() -> None:
    env = gate.RefWave2BEnv(
        recognition_responses=[
            gate.RefScriptedRecognitionEntry(
                entry="TraverseMatch",
                hit=True,
                box=[490, 120, 96, 96],
                raw_detail_json='{"best":{"box":[490,120,96,96],"detail":{"path":"character/kyouma/02/default/icon.png"}}}',
            )
        ]
    )
    for param in ('{"AR":{"name":"ar_7th"}}', '{"name":"kyouma"}', "invalid-json"):
        matched, _, _ = gate._dispatch_ref_wave2b_recognizer("GroupAvatarInfo", env, param)
        assert matched is False

    tm_matched, _, _ = gate._dispatch_ref_wave2b_recognizer("TraverseMatch", gate.RefWave2BEnv(), "{}")
    assert tm_matched is False


def test_cli_summary_reports_wave2a_and_wave2b_verification(capsys: pytest.CaptureFixture[str]) -> None:
    rc = gate.main(["--repo-root", str(REPO_ROOT)])
    assert rc == 0
    out = capsys.readouterr().out
    assert "wave1 + wave2a + wave2b verified" in out

