"""Pure Python 3.12 stdlib gate for HAA-engine strict lower-triangular FR-DP matrix.

Verifies:
1. Matrix schema validity (schema_version=1, unique snake_case IDs, valid kinds/layers).
2. Strict lower-triangular ordering: every dependency must appear strictly earlier in
   `items` AND belong to a lower-or-equal layer.
3. Zero back-edges from `core` to `adapter` or `tool`, and zero back-edges from `adapter`
   to `tool`.
4. Acyclic dependency graph via Kahn's topological sort.
5. Real `.csproj` enforcement:
   - Every `.csproj` under `src/` is declared in the matrix.
   - Real `<ProjectReference>` edges match the matrix's allowed lower-triangular project graph
     (zero undocumented edges, zero cycles, zero core->adapter/tool edges).
   - Projects with `allow_external_packages: false` contain zero `<PackageReference>` items.
"""

from __future__ import annotations

import argparse
from collections import deque
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET
from typing import Any

SCHEMA_VERSION = 1
VALID_KINDS = frozenset({"core", "adapter", "tool"})
KIND_RANK = {"core": 0, "adapter": 1, "tool": 2}
_ID_RE = re.compile(r"^[a-z][a-z0-9_]*$")


def _norm_rel(path: Path, repo_root: Path) -> str:
    return path.resolve().relative_to(repo_root.resolve()).as_posix()


def load_json_object(path: Path) -> dict[str, Any]:
    if not path.is_file():
        raise ValueError(f"Matrix file not found: {path}")
    data = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError(f"Matrix root must be a JSON object: {path}")
    return data


def find_cycle_nodes(items: dict[str, dict[str, Any]]) -> list[str]:
    adj: dict[str, list[str]] = {
        node: sorted(dep for dep in item["depends_on"] if dep in items)
        for node, item in items.items()
    }
    in_degree: dict[str, int] = {node: 0 for node in items}
    for deps in adj.values():
        for dep in deps:
            in_degree[dep] += 1

    queue = deque(sorted(node for node, deg in in_degree.items() if deg == 0))
    visited: set[str] = set()
    while queue:
        current = queue.popleft()
        visited.add(current)
        for dep in adj[current]:
            in_degree[dep] -= 1
            if in_degree[dep] == 0:
                queue.append(dep)

    remaining = sorted(node for node in items if node not in visited)
    return remaining


def parse_csproj(csproj_path: Path, repo_root: Path) -> tuple[set[str], list[str]]:
    tree = ET.parse(csproj_path)
    root = tree.getroot()
    project_refs: set[str] = set()
    package_refs: list[str] = []

    for elem in root.iter():
        tag = elem.tag.rsplit("}", 1)[-1]
        if tag == "ProjectReference":
            include = elem.attrib.get("Include", "").strip()
            if include:
                resolved = (csproj_path.parent / include.replace("\\", "/")).resolve()
                project_refs.add(_norm_rel(resolved, repo_root))
        elif tag == "PackageReference":
            include = elem.attrib.get("Include", "").strip()
            if include:
                package_refs.append(include)

    return project_refs, package_refs


