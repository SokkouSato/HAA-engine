# HAA-engine

HAA-engine is a lightweight, customizable, Agent-native, strictly lower-triangular automation core for HAA.
It ships as a standalone zero-NuGet NativeAOT single-file binary (`haa.exe` on `win-x64`, `haa` on `linux-x64`) with zero embedded Python runtime dependencies.

## Key Capabilities (`v0.3.0`)

- **Strict Lower-Triangular Architecture**: Zero external NuGet `<PackageReference>` dependencies across all 7 source projects (`docs/architecture/fr_dp_matrix.json`, verified by `tools/check_fr_dp_matrix.py`).
- **Zero-Drift Catalog & Workspace Customization**:
  - `CatalogLoader` + `StrictOptionCompiler` validate `interface.json`, `task_capabilities.json`, and safe workspace overrides (`overrides/*.patch.json`, rejecting command execution, `AuthKey`, and path traversal).
  - `ProfileDraftBridge` + `HaaConfigStore` (`HaaConfig` / `HaaProfile`) compile saved profiles through `RunPreviewService` with SHA-256 `contentDigest` preview commitments and `allowPremium=false` hard-locks.
  - Per-task `TaskDraft` caps (`maxRuns`, `maxSpentAp`) flow end-to-end from `Haa.Engine.Planner` through `RunPreviewService` and `MaaBudgetPayloadBuilder`.
- **Crash-Safe Serialized Execution & Cross-Process Safety**:
  - `WorkspaceFileLock` + exclusive `runner.lease` prevent concurrent multi-process ledger corruption (`ExecutionLedger`, `InventoryStore`, `HaaConfigStore`) with `.bak` atomic recovery and bounded ledger/log pruning (`maa-logs`).
  - `AdbDeviceProvider` enforces `AUTH_SCREEN_BLOCKED` fail-closed guards; `MaaConnectOptionsBuilder`, allowlisted `EmulatorLauncher`, and `AndroidBootReadinessProbe` manage emulator launch and dynamic LDPlayer `extras.ld` PID injection.
- **Zero-Python Native Vision & Phase 4a `HAA32-multi` Multi-Head OCR**:
  - 17 default `"auto"` in-process C-ABI handlers (`Wave 1/2/2B/3`) plus opt-in Wave 4 `HaaTextOcr` (`--native-handlers all|wave4|auto,wave4`).
  - `AvatarIndexV2` 64-byte aligned `.hbin` `MemoryMappedFile` zero-LOH loading (`~5 ms`, ref-counted `ReadLease`) and `PooledBufferLease` (`0 B/frame` steady-state 720p normalization).
  - `HaaTextOcrBridge` (`haa_text.dll` + `multi.bin`) single-pass 5-head C++17 AVX2+FMA+F16C (with opt-in CUDA) OCR covering 4-language UI (`zh`/`tw`/`jp`/`en`) and Housamo-tuned numeric/Japanese recognition, with graceful fallback to legacy TinyOCR (`haa_ocr_tiny.dll`) or pipeline `UtilsOCR`.
  - L1/L2 customization via `LayoutConfigV1` (`layout.v1.json`), `SupportRuleVm` (`rule_bc.v1`), and zero-allocation `StopConditionVm` (`stop_condition.v1`).
- **Agent-Native Transports & Interfaces**:
  - `haa mcp` stdio MCP server (`2025-11-25`, `--compact-schemas`, 12 orthogonal tools, 3-tier permission gates, `taskEntry` scoped catalog expansion, `AgentErrorAdvisor`, `waitTimeoutMs` event long-polling, `--backend dry-run|sim|maa`).
  - `haa rpc-stdio` zero-port line-delimited JSON-RPC 2.0 host for desktop/TUI frontends (`HAA-shell`) and zero-dep inventory ingestion (`HAA-mitm-reader --push-haa`).

## Solution Layout

```text
src/
  Haa.Engine.Abstractions/   Pure DTOs, schemas, interfaces, AOT JSON source-gen (0 deps)
  Haa.Engine/                Catalog, StrictOptionCompiler, RunPreviewService, ExecutionLedger,
                             InventoryStore, HaaConfigStore, ProfileDraftBridge, Diagnostics
  Haa.Engine.Ipc/            4-byte length-prefixed Named Pipe JSON-RPC 2.0 (CurrentUserOnly)
  Haa.Engine.Maa/            MaaFramework P/Invoke, C-ABI registry, ADB guard, EmulatorLauncher
  Haa.Engine.Planner/        Deterministic AP regen, 1D knapsack solver, potion & gap planner
  Haa.Engine.NativeAgent/    17 auto + Wave4 HaaTextOcr native handlers, AvatarIndexV2 mmap,
                             HaaTextOcrBridge, TinyOcrBridge, LayoutConfigV1, Support/Stop VMs
  Haa.Cli/                   NativeAOT `haa` CLI (`serve`, `mcp`, `rpc-stdio`, `doctor`, `maa-probe`,
                             `plan ap`, `catalog`, `state`, `preview`, `submit`, `cancel`, `events`,
                             `inventory`)
```

## Quick Verification & Usage

```powershell
# Architecture matrix, golden parity, and Python tool gates
python tools/check_fr_dp_matrix.py
python tools/verify_replay_gate.py
python -m pytest tests/tools

# Build & run C# test suites (warnings as errors)
dotnet build Haa.Engine.sln -c Release -warnaserror
dotnet run --project tests/Haa.Engine.Tests/Haa.Engine.Tests.csproj -c Release --no-build
dotnet run --project tests/Haa.Engine.Planner.Tests/Haa.Engine.Planner.Tests.csproj -c Release --no-build
dotnet run --project tests/Haa.Engine.NativeAgent.Tests/Haa.Engine.NativeAgent.Tests.csproj -c Release --no-build

# NativeAOT publish & verification
dotnet publish src/Haa.Cli/Haa.Cli.csproj -c Release -r win-x64 -p:PublishAot=true -warnaserror -o dist/win-x64
python tools/verify_aot_release.py --haa-exe dist/win-x64/haa.exe
```

See [skills/haa-operator/SKILL.md](skills/haa-operator/SKILL.md) for the complete AI agent operator guide.
