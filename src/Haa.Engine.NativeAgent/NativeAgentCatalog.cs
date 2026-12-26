using Haa.Engine.Abstractions;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Rules;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent;

public enum NativeHandlerKind
{
    Action,
    Recognizer
}

public sealed record NativeHandlerDescriptor(
    string Name,
    NativeHandlerKind Kind,
    string Wave);

public sealed class NativeHandlerRegistrationContext(
    string workspaceRoot,
    NativeSessionStore sessionStore,
    AtomicStateStore stateStore,
    ITinyOcrEngine tinyOcrEngine,
    NativeTimeoutGuard timeoutGuard,
    Func<DateTimeOffset>? clock = null,
    Action<string>? log = null,
    AvatarIndexV2? avatarIndex = null,
    string? avatarIndexPath = null,
    TraverseMetadataCatalog? traverseMetadata = null)
{
    private readonly Lazy<AvatarIndexV2?> _lazyAvatarIndex = avatarIndex is not null
        ? new Lazy<AvatarIndexV2?>(avatarIndex)
        : new Lazy<AvatarIndexV2?>(() =>
        {
            var resolved = AvatarIndexV2.ResolveIndexPath(workspaceRoot, avatarIndexPath);
            return resolved is not null ? AvatarIndexV2.TryLoad(resolved, out _) : null;
        });

    private readonly Lazy<TraverseMetadataCatalog> _lazyTraverseMetadata = traverseMetadata is not null
        ? new Lazy<TraverseMetadataCatalog>(traverseMetadata)
        : new Lazy<TraverseMetadataCatalog>(() => TraverseMetadataCatalog.LoadFromWorkspace(workspaceRoot));

    public string WorkspaceRoot { get; } = workspaceRoot;
    public NativeSessionStore SessionStore { get; } = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
    public AtomicStateStore StateStore { get; } = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
    public ITinyOcrEngine TinyOcrEngine { get; } = tinyOcrEngine ?? throw new ArgumentNullException(nameof(tinyOcrEngine));
    public NativeTimeoutGuard TimeoutGuard { get; } = timeoutGuard ?? throw new ArgumentNullException(nameof(timeoutGuard));
    public Func<DateTimeOffset>? Clock { get; } = clock;
    public Action<string>? Log { get; } = log;
    public AvatarIndexV2? GetAvatarIndex() => _lazyAvatarIndex.Value;
    public TraverseMetadataCatalog GetTraverseMetadata() => _lazyTraverseMetadata.Value;
    public BudgetV1Document? GetBudget(string? sessionKey) => SessionStore.GetBudget(sessionKey);
    public string? GetBudgetFilePath(string? sessionKey) => SessionStore.GetBudgetFilePath(sessionKey);
    public ScoreCompileResult CompileScoreFormula(string? expression) => SupportRuleVm.CompileScoreFormula(expression);
    public ScoreEvalResult EvaluateScore(string? expression, in SupportCardStats stats) => SupportRuleVm.EvaluateScore(expression, stats);
    public FilterCompileResult CompileFilterExpression(string? expression) => SupportRuleVm.CompileFilterExpression(expression);
    public (bool IsValid, bool Matched, string Error) EvaluateFilter(string? expression, in SupportCardCandidate candidate)
        => SupportRuleVm.EvaluateFilter(expression, candidate);
}

/// <summary>
/// Static, NativeAOT-safe registration module for a wave of in-process native MaaFramework
/// custom actions and/or custom recognizers.
/// </summary>
public interface INativeHandlerModule
{
    string ModuleId { get; }
    string Wave { get; }
    IReadOnlyList<NativeHandlerDescriptor> Handlers { get; }
    bool TryRegister(string handlerName, MaaCustomHandlerRegistry registry, NativeHandlerRegistrationContext context);
}

public sealed class Wave1NativeHandlerModule : INativeHandlerModule
{
    public const string Id = "wave1";
    public string ModuleId => Id;
    public string Wave => Id;

