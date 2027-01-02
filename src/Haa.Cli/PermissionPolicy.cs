using System.Text.Json.Nodes;

namespace Haa.Cli;

/// <summary>
/// 3-tier permission gates for MCP and untrusted clients:
/// - Default (--read-only): read-only tools only
/// - --allow-run: unlocks run.submit and run.cancel
/// - --allow-config-write: unlocks inventory import / state writes
/// - --allow-screen: unlocks device.capture_screen (default OFF; auth screens always blocked)
/// Permanently prohibits AuthKey access, host shell scripts, RunProgram, and Shutdown.
/// </summary>
public sealed record PermissionPolicy(
    bool AllowRun = false,
    bool AllowConfigWrite = false,
    bool AllowScreen = false)
{
    public static readonly PermissionPolicy ReadOnly = new(
        AllowRun: false,
        AllowConfigWrite: false,
        AllowScreen: false);

    /// <summary>
    /// Resolves effective permission gates from CLI arguments.
    /// Explicit --read-only ALWAYS overrides --allow-run, --allow-config-write, and --allow-screen.
    /// </summary>
    public static PermissionPolicy FromCliArgs(IReadOnlyList<string> args)
    {
        var readOnly = HasFlag(args, "--read-only");
        if (readOnly)
            return ReadOnly;

        return new PermissionPolicy(
            AllowRun: HasFlag(args, "--allow-run"),
            AllowConfigWrite: HasFlag(args, "--allow-config-write"),
            AllowScreen: HasFlag(args, "--allow-screen"));
    }

    public static bool HasExplicitReadOnly(IReadOnlyList<string> args)
        => HasFlag(args, "--read-only");

    private static bool HasFlag(IReadOnlyList<string> args, string flag)
        => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static readonly HashSet<string> PermanentlyForbiddenKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "authkey",
        "auth_key",
        "prerunsript",
        "prerunscript",
        "pre_run_script",
        "postrunscript",
        "post_run_script",
        "runprogram",
        "run_program",
        "shutdown"
    };

    public (bool Allowed, string? ErrorCode, string? Message) CheckToolCall(
        string toolName,
        JsonObject? arguments)
    {
        if (toolName.Contains("authkey", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("shell", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("shutdown", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "PERMANENTLY_FORBIDDEN", $"Tool '{toolName}' is permanently prohibited.");
        }

        if (arguments is not null)
        {
            var forbiddenHit = FindForbiddenArgument(arguments);
            if (forbiddenHit is not null)
            {
                return (
                    false,
                    "PERMANENTLY_FORBIDDEN",
                    $"Argument '{forbiddenHit}' is permanently prohibited on the MCP interface (AuthKey, shell scripts, RunProgram, and Shutdown are blocked).");
            }
        }

        return toolName switch
        {
            "haa_catalog_describe" or
            "haa_state_snapshot" or
            "haa_device_discover" or
            "haa_run_preview" or
            "haa_events_read" or
            "haa_inventory_query" or
            "haa_diagnose_inspect" or
            "haa_plan_ap" => (true, null, null),
            "haa_combat_config_read" or
            "haa_combat_config_list" => (true, null, null),

            "haa_device_capture_screen" => AllowScreen
                ? (true, null, null)
                : (false, "PERMISSION_DENIED", "Tool 'haa_device_capture_screen' requires explicit --allow-screen opt-in."),

            "haa_run_submit" or "haa_run_cancel" => AllowRun
                ? (true, null, null)
                : (false, "PERMISSION_DENIED", $"Tool '{toolName}' requires --allow-run permission gate."),

            "haa_inventory_import" => AllowConfigWrite
                ? (true, null, null)
                : (false, "PERMISSION_DENIED", $"Tool '{toolName}' requires --allow-config-write permission gate."),

            "haa_combat_config_write" or "haa_combat_config_delete" => AllowConfigWrite
                ? (true, null, null)
                : (false, "PERMISSION_DENIED", $"Tool '{toolName}' requires --allow-config-write permission gate."),

            _ => (false, "UNKNOWN_TOOL", $"Unknown MCP tool '{toolName}'.")
        };
    }

    private static string? FindForbiddenArgument(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var (key, val) in obj)
            {
                if (PermanentlyForbiddenKeys.Contains(key))
                {
                    if (IsEffectivelyActiveForbiddenValue(val))
                        return key;
                }

                if (string.Equals(key, "allowPremium", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "allow_premium", StringComparison.OrdinalIgnoreCase))
                {
                    if (val is JsonValue jv && jv.TryGetValue<bool>(out var b) && b)
                        return key;
                }

                var nested = FindForbiddenArgument(val);
                if (nested is not null)
                    return nested;
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var nested = FindForbiddenArgument(item);
                if (nested is not null)
                    return nested;
            }
        }
        else if (node is JsonValue strVal && strVal.TryGetValue<string>(out var text))
        {
            if (text.Contains("AuthKey", StringComparison.OrdinalIgnoreCase))
                return "AuthKey";
        }

        return null;
    }

    private static bool IsEffectivelyActiveForbiddenValue(JsonNode? val)
    {
        if (val is null)
            return false;
        if (val is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out var b))
                return b;
            if (jv.TryGetValue<string>(out var s))
                return !string.IsNullOrWhiteSpace(s);
        }
        return true;
    }
}
