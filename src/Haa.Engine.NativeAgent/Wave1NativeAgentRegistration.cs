using Haa.Engine.Abstractions;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;

namespace Haa.Engine.NativeAgent;

public sealed record NativeAgentOptions(
    NativeSessionStore? SessionStore = null,
    AtomicStateStore? StateStore = null,
    ITinyOcrEngine? TinyOcrEngine = null,
    string? TinyOcrDirectory = null,
    NativeTimeoutGuard? TimeoutGuard = null,
    Func<DateTimeOffset>? Clock = null,
    Action<string>? Log = null);

/// <summary>
/// Central Wave 1 registration entry point wiring all 6 lightweight native handlers into
/// MaaCustomHandlerRegistry and exposing CLI --native-handlers mode parsing and diagnostics.
/// </summary>
public static class Wave1NativeAgentRegistration
{
    public static readonly IReadOnlyList<string> Wave1ActionNames =
    [
        CounterAction.HandlerName,
        DebugAction.HandlerName,
        DungeonFailAction.HandlerName,
        InfoShareAction.HandlerName,
        MissionLogicAction.HandlerName,
        ResourceRecordAction.HandlerName
    ];

    private static readonly HashSet<string> KnownWave1Names =
        new(Wave1ActionNames, StringComparer.Ordinal);

    public static (string NormalizedMode, IReadOnlyList<string> SelectedHandlers) ParseNativeHandlersMode(string? rawMode)
    {
        var trimmed = string.IsNullOrWhiteSpace(rawMode) ? "auto" : rawMode.Trim();
        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
            return ("auto", Wave1ActionNames);

        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return ("none", []);

        var selected = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var canonical = Wave1ActionNames.FirstOrDefault(n => string.Equals(n, part, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                throw new ArgumentException(
                    $"Unknown native handler '{part}' in --native-handlers. Expected 'auto', 'none', or comma-separated subset of: {string.Join(", ", Wave1ActionNames)}.",
                    nameof(rawMode));
            }
            if (seen.Add(canonical))
                selected.Add(canonical);
        }

        if (selected.Count == 0)
            throw new ArgumentException("Invalid empty --native-handlers value. Expected 'auto', 'none', or handler CSV.", nameof(rawMode));

        selected.Sort(StringComparer.Ordinal);
        return (string.Join(",", selected), selected);
    }

    public static int RegisterAll(
        MaaCustomHandlerRegistry registry,
        string workspaceRoot,
        string? nativeHandlersMode = "auto",
        NativeAgentOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var (_, selected) = ParseNativeHandlersMode(nativeHandlersMode);
        if (selected.Count == 0)
            return 0;

        var opts = options ?? new NativeAgentOptions();
        var sessions = opts.SessionStore ?? new NativeSessionStore();
        var stateStore = opts.StateStore ?? new AtomicStateStore(workspaceRoot);
        var timeoutGuard = opts.TimeoutGuard ?? new NativeTimeoutGuard(opts.Clock);
        var tinyOcr = opts.TinyOcrEngine ?? new TinyOcrBridge(workspaceRoot, opts.TinyOcrDirectory);

        var count = 0;
        foreach (var name in selected)
        {
            IMaaCustomAction action = name switch
            {
                CounterAction.HandlerName => new CounterAction(sessions),
                DebugAction.HandlerName => new DebugAction(stateStore, opts.Log),
                DungeonFailAction.HandlerName => new DungeonFailAction(),
                InfoShareAction.HandlerName => new InfoShareAction(sessions),
                MissionLogicAction.HandlerName => new MissionLogicAction(sessions, timeoutGuard),
                ResourceRecordAction.HandlerName => new ResourceRecordAction(stateStore, tinyOcr, timeoutGuard, opts.Clock),
                _ => throw new InvalidOperationException($"Unhandled Wave 1 handler '{name}'.")
            };
            registry.RegisterAction(action);
            count++;
        }

        return count;
    }

    public static MaaCustomHandlerRegistry CreateRegistry(
        string workspaceRoot,
        string? nativeHandlersMode = "auto",
        NativeAgentOptions? options = null)
    {
        var registry = new MaaCustomHandlerRegistry();
        RegisterAll(registry, workspaceRoot, nativeHandlersMode, options);
        return registry;
    }

    public static DiagnosticCheck BuildDiagnosticCheck(
        MaaCustomHandlerRegistry registry,
        string requestedMode,
        string workspaceRoot,
        string? tinyOcrDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var names = registry.AllRegisteredNames;
        var skipEnv = registry.BuildSkipHandlersEnvValue();
        var tinyPaths = TinyOcrBridge.ResolveAssetPaths(workspaceRoot, tinyOcrDirectory);
        var tinyStatus = tinyPaths.Found ? $"available ({tinyPaths.DllPath})" : "fallback (haa_ocr_tiny.dll not found)";

        if (names.Count == 0)
        {
            return new DiagnosticCheck(
                Id: "native_agent.handlers",
                Category: "native_agent",
                Status: "info",
                Message: $"Native in-process handlers disabled (mode={requestedMode}); Python fallback handles all custom actions.",
                Detail: $"mode={requestedMode}; count=0; tiny_ocr={tinyStatus}");
        }

        return new DiagnosticCheck(
            Id: "native_agent.handlers",
            Category: "native_agent",
            Status: "ok",
            Message: $"Registered {names.Count} Wave 1 native handler(s) (mode={requestedMode}): {string.Join(", ", names)}.",
            Detail: $"mode={requestedMode}; skip_env={skipEnv}; tiny_ocr={tinyStatus}");
    }

    public static bool IsKnownWave1Handler(string name) => KnownWave1Names.Contains(name);
}