    public IReadOnlyList<NativeHandlerDescriptor> Handlers { get; } =
    [
        new(CounterAction.HandlerName, NativeHandlerKind.Action, Id),
        new(DebugAction.HandlerName, NativeHandlerKind.Action, Id),
        new(DungeonFailAction.HandlerName, NativeHandlerKind.Action, Id),
        new(InfoShareAction.HandlerName, NativeHandlerKind.Action, Id),
        new(MissionLogicAction.HandlerName, NativeHandlerKind.Action, Id),
        new(ResourceRecordAction.HandlerName, NativeHandlerKind.Action, Id)
    ];

    public bool TryRegister(
        string handlerName,
        MaaCustomHandlerRegistry registry,
        NativeHandlerRegistrationContext context)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(context);

        IMaaCustomAction? action = handlerName switch
        {
            CounterAction.HandlerName => new CounterAction(context.SessionStore),
            DebugAction.HandlerName => new DebugAction(context.StateStore, context.Log),
            DungeonFailAction.HandlerName => new DungeonFailAction(),
            InfoShareAction.HandlerName => new InfoShareAction(context.SessionStore),
            MissionLogicAction.HandlerName => new MissionLogicAction(context.SessionStore, context.TimeoutGuard),
            ResourceRecordAction.HandlerName => new ResourceRecordAction(context.StateStore, context.TinyOcrEngine, context.TimeoutGuard, context.Clock, context.SessionStore),
            _ => null
        };

        if (action is null)
            return false;

        registry.RegisterAction(action);
        return true;
    }
}

/// <summary>
/// Wave-agnostic, reflection-free catalog composing one or more INativeHandlerModule instances
/// for both IMaaCustomAction and IMaaCustomRecognizer handlers.
/// </summary>
public sealed class NativeAgentCatalog
{
    public static NativeAgentCatalog Default { get; } = new([
        new Wave1NativeHandlerModule(),
        new Wave2NativeAgentModule(),
        new Wave2BRecognizerModule(),
        new Wave3NativeAgentModule()
    ]);

    private readonly IReadOnlyList<INativeHandlerModule> _modules;
    private readonly IReadOnlyList<NativeHandlerDescriptor> _allHandlers;
    private readonly IReadOnlyList<string> _allHandlerNames;

