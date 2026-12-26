using Haa.Engine.Abstractions;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent;

public sealed record NativeAgentOptions(
    NativeSessionStore? SessionStore = null,
    AtomicStateStore? StateStore = null,
    ITinyOcrEngine? TinyOcrEngine = null,
    string? TinyOcrDirectory = null,
    NativeTimeoutGuard? TimeoutGuard = null,
    Func<DateTimeOffset>? Clock = null,
    Action<string>? Log = null,
    AvatarIndexV2? AvatarIndex = null,
    string? AvatarIndexPath = null,
    string? AssetsDirectory = null);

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
        => NativeAgentCatalog.Default.ParseNativeHandlersMode(rawMode);

    public static int RegisterAll(
        MaaCustomHandlerRegistry registry,
        string workspaceRoot,
        string? nativeHandlersMode = "auto",
        NativeAgentOptions? options = null)
        => NativeAgentCatalog.Default.Register(registry, workspaceRoot, nativeHandlersMode, options);

    public static MaaCustomHandlerRegistry CreateRegistry(
        string workspaceRoot,
        string? nativeHandlersMode = "auto",
        NativeAgentOptions? options = null)
        => NativeAgentCatalog.Default.CreateRegistry(workspaceRoot, nativeHandlersMode, options);

    public static DiagnosticCheck BuildDiagnosticCheck(
        MaaCustomHandlerRegistry registry,
        string requestedMode,
        string workspaceRoot,
        string? tinyOcrDirectory = null,
        string? assetsDirectory = null)
        => NativeAgentCatalog.Default.BuildDiagnosticCheck(registry, requestedMode, workspaceRoot, tinyOcrDirectory, assetsDirectory);

    public static bool IsKnownWave1Handler(string name) => KnownWave1Names.Contains(name);
}
