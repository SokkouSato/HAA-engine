using System.Text.Json;
using System.Text.Json.Nodes;

namespace Haa.Cli;

public sealed record AgentErrorAdvice(
    bool Retryable,
    string? SuggestedTool,
    string RecoveryHint);

/// <summary>
/// Maps structured engine, compiler, and policy error codes to self-healing
/// agent metadata (retryable, suggestedTool, recoveryHint).
/// </summary>
public static class AgentErrorAdvisor
{
    private static readonly Dictionary<string, AgentErrorAdvice> KnownAdvice = new(StringComparer.Ordinal)
    {
        ["PERMISSION_DENIED"] = new(
            Retryable: false,
            SuggestedTool: null,
            RecoveryHint: "Operation blocked by permission gate. Restart haa with the required opt-in flag (--allow-run, --allow-config-write, or --allow-screen) and omit --read-only."),

        ["PREVIEW_NOT_FOUND"] = new(
            Retryable: true,
            SuggestedTool: "haa_run_preview",
            RecoveryHint: "No compiled preview exists for this previewDigest. Call haa_run_preview with the RunDraft to compile a fresh digest, then resubmit."),

        ["PREVIEW_EXPIRED"] = new(
            Retryable: true,
            SuggestedTool: "haa_run_preview",
            RecoveryHint: "The compiled preview exceeded its TTL. Re-run haa_run_preview to generate a fresh previewDigest, then resubmit."),

        ["COMMITMENT_DIGEST_MISMATCH"] = new(
            Retryable: true,
            SuggestedTool: "haa_run_preview",
            RecoveryHint: "Compiled commitment failed SHA-256 integrity verification. Re-run haa_run_preview to produce a clean commitment and use the new previewDigest."),

        ["MISSING_REQUIRED_OPTION"] = new(
            Retryable: true,
            SuggestedTool: "haa_catalog_describe",
            RecoveryHint: "A required option for this task is missing. Call haa_catalog_describe with taskEntry to inspect required options before re-running haa_run_preview."),

        ["UNKNOWN_TASK_ENTRY"] = new(
            Retryable: true,
            SuggestedTool: "haa_catalog_describe",
            RecoveryHint: "The taskEntry was not found in interface.json. Call haa_catalog_describe to list valid task entry, stableId, and name values."),

        ["UNKNOWN_OPTION_KEY"] = new(
            Retryable: true,
            SuggestedTool: "haa_catalog_describe",
            RecoveryHint: "An option key is not defined for this task in the catalog. Call haa_catalog_describe with taskEntry to inspect valid option names."),

        ["UNKNOWN_OPTION_CASE"] = new(
            Retryable: true,
            SuggestedTool: "haa_catalog_describe",
            RecoveryHint: "The selected option case value is invalid. Call haa_catalog_describe with taskEntry to list valid case name and stableId values."),

        ["UNCONSUMED_OPTION_KEY"] = new(
            Retryable: true,
            SuggestedTool: "haa_catalog_describe",
            RecoveryHint: "An option or input key was misplaced or unreachable in the active branch. Call haa_catalog_describe with taskEntry to verify nested children vs inputs placement."),

        ["OUTCOME_UNKNOWN"] = new(
            Retryable: false,
            SuggestedTool: "haa_state_snapshot",
            RecoveryHint: "Prior run ended with unknown outcome due to host crash or interruption. Do NOT auto-retry blindly; inspect haa_state_snapshot and haa_events_read first."),

        ["AUTH_SCREEN_BLOCKED"] = new(
            Retryable: false,
            SuggestedTool: "haa_device_discover",
            RecoveryHint: "Screen capture is blocked because the device is on an account or authentication screen. Wait until the user navigates away, then re-check with haa_device_discover."),

        ["IDEMPOTENCY_KEY_CONFLICT"] = new(
            Retryable: true,
            SuggestedTool: "haa_state_snapshot",
            RecoveryHint: "This idempotencyKey was already bound to a different previewDigest. Inspect haa_state_snapshot for the prior run or supply a new unique idempotencyKey."),

        ["PERMANENTLY_FORBIDDEN"] = new(
            Retryable: false,
            SuggestedTool: null,
            RecoveryHint: "The requested tool or argument is permanently prohibited by security policy (AuthKey, shell scripts, RunProgram, Shutdown, and allowPremium are blocked)."),

        ["RUNNER_LEASE_UNAVAILABLE"] = new(
            Retryable: false,
            SuggestedTool: "haa_state_snapshot",
            RecoveryHint: "This engine instance does not hold runner.lease because another host owns the workspace. Inspect haa_state_snapshot or attach to the active daemon via --pipe instead of running standalone."),

        ["PIPE_UNREACHABLE"] = new(
            Retryable: true,
            SuggestedTool: null,
            RecoveryHint: "The specified Named Pipe daemon could not be reached. Verify 'haa serve' is running for this workspace and --pipe matches, or omit --pipe / pass --standalone."),

        ["BACKEND_MISMATCH"] = new(
            Retryable: false,
            SuggestedTool: null,
            RecoveryHint: "The running Named Pipe daemon uses a different --backend mode than requested. Restart the daemon with the matching --backend or omit --backend to use the active host."),

        ["PIPE_MODE_UNSUPPORTED"] = new(
            Retryable: false,
            SuggestedTool: null,
            RecoveryHint: "This local workspace operation is not supported while attached to a remote Named Pipe daemon. Re-run with --standalone (or invoke on the host workspace directly).")
    };

    public static AgentErrorAdvice? TryGetAdvice(string? errorCode)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
            return null;

        return KnownAdvice.TryGetValue(errorCode.Trim(), out var advice) ? advice : null;
    }

    public static AgentErrorAdvice GetAdviceOrDefault(string? errorCode)
    {
        return TryGetAdvice(errorCode) ?? new AgentErrorAdvice(
            Retryable: false,
            SuggestedTool: null,
            RecoveryHint: string.IsNullOrWhiteSpace(errorCode)
                ? "Inspect the error message before retrying."
                : $"Inspect errorCode '{errorCode.Trim()}' and message before retrying.");
    }

    public static void Attach(JsonObject target, string? errorCode)
    {
        ArgumentNullException.ThrowIfNull(target);
        var advice = GetAdviceOrDefault(errorCode);
        target["retryable"] = advice.Retryable;
        target["suggestedTool"] = advice.SuggestedTool is null ? null : JsonValue.Create(advice.SuggestedTool);
        target["recoveryHint"] = advice.RecoveryHint;
    }

    public static void EnrichToolErrorPayload(JsonObject payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var errorCode = payload["errorCode"]?.GetValueKind() == JsonValueKind.String
            ? payload["errorCode"]!.GetValue<string>()
            : null;

        if (payload["errors"] is JsonArray errorsArr)
        {
            foreach (var item in errorsArr)
            {
                if (item is not JsonObject errObj)
                    continue;

                var issueCode = errObj["code"]?.GetValueKind() == JsonValueKind.String
                    ? errObj["code"]!.GetValue<string>()
                    : null;

                if (!string.IsNullOrWhiteSpace(issueCode))
                {
                    if (string.IsNullOrWhiteSpace(errorCode))
                        errorCode = issueCode;
                    Attach(errObj, issueCode);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            Attach(payload, errorCode);
        }
    }
}
