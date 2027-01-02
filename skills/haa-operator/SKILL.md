---
name: haa-operator
description: Operate HAA-engine safely via CLI, stdio MCP server (`haa mcp`), and stdio JSON-RPC host (`haa rpc-stdio`), including preview-before-submit commitment protocol, per-task AP/run planning, inventory ingestion, and strict safety invariants.
---

# HAA-engine Operator Skill (`v0.3.0`)

Use this skill whenever an AI agent operates `HAA-engine` through its CLI (`haa`), stdio MCP server (`haa mcp`), or zero-port stdio JSON-RPC host (`haa rpc-stdio`) to inspect state, plan AP/farming runs, query or import inventory snapshots, or execute previewed automation runs.

## 1. Connecting and Permission Gates

### Transport & Execution Modes

1. **Daemon + Named Pipe (`haa serve` + `haa mcp` / `haa rpc-stdio`)** - recommended when sharing one serialized execution kernel across UI, MITM exporter, CLI, and MCP clients:
   ```powershell
   haa serve --root <workspace-dir> --assets <assets-dir> --backend maa --adb <adb.exe> --maa-dir <maa-bin-dir>
   ```
   `haa serve` holds the exclusive `runner.lease` and binds a current-user, path-scoped Named Pipe (`HAA_ENGINE_<hash>`, `CurrentUserOnly`). `haa mcp` and `haa rpc-stdio` attach to an active pipe or run standalone; explicit `--pipe <name>` and explicit `--backend` fail closed (`PIPE_UNREACHABLE` / `BACKEND_MISMATCH`) instead of falling back to local `dry-run`, and non-lease hosts reject new `run.submit` intents with `RUNNER_LEASE_UNAVAILABLE` while still serving read-only queries and idempotent replays.

2. **Standalone Headless MCP / Simulation (`haa mcp --standalone`)**:
   ```powershell
   # Compact tools/list schemas save prompt tokens:
   haa mcp --standalone --compact-schemas --root <workspace-dir> --assets <assets-dir> --read-only
   # Deterministic simulation backend (zero device required):
   haa mcp --standalone --backend sim --allow-run --root <workspace-dir> --assets <assets-dir>
   ```

3. **Native Handler Modes (`--native-handlers`)**:
   - `auto` (default): registers the 17 zero-Python core handlers (`Wave 1`, `Wave 2`, `Wave 2B`, `Wave 3`).
   - `all` or `auto,wave4`: also enables the Wave 4 custom recognizer `HaaTextOcr` (`HaaTextOcrBridge` `haa_text.dll` + `multi.bin`).

### Permission Gates (Least Privilege)

| Flag | Effect |
| --- | --- |
| *(default)* or `--read-only` | Read-only tools only. Explicit `--read-only` ALWAYS overrides every `--allow-*` flag on the same command line. |
| `--allow-run` | Unlocks `haa_run_submit` (`run.submit`) and `haa_run_cancel` (`run.cancel`). |
| `--allow-config-write` | Unlocks `haa_inventory_import` (`inventory.import`), `combat_config.write`/`combat_config.delete`, and state/config writes. |
| `--allow-screen` | Unlocks `haa_device_capture_screen` (`device.capture_screen`, still blocks auth screens with `AUTH_SCREEN_BLOCKED`). |

**Permanently Prohibited (cannot be unlocked by any flag):**
- `AuthKey` or account transfer credential access
- `PreRunScript`, `PostRunScript`, `RunProgram`, `Shutdown` (including inside `overrides/*.patch.json` `"action": "Command"` / `"exec"` / `"detach"`)
- `allowPremium=true` (spending premium Transient Stones)

## 2. Exact 12-Tool MCP Surface (`--compact-schemas` supported)