def validate_matrix(matrix_path: Path, repo_root: Path) -> list[str]:
    errors: list[str] = []
    try:
        data = load_json_object(matrix_path)
    except (OSError, ValueError, json.JSONDecodeError) as exc:
        return [str(exc)]

    if data.get("schema_version") != SCHEMA_VERSION:
        errors.append(
            f"Unsupported schema_version {data.get('schema_version')!r} (expected {SCHEMA_VERSION})"
        )
    if data.get("diagonal", "implicit") != "implicit":
        errors.append(f"Unsupported diagonal mode {data.get('diagonal')!r} (expected 'implicit')")

    layer_order = data.get("layer_order")
    if not isinstance(layer_order, list) or not all(isinstance(x, str) and x for x in layer_order):
        errors.append("'layer_order' must be a non-empty list of layer names")
        return errors
    layer_rank = {name: idx for idx, name in enumerate(layer_order)}

    raw_items = data.get("items")
    if not isinstance(raw_items, list) or not raw_items:
        errors.append("'items' must be a non-empty list")
        return errors

    items: dict[str, dict[str, Any]] = {}
    row_index: dict[str, int] = {}

    for idx, entry in enumerate(raw_items):
        if not isinstance(entry, dict):
            errors.append(f"items[{idx}] must be an object")
            continue
        item_id = entry.get("id")
        if not isinstance(item_id, str) or not _ID_RE.match(item_id):
            errors.append(f"items[{idx}].id invalid: {item_id!r}")
            continue
        if item_id in items:
            errors.append(f"Duplicate item id: {item_id!r}")
            continue

        kind = entry.get("kind")
        if kind not in VALID_KINDS:
            errors.append(f"Item {item_id!r} has invalid kind {kind!r}")

        layer = entry.get("layer")
        if layer not in layer_rank:
            errors.append(f"Item {item_id!r} has unknown layer {layer!r}")

        project = entry.get("project")
        if not isinstance(project, str) or not project.endswith(".csproj"):
            errors.append(f"Item {item_id!r} must declare a valid .csproj path in 'project'")

        deps = entry.get("depends_on")
        if not isinstance(deps, list):
            errors.append(f"Item {item_id!r} must declare 'depends_on' as a list")
            deps = []

        for field in ("fr", "dp"):
            val = entry.get(field)
            if not isinstance(val, str) or not val.strip():
                errors.append(f"Item {item_id!r} must have non-empty {field!r}")

        items[item_id] = {
            "id": item_id,
            "kind": kind,
            "layer": layer,
            "project": project,
            "allow_external_packages": bool(entry.get("allow_external_packages", False)),
            "depends_on": list(deps),
        }
        row_index[item_id] = idx

    if errors:
        return errors

    # Verify strict lower-triangularity, kind monotonicity, and layer monotonicity.
    for item_id, item in items.items():
        seen: set[str] = set()
        for dep in item["depends_on"]:
            if dep == item_id:
                errors.append(f"Self-dependency forbidden on {item_id!r}")
                continue
            if dep in seen:
                errors.append(f"Duplicate dependency {dep!r} on {item_id!r}")
                continue
            seen.add(dep)
            if dep not in items:
                errors.append(f"Item {item_id!r} depends on unknown id {dep!r}")
                continue

            dep_item = items[dep]
            if row_index[dep] >= row_index[item_id]:
                errors.append(
                    f"Strict lower-triangular violation: {item_id!r} (row {row_index[item_id]}) "
                    f"depends on {dep!r} (row {row_index[dep]})"
                )
            if KIND_RANK[dep_item["kind"]] > KIND_RANK[item["kind"]]:
                errors.append(
                    f"Forbidden back-edge: {item['kind']} item {item_id!r} "
                    f"must not depend on {dep_item['kind']} item {dep!r}"
                )
            if layer_rank[dep_item["layer"]] > layer_rank[item["layer"]]:
                errors.append(
                    f"Layer violation: {item_id!r} (layer {item['layer']}) "
                    f"must not depend on {dep!r} (layer {dep_item['layer']})"
                )

    cycle_nodes = find_cycle_nodes(items)
    if cycle_nodes:
        errors.append(f"Dependency cycle detected involving: {', '.join(cycle_nodes)}")

    # Verify real .csproj files under src/ match declared matrix project graph.
    src_dir = repo_root / "src"
    if not src_dir.is_dir():
        errors.append(f"Source directory not found: {src_dir}")
        return errors

    actual_projects = {
        _norm_rel(p, repo_root): p for p in sorted(src_dir.rglob("*.csproj"))
    }
    declared_projects: dict[str, set[str]] = {}
    project_allow_pkg: dict[str, bool] = {}

    for item in items.values():
        proj = item["project"]
        declared_projects.setdefault(proj, set())
        project_allow_pkg[proj] = project_allow_pkg.get(proj, False) or item["allow_external_packages"]
        for dep in item["depends_on"]:
            dep_proj = items[dep]["project"]
            if dep_proj != proj:
                declared_projects[proj].add(dep_proj)

    for proj in sorted(actual_projects):
        if proj not in declared_projects:
            errors.append(f"Undeclared src project missing from FR-DP matrix: {proj}")

    for proj in sorted(declared_projects):
        if proj not in actual_projects:
            errors.append(f"Matrix references missing project file: {proj}")
            continue

        actual_refs, actual_pkgs = parse_csproj(actual_projects[proj], repo_root)
        expected_refs = declared_projects[proj]

        unexpected = sorted(actual_refs - expected_refs)
        missing = sorted(expected_refs - actual_refs)
        if unexpected:
            errors.append(
                f"Project {proj} has undeclared/forbidden ProjectReference(s): {', '.join(unexpected)}"
            )
        if missing:
            errors.append(
                f"Project {proj} is missing declared ProjectReference(s): {', '.join(missing)}"
            )
        if not project_allow_pkg[proj] and actual_pkgs:
            errors.append(
                f"Project {proj} forbids external PackageReference(s), found: {', '.join(actual_pkgs)}"
            )

    # Explicit decoupling check: verify no core project has any direct or transitive
    # .csproj ProjectReference to any adapter or tool project.
    project_max_kind_rank: dict[str, int] = {}
    for item in items.values():
        proj = item["project"]
        rank = KIND_RANK[item["kind"]]
        project_max_kind_rank[proj] = max(project_max_kind_rank.get(proj, -1), rank)

    actual_ref_graph: dict[str, set[str]] = {}
    for proj, csproj_path in actual_projects.items():
        refs, _ = parse_csproj(csproj_path, repo_root)
        actual_ref_graph[proj] = refs

    for proj, rank in sorted(project_max_kind_rank.items()):
        if rank != KIND_RANK["core"]:
            continue
        visited_refs: set[str] = set()
        queue = deque(sorted(actual_ref_graph.get(proj, set())))
        while queue:
            ref = queue.popleft()
            if ref in visited_refs:
                continue
            visited_refs.add(ref)
            ref_rank = project_max_kind_rank.get(ref, -1)
            if ref_rank > KIND_RANK["core"]:
                errors.append(
                    f"Core decoupling violation: core project {proj} references non-core project {ref}"
                )
            for nxt in sorted(actual_ref_graph.get(ref, set())):
                if nxt not in visited_refs:
                    queue.append(nxt)

    # Also verify test projects (if present) contain zero external PackageReference items.
    tests_dir = repo_root / "tests"
    if tests_dir.is_dir():
        for test_proj in sorted(tests_dir.rglob("*.csproj")):
            _, test_pkgs = parse_csproj(test_proj, repo_root)
            if test_pkgs:
                rel = _norm_rel(test_proj, repo_root)
                errors.append(
                    f"Test project {rel} forbids external PackageReference(s), found: {', '.join(test_pkgs)}"
                )

    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Verify HAA-engine strict lower-triangular FR-DP matrix and .csproj references."
    )
    parser.add_argument(
        "matrix_path",
        nargs="?",
        default="docs/architecture/fr_dp_matrix.json",
        help="Path to fr_dp_matrix.json",
    )
    parser.add_argument(
        "--repo-root",
        default=".",
        help="Repository root directory",
    )
    args = parser.parse_args(argv)

    repo_root = Path(args.repo_root).resolve()
    matrix_path = Path(args.matrix_path)
    if not matrix_path.is_absolute():
        matrix_path = (repo_root / matrix_path).resolve()

    errors = validate_matrix(matrix_path, repo_root)
    if errors:
        for err in errors:
            print(f"[FAIL] {err}", file=sys.stderr)
        return 1

    data = load_json_object(matrix_path)
    items = data.get("items", [])
    projects = sorted({item["project"] for item in items})
    print(
        f"[OK] FR-DP matrix valid: {len(items)} items across {len(projects)} src projects "
        f"(strict_lower_triangular=true, acyclic=true, csproj_verified=true)"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
