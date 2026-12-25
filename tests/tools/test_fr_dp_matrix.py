"""Pytest tests for tools/check_fr_dp_matrix.py enforcing strict lower-triangularity and csproj checks."""

from __future__ import annotations

import json
from pathlib import Path
import sys
import tempfile

REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO_ROOT / "tools"))

import check_fr_dp_matrix as gate  # noqa: E402


def test_real_repo_matrix_passes() -> None:
    errors = gate.validate_matrix(REPO_ROOT / "docs" / "architecture" / "fr_dp_matrix.json", REPO_ROOT)
    assert errors == []


def test_rejects_core_to_adapter_back_edge() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_frdp_") as tmp:
        tmp_path = Path(tmp)
        src = tmp_path / "src"
        (src / "Core").mkdir(parents=True)
        (src / "Adapter").mkdir(parents=True)
        (src / "Core" / "Core.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<ProjectReference Include="../Adapter/Adapter.csproj" />'
            "</ItemGroup></Project>",
            encoding="utf-8",
        )
        (src / "Adapter" / "Adapter.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"></Project>',
            encoding="utf-8",
        )

        matrix = {
            "schema_version": 1,
            "diagonal": "implicit",
            "layer_order": ["core", "adapter"],
            "items": [
                {
                    "id": "core_mod",
                    "kind": "core",
                    "layer": "core",
                    "project": "src/Core/Core.csproj",
                    "allow_external_packages": False,
                    "fr": "FR-1",
                    "dp": "DP-1",
                    "depends_on": ["adapter_mod"],
                },
                {
                    "id": "adapter_mod",
                    "kind": "adapter",
                    "layer": "adapter",
                    "project": "src/Adapter/Adapter.csproj",
                    "allow_external_packages": False,
                    "fr": "FR-2",
                    "dp": "DP-2",
                    "depends_on": [],
                },
            ],
        }
        matrix_path = tmp_path / "matrix.json"
        matrix_path.write_text(json.dumps(matrix), encoding="utf-8")

        errors = gate.validate_matrix(matrix_path, tmp_path)
        assert any("Strict lower-triangular violation" in e for e in errors)
        assert any("Forbidden back-edge" in e for e in errors)


