# HAA-engine

HAA-engine is a minimal, Agent-friendly, strictly lower-triangular automation core for HAA.
It provides zero-drift strict catalog compilation, content-addressed preview commitments, a crash-safe serialized execution kernel backed by an atomic JSON ledger, freshness-checked state reading, monotonic `haa.inventory.v1` snapshot merging and fine-grained read-only querying, engine diagnostics (`haa doctor`), a pure deterministic AP planner (`Haa.Engine.Planner` / `haa plan ap`), a real MaaFramework / ADB adapter layer, path-scoped Named Pipe JSON-RPC 2.0 transport, a 12-tool permission-gated stdio MCP server, and an operator agent skill (`skills/haa-operator/SKILL.md`).

## Architecture (Strict Lower-Triangular FR-DP)

Every dependency flows strictly downward from outer adapters/tools/CLI into the core engine and pure abstractions, with zero external NuGet `<PackageReference>` dependencies across the entire solution and zero core-to-adapter/tool back-edges.

```text
src/
  Haa.Engine.Abstractions/   Pure DTOs, schemas, interfaces, AOT JSON source-gen (0 deps)
  Haa.Engine/                Core engine: CatalogLoader, StrictOptionCompiler, RunPreviewService,
                             ExecutionLedger, RunCoordinator, AppStateReader, InventoryStore,
                             DeviceService, DiagnosticsService, EngineRuntime (depends ONLY on Abstractions)
  Haa.Engine.Ipc/            4-byte length-prefixed Named Pipe JSON-RPC 2.0 (CurrentUserOnly,
                             HAA_ENGINE_<hash>, pre-allocated next listener, up to 4 MiB frames)
  Haa.Engine.Maa/            Real MaaFramework native P/Invoke adapter, Wave 0 in-process custom
                             handler host (MaaCustomHandlerRegistry + UnmanagedCallersOnly + GCHandle
                             lifecycle + HAA_AGENT_SKIP_HANDLERS coexistence), MaaRuntimeLocator,
                             MaaDiagnosticsProvider, MaaLiveProbeService (read-only probe), Windows
                             Job Object (KILL_ON_JOB_CLOSE) Python Agent lifecycle, budget.v1
                             injection, and AdbDeviceProvider with AUTH_SCREEN_BLOCKED guard
  Haa.Engine.Planner/        Pure deterministic AP regen bounds, 1D knapsack fragmented-AP solver,
                             potion budgeting, material-gap estimator, and RunDraft suggestion
                             (depends ONLY on Abstractions; wired solely into Haa.Cli)
  Haa.Engine.NativeAgent/    17/17 (100% zero-Python cutover) in-process native custom handlers:
                             15 custom actions (Wave 1: Counter, Debug, DungeonFail, InfoShareAction,
                             MissionLogic, ResourceRecord; Wave 2A: GoBack, WeeklyMission, TeamSelect,
                             CloseTeamSelect, QuestSelect; Wave 3: AutoCombat, CombatDrink, Formation,
                             SelectSupport) and 2 custom recognizers (Wave 2B: TraverseMatch,
                             GroupAvatarInfo powered by pure C# AvatarIdentifierV2), structured
                             SupportRuleEngine + rule_bc.v1 SupportRuleVm bytecode evaluator,
                             TinyOcrBridge (haa_ocr_tiny.dll with graceful fallback), and
                             AtomicStateStore (depends ONLY on Abstractions, Engine, Maa)
  Haa.Cli/                   `haa` NativeAOT-ready console CLI (`serve`, `mcp`, `doctor`, `maa-probe`,
                             `plan ap`, `catalog`, `state`, `preview`, `submit`, `cancel`, `events`,
                             `inventory`) and 12-tool stdio MCP server with `--backend dry-run|maa`
                             and `--native-handlers auto|none|<csv>`
tests/
  Haa.Engine.Tests/          Zero-dependency console test runner for core, IPC, Maa, diagnostics, CLI/MCP
  Haa.Engine.Planner.Tests/  Zero-dependency console test runner for Haa.Engine.Planner
  Haa.Engine.NativeAgent.Tests/ Zero-dependency console test runner for Wave 0/1 NativeAgent & rule_bc.v1
  golden/                    Cross-language golden fixtures (support_rules_golden.json) verified in C# & Python
skills/
  haa-operator/SKILL.md      Operator workflow skill covering all 12 MCP tools and safety invariants
docs/architecture/
  fr_dp_matrix.json          Declarative strict lower-triangular FR-DP matrix
tools/
  check_fr_dp_matrix.py      Pure Python stdlib gate verifying matrix + real .csproj edges + core decoupling
  e2e_mcp_smoke.py           Official MCP Python SDK E2E smoke test covering all 12 MCP tools
  live_device_smoke.py       Strictly read-only live verification against MaaFramework DLLs and LDPlayer9/ADB
  push_stitch_context.py     Repeatable Stitch Loop telemetry collector/pusher (migration, AOT/CI, doctor health)
  verify_aot_release.py      NativeAOT single-file size, cold-start, SHA256SUMS, and MCP E2E release gate
```

