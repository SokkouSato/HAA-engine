# HAA-engine

HAA-engine is a Pi-minimal, Agent-friendly, strictly lower-triangular automation core for HAA.
It provides zero-drift strict catalog compilation, content-addressed preview commitments, a crash-safe serialized execution kernel backed by an atomic JSON ledger, freshness-checked state reading, monotonic `haa.inventory.v1` snapshot merging, path-scoped Named Pipe JSON-RPC 2.0 transport, and a permission-gated stdio MCP server.

## Architecture (Strict Lower-Triangular FR-DP)

Every dependency flows strictly downward from outer adapters/CLI into the core engine and pure abstractions, with zero external NuGet dependencies and zero core-to-adapter/tool back-edges.

```text
src/
  Haa.Engine.Abstractions/   Pure DTOs, schemas, interfaces, AOT JSON source-gen (0 deps)
  Haa.Engine/                Core engine: CatalogLoader, StrictOptionCompiler, RunPreviewService,
                             ExecutionLedger, RunCoordinator, AppStateReader, InventoryStore,
                             DeviceService, EngineRuntime (depends ONLY on Abstractions)
  Haa.Engine.Ipc/            4-byte length-prefixed Named Pipe JSON-RPC 2.0 (CurrentUserOnly,
                             HAA_ENGINE_<hash>, pre-allocated next listener, up to 4 MiB frames)
  Haa.Cli/                   `haa` console CLI + `haa serve` + `haa mcp` stdio MCP server
tests/
  Haa.Engine.Tests/          Zero-dependency console test runner
docs/architecture/
  fr_dp_matrix.json          Declarative strict lower-triangular FR-DP matrix
tools/
  check_fr_dp_matrix.py      Pure Python stdlib gate verifying matrix + real .csproj edges
```

## Key Safety Invariants

- **Strict Option Compilation (Zero Silent Drift)**: `StrictOptionCompiler` loads real `assets/interface.json` and `assets/data/task_capabilities.json` (plus optional `stable_id` fields without hard-coded C# stage tables). Unknown task entries, unknown option keys, unknown option case values, invalid input values, and unconsumed/misplaced keys (such as top-level `challenge_goal_value=50`) fail explicitly instead of silently falling back.
- **Content-Addressed Preview Commitment**: `run.preview` returns an immutable `CompiledCommitment` containing a canonical SHA-256 `contentDigest`, resolved pipeline overrides, budget guard (`Global.AutoCombat.Budget`), and explicit warnings. `allowPremium=true` is permanently rejected.
- **Whitelist Execution Policy**: `PreRunScript`, `PostRunScript`, `RunProgram`, and `Shutdown` are stripped by the engine and permanently prohibited on the MCP boundary.
- **Crash-Safe Atomic Ledger**: `ExecutionLedger` atomically persists `DispatchMarked` via flush-to-disk and `File.Replace` before backend invocation. On restart, any `DispatchMarked` or `Running` record transitions to `OUTCOME_UNKNOWN` and is never auto-retried.
- **Two-Stage Stop**: `run.cancel` preserves graceful cancellation (`force=false`) and forced termination (`force=true`).
- **Freshness and Monotonic Inventory**: `AppStateReader` rejects future timestamps in `data/state.json`. `InventoryStore` merges `haa.inventory.v1` snapshots with `eventId` idempotent deduplication and monotonic `observedAtUtc` protection so stale snapshots never overwrite newer facts.
- **Standards-Compliant Stdio MCP Server (`haa mcp`)**:
  - Negotiates protocol versions `2025-11-25`, `2025-06-18`, `2025-03-26`, and `2024-11-05`.
  - Enforces JSON-RPC 2.0 semantics (notification vs `id: null`, `notifications/cancelled`, async non-blocking loop, stderr-only logging).
  - Exposes 9 orthogonal tools with MCP `annotations`, `outputSchema`, and dual `content[0].text` + `structuredContent` + `isError`.
  - 3-tier permission gates (`--read-only` default, `--allow-run`, `--allow-config-write`, plus `--allow-screen` which always blocks account/auth screens). Permanently prohibits `AuthKey`, shell scripts, and shutdown.

## Usage

Verify architecture matrix and `.csproj` references:

```powershell
python tools/check_fr_dp_matrix.py
```

Build and run tests:

```powershell
dotnet build Haa.Engine.sln -c Release
dotnet run --project tests/Haa.Engine.Tests/Haa.Engine.Tests.csproj -c Release --no-build
```

Run Named Pipe host:

```powershell
haa serve --root <workspace-dir> --assets <assets-dir>
```

Run stdio MCP server (attaches to active `haa serve` pipe if listening, or runs standalone headless):

```powershell
haa mcp --root <workspace-dir> --assets <assets-dir> --read-only
haa mcp --root <workspace-dir> --assets <assets-dir> --allow-run --allow-config-write
```