def test_rejects_undeclared_csproj_reference_and_external_package() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_frdp_") as tmp:
        tmp_path = Path(tmp)
        src = tmp_path / "src"
        (src / "Abs").mkdir(parents=True)
        (src / "Core").mkdir(parents=True)
        (src / "Abs" / "Abs.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"></Project>', encoding="utf-8")
        (src / "Core" / "Core.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<ProjectReference Include="../Abs/Abs.csproj" />'
            '<PackageReference Include="Newtonsoft.Json" Version="13.0.3" />'
            "</ItemGroup></Project>",
            encoding="utf-8",
        )

        matrix = {
            "schema_version": 1,
            "diagonal": "implicit",
            "layer_order": ["abstractions", "core"],
            "items": [
                {
                    "id": "abs_mod",
                    "kind": "core",
                    "layer": "abstractions",
                    "project": "src/Abs/Abs.csproj",
                    "allow_external_packages": False,
                    "fr": "FR-1",
                    "dp": "DP-1",
                    "depends_on": [],
                },
                {
                    "id": "core_mod",
                    "kind": "core",
                    "layer": "core",
                    "project": "src/Core/Core.csproj",
                    "allow_external_packages": False,
                    "fr": "FR-2",
                    "dp": "DP-2",
                    "depends_on": [],
                },
            ],
        }
        matrix_path = tmp_path / "matrix.json"
        matrix_path.write_text(json.dumps(matrix), encoding="utf-8")

        errors = gate.validate_matrix(matrix_path, tmp_path)
        assert any("undeclared/forbidden ProjectReference" in e for e in errors)
        assert any("forbids external PackageReference" in e for e in errors)


def test_rejects_external_package_in_test_project() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_frdp_tests_") as tmp:
        tmp_path = Path(tmp)
        (tmp_path / "src" / "Abs").mkdir(parents=True)
        (tmp_path / "tests" / "MyTests").mkdir(parents=True)
        (tmp_path / "src" / "Abs" / "Abs.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"></Project>', encoding="utf-8")
        (tmp_path / "tests" / "MyTests" / "MyTests.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<PackageReference Include="xunit" Version="2.9.0" />'
            "</ItemGroup></Project>",
            encoding="utf-8",
        )
        matrix = {
            "schema_version": 1,
            "diagonal": "implicit",
            "layer_order": ["abstractions"],
            "items": [
                {
                    "id": "abs_mod",
                    "kind": "core",
                    "layer": "abstractions",
                    "project": "src/Abs/Abs.csproj",
                    "allow_external_packages": False,
                    "fr": "FR-1",
                    "dp": "DP-1",
                    "depends_on": [],
                }
            ],
        }
        matrix_path = tmp_path / "matrix.json"
        matrix_path.write_text(json.dumps(matrix), encoding="utf-8")

        errors = gate.validate_matrix(matrix_path, tmp_path)
        assert any("Test project tests/MyTests/MyTests.csproj forbids external PackageReference" in e for e in errors)


def test_core_decoupled_from_planner_and_maa() -> None:
    engine_refs, engine_pkgs = gate.parse_csproj(
        REPO_ROOT / "src" / "Haa.Engine" / "Haa.Engine.csproj", REPO_ROOT
    )
    assert engine_refs == {"src/Haa.Engine.Abstractions/Haa.Engine.Abstractions.csproj"}
    assert engine_pkgs == []
    assert "src/Haa.Engine.Planner/Haa.Engine.Planner.csproj" not in engine_refs
    assert "src/Haa.Engine.Maa/Haa.Engine.Maa.csproj" not in engine_refs
    assert "src/Haa.Engine.NativeAgent/Haa.Engine.NativeAgent.csproj" not in engine_refs

    maa_refs, maa_pkgs = gate.parse_csproj(
        REPO_ROOT / "src" / "Haa.Engine.Maa" / "Haa.Engine.Maa.csproj", REPO_ROOT
    )
    assert "src/Haa.Engine.NativeAgent/Haa.Engine.NativeAgent.csproj" not in maa_refs
    assert maa_pkgs == []

    native_refs, native_pkgs = gate.parse_csproj(
        REPO_ROOT / "src" / "Haa.Engine.NativeAgent" / "Haa.Engine.NativeAgent.csproj", REPO_ROOT
    )
    assert native_refs == {
        "src/Haa.Engine.Abstractions/Haa.Engine.Abstractions.csproj",
        "src/Haa.Engine/Haa.Engine.csproj",
        "src/Haa.Engine.Maa/Haa.Engine.Maa.csproj",
    }
    assert native_pkgs == []

    planner_refs, planner_pkgs = gate.parse_csproj(
        REPO_ROOT / "src" / "Haa.Engine.Planner" / "Haa.Engine.Planner.csproj", REPO_ROOT
    )
    assert planner_refs == {"src/Haa.Engine.Abstractions/Haa.Engine.Abstractions.csproj"}
    assert planner_pkgs == []

    cli_refs, cli_pkgs = gate.parse_csproj(
        REPO_ROOT / "src" / "Haa.Cli" / "Haa.Cli.csproj", REPO_ROOT
    )
    assert "src/Haa.Engine.Planner/Haa.Engine.Planner.csproj" in cli_refs
    assert "src/Haa.Engine.NativeAgent/Haa.Engine.NativeAgent.csproj" in cli_refs
    assert cli_pkgs == []


def test_rejects_core_to_tool_back_edge() -> None:
    with tempfile.TemporaryDirectory(prefix="haa_frdp_tool_") as tmp:
        tmp_path = Path(tmp)
        src = tmp_path / "src"
        (src / "Abs").mkdir(parents=True)
        (src / "Core").mkdir(parents=True)
        (src / "Planner").mkdir(parents=True)
        (src / "Abs" / "Abs.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"></Project>', encoding="utf-8")
        (src / "Planner" / "Planner.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<ProjectReference Include="../Abs/Abs.csproj" />'
            "</ItemGroup></Project>",
            encoding="utf-8",
        )
        (src / "Core" / "Core.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
            '<ProjectReference Include="../Abs/Abs.csproj" />'
            '<ProjectReference Include="../Planner/Planner.csproj" />'
            "</ItemGroup></Project>",
            encoding="utf-8",
        )

        matrix = {
            "schema_version": 1,
            "diagonal": "implicit",
            "layer_order": ["abstractions", "core", "tool"],
            "items": [
                {
                    "id": "abs_mod",
                    "kind": "core",
                    "layer": "abstractions",
                    "project": "src/Abs/Abs.csproj",
                    "allow_external_packages": False,
                    "fr": "FR-1",
                    "dp": "DP-1",
                    "depends_on": [],
                },
                {
                    "id": "core_mod",
                    "kind": "core",
                    "layer": "core",
                    "project": "src/Core/Core.csproj",
                    "allow_external_packages": False,
                    "fr": "FR-2",
                    "dp": "DP-2",
                    "depends_on": ["abs_mod"],
                },
                {
                    "id": "planner_mod",
                    "kind": "tool",
                    "layer": "tool",
                    "project": "src/Planner/Planner.csproj",
                    "allow_external_packages": False,
                    "fr": "FR-3",
                    "dp": "DP-3",
                    "depends_on": ["abs_mod"],
                },
            ],
        }
        matrix_path = tmp_path / "matrix.json"
        matrix_path.write_text(json.dumps(matrix), encoding="utf-8")

        errors = gate.validate_matrix(matrix_path, tmp_path)
        assert any("Core decoupling violation" in e for e in errors)
