---
name: haa-operator
description: Operate HAA-engine safely via CLI and stdio MCP server (haa serve, haa mcp, 12-tool workflow, preview-before-submit commitment protocol, AP planning, inventory queries, and strict safety invariants).
---

# HAA-engine Operator Skill

Use this skill whenever an AI agent operates `HAA-engine` through its CLI (`haa`) or stdio MCP server (`haa mcp`) to inspect game state, plan AP/farming runs, query or import inventory snapshots, or execute previewed automation runs.

## 1. Connecting and Permission Gates

### Transport Modes

1. **Daemon + Named Pipe (`haa serve` + `haa mcp`)** - recommended when sharing one serialized execution kernel across CLI and MCP clients:
   ```powershell
   haa serve --root <workspace-dir> --assets <assets-dir> --backend dry-run
   # Live MaaFramework + ADB backend:
   haa serve --root <workspace-dir> --assets <assets-dir> --backend maa --adb-path <adb.exe> --maa-dir <maa-bin-dir>
   ```
   `haa serve` binds a current-user, path-scoped Named Pipe (`HAA_ENGINE_<hash>`, `CurrentUserOnly`). Running `haa mcp --root <workspace-dir> --assets <assets-dir>` automatically attaches to that pipe if listening, or falls back to standalone mode.

2. **Standalone Headless MCP (`haa mcp --standalone`)** - launches an isolated in-process engine without attaching to an existing Named Pipe:
   ```powershell
   haa mcp --standalone --root <workspace-dir> --assets <assets-dir> --read-only
   ```

### Permission Gates (Least Privilege)

| Flag | Effect |
| --- | --- |
| *(default)* or `--read-only` | Read-only tools only. Explicit `--read-only` ALWAYS overrides every `--allow-*` flag on the same command line. |
| `--allow-run` | Unlocks `haa_run_submit` and `haa_run_cancel`. |
| `--allow-config-write` | Unlocks `haa_inventory_import` (and state/config writes). |
| `--allow-screen` | Unlocks `haa_device_capture_screen` (still blocks account/auth screens with `AUTH_SCREEN_BLOCKED`). |

**Permanently Prohibited (cannot be unlocked by any flag):**
- `AuthKey` or account transfer credential access
- `PreRunScript`, `PostRunScript`, `RunProgram`, `Shutdown`
- `allowPremium=true` (spending premium Transient Stones)

## 2. Exact 12-Tool MCP Surface

| # | MCP Tool | Gate | CLI Equivalent | Purpose |
| --- | --- | --- | --- | --- |
| 1 | `haa_diagnose_inspect` | Read-only | `haa doctor` | Inspect install hash, catalog load, state freshness, ledger health, and backend/ADB readiness. |
| 2 | `haa_catalog_describe` | Read-only | `haa catalog` | Read exact task entries, option names, cases, inputs, and capabilities from `interface.json`. |
| 3 | `haa_state_snapshot` | Read-only | `haa state` | Read freshness-checked AP/DP/resources, active run state, recent intents, and inventory summary. |
| 4 | `haa_device_discover` | Read-only | *(via serve/mcp)* | List online ADB/emulator devices without exposing arbitrary shell commands. |
| 5 | `haa_inventory_query` | Read-only | `haa inventory query` | Filter stored `haa.inventory.v1` resources, items, characters, and AR cards. |
| 6 | `haa_inventory_import` | `--allow-config-write` | `haa inventory import` | Merge an external `haa.inventory.v1.json` snapshot with `eventId` deduplication and monotonic timestamps. |
| 7 | `haa_plan_ap` | Read-only | `haa plan ap` | Compute AP regen bounds, optimal 1D knapsack stage runs, potion budget, material gaps, and `suggestedDraft`. |
| 8 | `haa_run_preview` | Read-only | `haa preview` | Strictly compile a `RunDraft` into an immutable `CompiledCommitment` with SHA-256 `contentDigest`. |
| 9 | `haa_run_submit` | `--allow-run` | `haa submit` | Submit a previewed commitment by `previewDigest` and unique `idempotencyKey`. |
| 10 | `haa_run_cancel` | `--allow-run` | `haa cancel` | Cancel a pending or active run (`force=false` graceful stop; `force=true` force stop). |
| 11 | `haa_events_read` | Read-only | `haa events` | Poll monotonic execution events and terminal `RunReceipt` using `afterSeq` cursor pagination. |
| 12 | `haa_device_capture_screen` | `--allow-screen` | *(gated MCP)* | Capture a single PNG frame for troubleshooting; always rejects account/auth screens. |

## 3. Standard Operator Workflow

Follow this exact sequence. Never skip straight to `haa_run_submit`.

1. **Diagnose and Discover**
   - Call `haa_diagnose_inspect` first to verify catalog integrity, `state.json` freshness, ledger status (check for any unresolved `OutcomeUnknown` intent), and MAA/ADB readiness.
   - Call `haa_device_discover` if targeting a live device to confirm the exact `deviceId` is online.

2. **Inspect Catalog, Live State, and Inventory**
   - Call `haa_catalog_describe` (`languageCode`: `zh_cn`, `en_us`, `ja_jp`, or `zh_tw`) to obtain valid `taskEntry`, option keys, and case names. Never guess task entries or option keys; `StrictOptionCompiler` rejects unknown or misplaced keys.
   - Call `haa_state_snapshot` to inspect current AP, timestamps, active run, and `lastEventSeq`.
   - Call `haa_inventory_query` (e.g., `playerSpaceId`, `itemId`, `nameContains`, `minQuantity`, `limit`) to inspect owned materials before farming.

