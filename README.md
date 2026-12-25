# HAA-engine

HAA-engine is a minimal, Agent-friendly, strictly lower-triangular automation core for HAA.
It provides zero-drift strict catalog compilation, content-addressed preview commitments, a crash-safe serialized execution kernel backed by an atomic JSON ledger, freshness-checked state reading, monotonic `haa.inventory.v1` snapshot merging and fine-grained read-only querying, a real MaaFramework / ADB adapter layer, path-scoped Named Pipe JSON-RPC 2.0 transport, and a permission-gated stdio MCP server.

## Architecture (Strict Lower-Triangular FR-DP)

Every dependency flows strictly downward from outer adapters/CLI into the core engine and pure abstractions, with zero external NuGet `<PackageReference>` dependencies across the entire solution and zero core-to-adapter/tool back-edges.

```text
src/
  Haa.Engine.Abstractions/   Pure DTOs, schemas, interfaces, AOT JSON source-gen (0 deps)
  Haa.Engine/                Core engine: CatalogLoader, StrictOptionCompiler, RunPreviewService,
                             ExecutionLedger, RunCoordinator, AppStateReader, InventoryStore,
                             DeviceService, EngineRuntime (depends ONLY on Abstractions)
  Haa.Engine.Ipc/            4-byte length-prefixed Named Pipe JSON-RPC 2.0 (CurrentUserOnly,
                             HAA_ENGINE_<hash>, pre-allocated next listener, up to 4 MiB frames)
  Haa.Engine.Maa/            Real MaaFramework native P/Invoke adapter, Windows Job Object
                             (KILL_ON_JOB_CLOSE) Python Agent lifecycle, budget.v1 injection,
                             and AdbDeviceProvider with focused-window AUTH_SCREEN_BLOCKED guard
  Haa.Cli/                   `haa` console CLI + `haa serve` + `haa mcp` stdio MCP server
                             with `--backend dry-run|maa` selection
tests/
  Haa.Engine.Tests/          Zero-dependency console test runner
docs/architecture/
  fr_dp_matrix.json          Declarative strict lower-triangular FR-DP matrix
tools/
  check_fr_dp_matrix.py      Pure Python stdlib gate verifying matrix + real .csproj edges
  e2e_mcp_smoke.py           Official MCP Python SDK E2E smoke test against live `haa serve` + `haa mcp`
```

## Key Safety Invariants

- **Strict Option Compilation (Zero Silent Drift)**: `StrictOptionCompiler` loads real `assets/interface.json` and `assets/data/task_capabilities.json` (plus optional `stable_id` fields without hard-coded C# stage tables). Unknown task entries, unknown option keys, unknown option case values, invalid input values, and unconsumed/misplaced keys (such as top-level `challenge_goal_value=50`) fail explicitly instead of silently falling back.
- **Content-Addressed Preview Commitment**: `run.preview` returns an immutable `CompiledCommitment` containing a canonical SHA-256 `contentDigest`, resolved pipeline overrides, budget guard (`Global.AutoCombat.Budget`), and explicit warnings. `allowPremium=true` is permanently rejected.
- **Whitelist Execution Policy**: `PreRunScript`, `PostRunScript`, `RunProgram`, and `Shutdown` are stripped by the engine and permanently prohibited on the MCP boundary.
- **Crash-Safe Atomic Ledger**: `ExecutionLedger` atomically persists `DispatchMarked` via flush-to-disk and `File.Replace` before backend invocation. On restart, any `DispatchMarked` or `Running` record transitions to `OUTCOME_UNKNOWN` and is never auto-retried.
- **Two-Stage Stop and Job Object Containment**: `run.cancel` preserves graceful cancellation (`force=false`, invoking `MaaTaskerPostStop`) and forced termination (`force=true`, disconnecting AgentClient and terminating the Windows Job Object process tree).
- **Freshness and Monotonic Inventory**: `AppStateReader` rejects future timestamps in `data/state.json`. `InventoryStore` merges `haa.inventory.v1` snapshots (compatible with `HAA-mitm-reader`) with `eventId` idempotent deduplication, monotonic `observedAtUtc` protection, and fine-grained read-only querying (`haa inventory query` / `haa_inventory_query`).
- **Real ADB / MaaFramework Adapter (`Haa.Engine.Maa`)**:
  - `AdbDeviceProvider` discovers local ADB/emulator devices (`adb devices -l` plus known LDPlayer/MuMu paths) and captures PNG frames via `adb exec-out screencap -p` with strict timeouts and focused window/activity `AUTH_SCREEN_BLOCKED` protection.
  - `MaaExecutionBackend` loads `MaaFramework.dll` / `MaaAgentClient.dll`, wraps the Python Agent child process in a Windows Job Object (`KILL_ON_JOB_CLOSE`), injects `budget.v1`, forwards structured `EngineEvent` stage/log records into the execution ledger, and returns explicit structured error codes (`MAA_RUNTIME_NOT_FOUND`, `ADB_NOT_FOUND`, `DEVICE_OFFLINE`) when run without a live runtime/device.
- **Standards-Compliant Stdio MCP Server (`haa mcp`)**:
  - Negotiates protocol versions `2025-11-25`, `2025-06-18`, `2025-03-26`, and `2024-11-05`.
  - Enforces JSON-RPC 2.0 semantics (notification vs `id: null`, `notifications/cancelled`, async non-blocking loop, stderr-only logging).
  - Exposes 10 orthogonal tools (including read-only `haa_inventory_query`) with MCP `annotations`, `outputSchema`, and dual `content[0].text` + `structuredContent` + `isError`.
  - 3-tier permission gates (`--read-only` default, `--allow-run`, `--allow-config-write`, plus `--allow-screen` which always blocks account/auth screens). Explicit `--read-only` always overrides any `--allow-*` flag on the same command line. Permanently prohibits `AuthKey`, shell scripts, and shutdown.

## Usage

Verify architecture matrix, `.csproj` references, and zero external NuGet packages:

```powershell
python tools/check_fr_dp_matrix.py
python -m pytest tests/tools/test_fr_dp_matrix.py
```

Build and run unit tests:

```powershell
dotnet build Haa.Engine.sln -c Release -warnaserror
dotnet run --project tests/Haa.Engine.Tests/Haa.Engine.Tests.csproj -c Release --no-build
```

Run Named Pipe host (`--backend dry-run` default for safe offline operation, or `--backend maa` for live MaaFramework/ADB):

```powershell
haa serve --root <workspace-dir> --assets <assets-dir> --backend dry-run
haa serve --root <workspace-dir> --assets <assets-dir> --backend maa --adb-path <adb.exe> --maa-dir <maa-bin-dir>
```

Run stdio MCP server (attaches to active `haa serve` pipe if listening, or runs standalone headless):

```powershell
haa mcp --root <workspace-dir> --assets <assets-dir> --read-only
haa mcp --root <workspace-dir> --assets <assets-dir> --allow-run --allow-config-write
```

Query stored inventory (read-only):

```powershell
haa inventory query --root <workspace-dir> --player-space <id> --name-contains Seed --min-quantity 5 --limit 100
```