## Key Safety Invariants

- **Strict Option Compilation (Zero Silent Drift)**: `StrictOptionCompiler` loads real `assets/interface.json` and `assets/data/task_capabilities.json` (plus optional `stable_id` fields without hard-coded C# stage tables). Unknown task entries, unknown option keys, unknown option case values, invalid input values, and unconsumed/misplaced keys (such as top-level `challenge_goal_value=50`) fail explicitly instead of silently falling back.
- **Content-Addressed Preview Commitment**: `run.preview` returns an immutable `CompiledCommitment` containing a canonical SHA-256 `contentDigest`, resolved pipeline overrides, budget guard (`Global.AutoCombat.Budget`), and explicit warnings. `allowPremium=true` is permanently rejected.
- **Whitelist Execution Policy**: `PreRunScript`, `PostRunScript`, `RunProgram`, and `Shutdown` are stripped by the engine and permanently prohibited on the MCP boundary.
- **Crash-Safe Atomic Ledger**: `ExecutionLedger` atomically persists `DispatchMarked` via flush-to-disk and `File.Replace` before backend invocation. On restart, any `DispatchMarked` or `Running` record transitions to `OUTCOME_UNKNOWN` and is never auto-retried.
- **Two-Stage Stop and Job Object Containment**: `run.cancel` preserves graceful cancellation (`force=false`, invoking `MaaTaskerPostStop`) and forced termination (`force=true`, disconnecting AgentClient and terminating the Windows Job Object process tree).
- **Freshness, Monotonic Inventory, and Pure AP Planning**: `AppStateReader` rejects future timestamps in `data/state.json`. `InventoryStore` merges `haa.inventory.v1` snapshots (compatible with `HAA-mitm-reader`) with `eventId` idempotent deduplication, monotonic `observedAtUtc` protection, and fine-grained read-only querying (`haa inventory query` / `haa_inventory_query`). `Haa.Engine.Planner` (`haa plan ap` / `haa_plan_ap`) computes honest unknown-phase AP regen bounds (8 min/AP), optimal fragmented-AP runs, potion budgets (half potion = `ceil(maxAp / 2)`, `allowPremium=false`), material gaps, and ready-to-preview `SuggestedDraft`.
- **Engine Diagnostics (`haa doctor` / `haa_diagnose_inspect`)**: Aggregates install identity, catalog status, `state.json` freshness, inventory summary, execution ledger health (`OUTCOME_UNKNOWN` / failed counts, recent receipts and error events), and optional MaaFramework/ADB runtime readiness via delegate callback without coupling `Haa.Engine` core to `Haa.Engine.Maa`.
- **Real ADB / MaaFramework Adapter (`Haa.Engine.Maa`)**:
  - `MaaRuntimeLocator.ProbeRuntime` safely probes `MaaFramework.dll` via `NativeLibrary.TryLoad`, reads native `MaaVersion()`, checks ADB binary discovery (PATH, running processes, Windows Registry, standard LDPlayer9/MuMu paths, or `--adb`), and reports online device IDs without crashing when DLLs are absent.
  - `AdbDeviceProvider` discovers local ADB/emulator devices (`adb devices -l`) and captures PNG frames via `adb exec-out screencap -p` with strict timeouts, PNG header validation, and focused window/activity `AUTH_SCREEN_BLOCKED` protection (supporting both `dumpsys window displays` and Android 9 `dumpsys window windows`).
  - `MaaExecutionBackend` loads `MaaFramework.dll` / `MaaAgentClient.dll`, wraps the Python Agent child process in a Windows Job Object (`KILL_ON_JOB_CLOSE`), injects `budget.v1`, forwards structured `EngineEvent` stage/log records into the execution ledger, and returns explicit structured error codes (`MAA_RUNTIME_NOT_FOUND`, `ADB_NOT_FOUND`, `DEVICE_OFFLINE`) when run without a live runtime/device.
- **Full 17/17 Zero-Python Native In-Process Agent (`Haa.Engine.Maa` + `Haa.Engine.NativeAgent`)**:
  - `MaaCustomHandlerRegistry` binds in-process `[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]` callbacks to `MaaResourceRegisterCustomAction` / `MaaResourceRegisterCustomRecognition` with tracked `GCHandle` cleanup, while `MaaPipelineHandlerAnalyzer` statically verifies zero-Python cutover across pipeline bundles and dynamic handler dependencies (and still injects `HAA_AGENT_SKIP_HANDLERS=<csv>` whenever partial mode or fallback coexistence is requested).
  - `Haa.Engine.NativeAgent` ships 100% (17/17) native parity: 15 custom actions (`Counter`, `Debug`, `DungeonFail`, `InfoShareAction`, `MissionLogic`, `ResourceRecord`, `GoBack`, `WeeklyMission`, `TeamSelect`, `CloseTeamSelect`, `QuestSelect`, `AutoCombat`, `CombatDrink`, `Formation`, `SelectSupport`) + 2 custom recognizers (`TraverseMatch`, `GroupAvatarInfo`) backed by pure C# SIMD `AvatarIdentifierV2`, structured `SupportRuleEngine`, zero-allocation `SupportRuleVm` (`rule_bc.v1`), `TinyOcrBridge`, and atomic `data/state.json` persistence, cross-verified in C# and Python against `tests/golden/manifest.json`.
  - Controlled via `--native-handlers auto|none|<wave>|<csv>` on `haa serve`, `haa mcp`, `haa doctor`, and `haa submit`, and reported in `haa doctor` / `haa_diagnose_inspect`.
- **Standards-Compliant Stdio MCP Server (`haa mcp`)**:
  - Negotiates protocol versions `2025-11-25`, `2025-06-18`, `2025-03-26`, and `2024-11-05`.
  - Enforces JSON-RPC 2.0 semantics (notification vs `id: null`, `notifications/cancelled`, async non-blocking loop, stderr-only logging).
  - Exposes 12 orthogonal tools (`haa_diagnose_inspect`, `haa_catalog_describe`, `haa_state_snapshot`, `haa_device_discover`, `haa_inventory_query`, `haa_inventory_import`, `haa_plan_ap`, `haa_run_preview`, `haa_run_submit`, `haa_run_cancel`, `haa_events_read`, `haa_device_capture_screen`) with MCP `annotations`, `outputSchema`, and dual `content[0].text` + `structuredContent` + `isError`.
  - 3-tier permission gates (`--read-only` default, `--allow-run`, `--allow-config-write`, plus `--allow-screen` which always blocks account/auth screens). Explicit `--read-only` always overrides any `--allow-*` flag on the same command line. Permanently prohibits `AuthKey`, shell scripts, and shutdown.

## Usage

Verify architecture matrix, `.csproj` references, core decoupling, and zero external NuGet packages:

```powershell
python tools/check_fr_dp_matrix.py
python -m pytest tests/tools/test_fr_dp_matrix.py
```

Build and run unit tests:

```powershell
dotnet build Haa.Engine.sln -c Release -warnaserror
dotnet run --project tests/Haa.Engine.Tests/Haa.Engine.Tests.csproj -c Release --no-build
dotnet run --project tests/Haa.Engine.Planner.Tests/Haa.Engine.Planner.Tests.csproj -c Release --no-build
dotnet run --project tests/Haa.Engine.NativeAgent.Tests/Haa.Engine.NativeAgent.Tests.csproj -c Release --no-build
```

Run diagnostics (`haa doctor`), strictly read-only MaaFramework live probe (`haa maa-probe`, 0 taps), or plan AP allocation (`haa plan ap`):

```powershell
haa doctor --root <workspace-dir> --assets <assets-dir> --backend maa --maa-dir <maa-bin-dir>
haa maa-probe --root <temp-dir> --assets <assets-dir> --maa-dir <maa-bin-dir> --probe-agent
haa plan ap --root <workspace-dir> --assets <assets-dir> --current-ap 90 --max-ap 120 --stage stage.coin.n3:25:CoinN3:Combat.Entry
```

Publish NativeAOT single-file `win-x64` `haa.exe` (automated on GitHub Actions `windows-latest` in `.github/workflows/ci.yml` and `.github/workflows/release.yml`, with `JsonSerializerIsReflectionEnabledByDefault=false`, `InvariantGlobalization=true`, `OptimizationPreference=Size`, and zero IL2xxx/IL3xxx warnings):

```powershell
dotnet publish src/Haa.Cli/Haa.Cli.csproj -c Release -r win-x64 -p:PublishAot=true -warnaserror -o dist/win-x64
python tools/verify_aot_release.py --haa-exe dist/win-x64/haa.exe --max-size-mb 8.0
```

Run Named Pipe host (`--backend dry-run` default for safe offline operation, or `--backend maa` for live MaaFramework/ADB):

```powershell
haa serve --root <workspace-dir> --assets <assets-dir> --backend dry-run
haa serve --root <workspace-dir> --assets <assets-dir> --backend maa --adb <adb.exe> --maa-dir <maa-bin-dir>
```

Run standalone preview + submit (without `haa serve`, compiled commitments persist atomically under `data/execution/previews/` and standalone `haa submit` waits for terminal completion with graceful `Ctrl-C` cancellation; use `--timeout <seconds>` for bounded waiting or `--wait` when attached to `haa serve`):

```powershell
haa preview --root <workspace-dir> --assets <assets-dir> --draft draft.json
haa submit --root <workspace-dir> --assets <assets-dir> --digest <sha256> --key <idempotency-key> --backend dry-run --timeout 120
haa submit --root <workspace-dir> --digest <sha256> --key <idempotency-key> --wait --timeout 120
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

## Stitch Loop Telemetry

`tools/push_stitch_context.py` (pure Python 3.12 stdlib) publishes three sanitized engineering telemetry streams to a bound Stitch Loop workspace (`haa_engine_migration_coverage`, `haa_engine_quality_and_perf`, and `haa_engine_runtime_health`), enforcing fail-closed stripping of local filesystem paths, credentials, `AuthKey` values, and emails before every write. Local Stitch bindings (`.stitch.json`, `.stitch-context-ids.json`, `.stitch/`) are gitignored.

```powershell
stitch enable loop
stitch config set workspace <workspace-id>
python tools/push_stitch_context.py --dry-run --mode upsert
python tools/push_stitch_context.py --mode upsert --haa-exe dist/win-x64/haa.exe --upload-docs
```

Scheduled and manual runs are also automated via `.github/workflows/stitch-telemetry.yml` when `STITCH_API_KEY` is configured as a repository secret.

See [skills/haa-operator/SKILL.md](skills/haa-operator/SKILL.md) for the complete AI agent operator guide.