| # | MCP Tool | Gate | CLI / RPC Equivalent | Purpose |
| --- | --- | --- | --- | --- |
| 1 | `haa_diagnose_inspect` | Read-only | `haa doctor` / `diagnose.inspect` | Inspect install hash, catalog load, state freshness, ledger health, and Maa/TinyOCR (`haa32_multi` / `legacy_tiny`) readiness. |
| 2 | `haa_catalog_describe` | Read-only | `haa catalog` / `catalog.describe` | Read task entries, option specs, `defaultCases`, and capabilities (pass `taskEntry` to prune payload to one task closure). |
| 3 | `haa_state_snapshot` | Read-only | `haa state` / `state.snapshot` | Read freshness-checked AP/DP/resources, active run state, recent intents, and inventory summary. |
| 4 | `haa_device_discover` | Read-only | `device.discover` | List online ADB/emulator devices without exposing arbitrary shell commands. |
| 5 | `haa_inventory_query` | Read-only | `haa inventory query` / `inventory.query` | Filter stored `haa.inventory.v1` resources, items, characters, and AR cards. |
| 6 | `haa_inventory_import` | `--allow-config-write` | `haa inventory import` / `inventory.import` | Merge an external `haa.inventory.v1.json` snapshot with `eventId` deduplication and monotonic timestamps. |
| 7 | `haa_plan_ap` | Read-only | `haa plan ap` / `plan.ap` | Compute AP regen bounds, optimal 1D knapsack runs, potion budget, material gaps, and per-stage `suggestedDraft` (`maxRuns`, `maxSpentAp`). |
| 8 | `haa_run_preview` | Read-only | `haa preview` / `run.preview` | Strictly compile a `RunDraft` (with global + per-task `maxRuns`/`maxSpentAp` caps) into a SHA-256 `CompiledCommitment`. |
| 9 | `haa_run_submit` | `--allow-run` | `haa submit` / `run.submit` | Submit a previewed commitment by `previewDigest` and unique `idempotencyKey`. |
| 10 | `haa_run_cancel` | `--allow-run` | `haa cancel` / `run.cancel` | Cancel a pending or active run (`force=false` graceful stop; `force=true` force stop). |
| 11 | `haa_events_read` | Read-only | `haa events` / `events.read` | Read monotonic execution events and `RunReceipt` using `afterSeq` cursor and optional `waitTimeoutMs` long-polling (up to 30000 ms). |
| 12 | `haa_device_capture_screen` | `--allow-screen` | `device.capture_screen` | Capture a single PNG frame for debugging; always rejects account/auth screens (`AUTH_SCREEN_BLOCKED`). |

## 3. Standard Operator Workflow

Follow this exact sequence. Never skip straight to `haa_run_submit`.

1. **Diagnose and Discover**: Call `haa_diagnose_inspect` first (inspect `checks`, `ledger.outcomeUnknownCount`, `native_agent.tiny_ocr`, and `maa.agent_binary`) and `haa_device_discover` when targeting a live emulator/device.
2. **Inspect Catalog, State, and Inventory**: Call `haa_catalog_describe` (use `taskEntry` filter to save tokens) and `haa_inventory_query` before drafting tasks. Never guess option keys or case names.
3. **Plan AP Allocation (`haa_plan_ap`)**: Inspect unknown-phase bounds (`estimatedApMin..Max`, `minutesToFullMin..Max`), `runs`, `potionsUsed` (`allowPremium=false`), `materialGaps`, and `suggestedDraft` (which carries per-task `maxRuns` and `maxSpentAp` caps across multi-stage schedules).
4. **Preview and Inspect (`haa_run_preview`)**: Verify `ok == true`, `contentDigest` (`sha256:...`), `budget.allowPremium == false`, and `warnings`. On error, follow `errorGuidance` (`retryable`, `suggestedTool`, `recoveryHint`).
5. **Idempotent Submit (`haa_run_submit`)**: Requires `--allow-run`. Supply exact `previewDigest` and a unique `idempotencyKey` per approved intent.
6. **Long-Poll Event Loop (`haa_events_read`)**: Pass `waitTimeoutMs` (for example `15000`) with `afterSeq` cursor to wake immediately on new events or terminal `RunReceipt` (`Succeeded`, `Failed`, `Stopped`, `Cancelled`, `OutcomeUnknown`) while honoring `notifications/cancelled`.
7. **Two-Stage Cancellation (`haa_run_cancel`)**: Always try `force: false` before `force: true`.
8. **Gated Screen Capture (`haa_device_capture_screen`)**: Stop immediately if `AUTH_SCREEN_BLOCKED` is returned.

## 4. Non-Negotiable Safety Invariants

1. **Never bypass `Preview`**: Every run submission MUST reference a fresh `CompiledCommitment.contentDigest` from `haa_run_preview`.
2. **Never auto-retry `OUTCOME_UNKNOWN`**: Stop and report to the operator to verify in-game state first.
3. **Never request or handle `AuthKey`**.
4. **Never spend premium currency**: Keep `allowPremium=false` at all times.
5. **Never invoke host shell or shutdown hooks**: Never pass `PreRunScript`, `PostRunScript`, `RunProgram`, or `Shutdown`.
6. **Respect freshness and warnings**: Surface `OBSERVED_AT_IN_FUTURE`, `POTIONS_DISABLED`, `INSUFFICIENT_POTION_STOCK`, and `POLICY_FIELD_STRIPPED` directly.