    public NativeAgentCatalog(IReadOnlyList<INativeHandlerModule> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _modules = [.. modules];

        var descriptors = new List<NativeHandlerDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            foreach (var descriptor in module.Handlers)
            {
                if (seen.Add(descriptor.Name))
                    descriptors.Add(descriptor);
            }
        }
        descriptors.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        _allHandlers = descriptors;
        _allHandlerNames = [.. descriptors.Select(d => d.Name)];
    }

    public IReadOnlyList<INativeHandlerModule> Modules => _modules;
    public IReadOnlyList<NativeHandlerDescriptor> AllHandlers => _allHandlers;
    public IReadOnlyList<string> AllHandlerNames => _allHandlerNames;

    public (string NormalizedMode, IReadOnlyList<string> SelectedHandlers) ParseNativeHandlersMode(string? rawMode)
    {
        var trimmed = string.IsNullOrWhiteSpace(rawMode) ? "auto" : rawMode.Trim();
        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
            return ("auto", _allHandlerNames);

        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return ("none", []);

        var selected = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var matchedWave = false;
            foreach (var module in _modules)
            {
                if (string.Equals(module.Wave, part, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(module.ModuleId, part, StringComparison.OrdinalIgnoreCase))
                {
                    matchedWave = true;
                    foreach (var descriptor in module.Handlers)
                    {
                        if (seen.Add(descriptor.Name))
                            selected.Add(descriptor.Name);
                    }
                }
            }

            if (matchedWave)
                continue;

            var canonical = _allHandlerNames.FirstOrDefault(n => string.Equals(n, part, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                var knownWaves = _modules.Select(m => m.Wave).Distinct(StringComparer.OrdinalIgnoreCase);
                throw new ArgumentException(
                    $"Unknown native handler or wave '{part}' in --native-handlers. Expected 'auto', 'none', a wave ({string.Join(", ", knownWaves)}), or comma-separated subset of: {string.Join(", ", _allHandlerNames)}.",
                    nameof(rawMode));
            }

            if (seen.Add(canonical))
                selected.Add(canonical);
        }

        if (selected.Count == 0)
            throw new ArgumentException("Invalid empty --native-handlers value. Expected 'auto', 'none', wave name, or handler CSV.", nameof(rawMode));

        selected.Sort(StringComparer.Ordinal);
        return (string.Join(",", selected), selected);
    }

    public int Register(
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
        var ctx = new NativeHandlerRegistrationContext(
            workspaceRoot: workspaceRoot,
            sessionStore: opts.SessionStore ?? new NativeSessionStore(),
            stateStore: opts.StateStore ?? new AtomicStateStore(workspaceRoot),
            tinyOcrEngine: opts.TinyOcrEngine ?? new TinyOcrBridge(workspaceRoot, opts.TinyOcrDirectory),
            timeoutGuard: opts.TimeoutGuard ?? new NativeTimeoutGuard(opts.Clock),
            clock: opts.Clock,
            log: opts.Log,
            avatarIndex: opts.AvatarIndex,
            avatarIndexPath: opts.AvatarIndexPath);

        var count = 0;
        foreach (var name in selected)
        {
            var registered = false;
            foreach (var module in _modules)
            {
                if (module.TryRegister(name, registry, ctx))
                {
                    registered = true;
                    count++;
                    break;
                }
            }
            if (!registered)
                throw new InvalidOperationException($"No INativeHandlerModule registered handler '{name}'.");
        }

        return count;
    }

    public MaaCustomHandlerRegistry CreateRegistry(
        string workspaceRoot,
        string? nativeHandlersMode = "auto",
        NativeAgentOptions? options = null)
    {
        var registry = new MaaCustomHandlerRegistry();
        Register(registry, workspaceRoot, nativeHandlersMode, options);
        return registry;
    }

    public DiagnosticCheck BuildDiagnosticCheck(
        MaaCustomHandlerRegistry registry,
        string requestedMode,
        string workspaceRoot,
        string? tinyOcrDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var names = registry.AllRegisteredNames;
        var actions = registry.RegisteredActionNames;
        var recognizers = registry.RegisteredRecognitionNames;
        var skipEnv = registry.BuildSkipHandlersEnvValue();
        var tinyPaths = TinyOcrBridge.ResolveAssetPaths(workspaceRoot, tinyOcrDirectory);
        var tinyStatus = tinyPaths.Found ? $"available ({tinyPaths.DllPath})" : "fallback (haa_ocr_tiny.dll not found)";

        var activeModules = new SortedSet<string>(StringComparer.Ordinal);
        var nameSet = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            if (module.Handlers.Any(h => nameSet.Contains(h.Name)))
                activeModules.Add(module.ModuleId);
        }
        var modulesCsv = activeModules.Count > 0 ? string.Join(",", activeModules) : "none";
        var actionsCsv = actions.Count > 0 ? string.Join(",", actions) : "none";
        var recognizersCsv = recognizers.Count > 0 ? string.Join(",", recognizers) : "none";

        if (names.Count == 0)
        {
            return new DiagnosticCheck(
                Id: "native_agent.handlers",
                Category: "native_agent",
                Status: "info",
                Message: $"Native in-process handlers disabled (mode={requestedMode}); Python fallback handles all custom handlers.",
                Detail: $"mode={requestedMode}; count=0; actions=none; recognizers=none; modules=none; tiny_ocr={tinyStatus}");
        }

        return new DiagnosticCheck(
            Id: "native_agent.handlers",
            Category: "native_agent",
            Status: "ok",
            Message: $"Registered {names.Count} native handler(s) (mode={requestedMode}; actions={actions.Count}, recognizers={recognizers.Count}, modules={modulesCsv}): {string.Join(", ", names)}.",
            Detail: $"mode={requestedMode}; skip_env={skipEnv}; actions={actionsCsv}; recognizers={recognizersCsv}; modules={modulesCsv}; tiny_ocr={tinyStatus}");
    }
}