3. **Plan AP Allocation (`haa_plan_ap`)**
   - Provide observed AP, `maxAp`, `observedAtUtc`, candidate stages, optional `materialTargets`, and `allowPotions` (`false` by default).
   - Respect honest unknown regen phase bounds `[estimatedApMin, estimatedApMax]` and `[minutesToFullMin, minutesToFullMax]` (1 AP per 8 minutes; unknown phase delta in `(0, 8]` min).
   - Review `runs`, `totalSpentAp`, `expectedRemainingAp`, `potionsUsed` (half potion = `ceil(maxAp / 2)`, never premium stones), `materialGaps`, `warnings`, and `suggestedDraft`.

4. **Preview and Inspect Commitment (`haa_run_preview`)**
   - Pass the `RunDraft` (from `suggestedDraft` or constructed from catalog specs) to `haa_run_preview`.
   - Inspect the returned `CompiledCommitment`:
     - Verify `ok == true` and `errors` is empty.
     - Inspect `contentDigest` (`sha256:...`), resolved `tasks`, `budget` (`maxSpentAp`, `maxRuns`, potion caps, `allowPremium == false`), `policy` (`scriptsStripped == true`), and any `warnings`.
   - If anything differs from user intent, adjust the `RunDraft` and re-preview.

5. **Idempotent Submit (`haa_run_submit`)**
   - Requires `--allow-run`.
   - Call `haa_run_submit` with:
     - `previewDigest`: exact `commitment.contentDigest` from step 4
     - `idempotencyKey`: a unique, deterministic key per user-approved execution intent (reusing the same key safely replays the existing intent instead of double-running)
     - `caller`: identifying label (for example, `mcp-operator`)

6. **Cursor Event Loop (`haa_events_read`)**
   - Record `intentId` from `haa_run_submit`.
   - Loop `haa_events_read(afterSeq: cursor, limit: 100, intentId: intentId)`:
     - Advance `cursor = result.nextAfterSeq` after every response.
     - Stop when an event reaches a terminal `RunState` (`Succeeded`, `Failed`, `Stopped`, `Cancelled`, or `OutcomeUnknown`) or `latestReceipt` is populated.
   - Report the terminal `RunReceipt` (`terminalState`, `reasonCode`, `message`, `budget`) clearly to the operator.

7. **Two-Stage Cancellation (`haa_run_cancel`)**
   - Requires `--allow-run`.
   - Stage 1 (graceful): call `haa_run_cancel(intentId: intentId, force: false)` first so MAA finishes its current safe checkpoint cleanly (`MaaTaskerPostStop`).
   - Stage 2 (forced): only if graceful cancellation does not settle within a reasonable wait, call `haa_run_cancel(intentId: intentId, force: true)` to disconnect the agent and terminate the Windows Job Object process tree.

8. **Gated Screen Capture (`haa_device_capture_screen`)**
   - Requires explicit `--allow-screen` opt-in.
   - Only use when visual inspection is genuinely required for debugging.
   - If the server returns `AUTH_SCREEN_BLOCKED`, stop immediately and notify the operator; never attempt workarounds around account/auth screens.

## 4. Consuming External `haa.inventory.v1.json` Snapshots

External read-only exporters (such as `HAA-mitm-reader`) export inventory snapshots conforming to `haa.inventory.v1`:
- Required top-level fields: `schemaVersion` (`1`), `eventId`, `capturedAtUtc`, `source`, `playerSpaceId`, `scope` (`full` or `partial`), plus optional `resources`, `items`, `characters`, `arCards`, and `provenance`.
- Import via CLI:
  ```powershell
  haa inventory import --root <workspace-dir> --file <path/to/haa.inventory.v1.json>
  ```
- Or import via MCP tool `haa_inventory_import` (requires `--allow-config-write`).
- Imports are idempotent by `eventId` and protected by monotonic `observedAtUtc` checks (older snapshots never overwrite newer facts).
- After import, query with `haa_inventory_query` or feed owned item counts into `haa_plan_ap`.
- Never ask the user for `AuthKey` or read raw game credential files to obtain inventory data.

## 5. Non-Negotiable Safety Invariants

1. **Never bypass `Preview`**: Every run submission MUST reference a fresh, inspected `CompiledCommitment.contentDigest` from `haa_run_preview`.
2. **Never auto-retry `OUTCOME_UNKNOWN`**: If a crash or restart leaves an intent in `OutcomeUnknown` (`OUTCOME_UNKNOWN`), DO NOT automatically submit a new run with a fresh `idempotencyKey`. Report the receipt and ask the operator to verify in-game AP/item state first.
3. **Never request or handle `AuthKey`**: Never ask for, read, log, or pass `AuthKey` or transfer codes in any tool argument or response.
4. **Never spend premium currency**: Keep `allowPremium=false` at all times; never suggest spending Transient Stones when potion stock is insufficient.
5. **Never invoke host shell or shutdown hooks**: Never pass `PreRunScript`, `PostRunScript`, `RunProgram`, or `Shutdown`.
6. **Respect freshness and warnings**: Surface `OBSERVED_AT_IN_FUTURE`, `POTIONS_DISABLED`, `INSUFFICIENT_POTION_STOCK`, and `POLICY_FIELD_STRIPPED` warnings directly to the operator instead of silently ignoring them.
