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

public sealed class NativeHandlerRegistrationContext
{
    private readonly Lazy<ITinyOcrEngine> _lazyTinyOcr;
    private readonly Lazy<AvatarIndexV2?> _lazyAvatarIndex;
    private readonly Lazy<TraverseMetadataCatalog> _lazyTraverseMetadata;

    public NativeHandlerRegistrationContext(
        string workspaceRoot,
        NativeSessionStore sessionStore,
        AtomicStateStore stateStore,
        ITinyOcrEngine tinyOcrEngine,
        NativeTimeoutGuard timeoutGuard,
        Func<DateTimeOffset>? clock = null,
        Action<string>? log = null,
        AvatarIndexV2? avatarIndex = null,
        string? avatarIndexPath = null,
        TraverseMetadataCatalog? traverseMetadata = null,
        string? assetsDirectory = null)
        : this(
            workspaceRoot,
            sessionStore,
            stateStore,
            tinyOcrFactory: tinyOcrEngine is not null
                ? () => tinyOcrEngine
                : throw new ArgumentNullException(nameof(tinyOcrEngine)),
            timeoutGuard,
            clock,
            log,
            avatarIndex,
            avatarIndexPath,
            traverseMetadata,
            assetsDirectory)
    {
    }

    public NativeHandlerRegistrationContext(
        string workspaceRoot,
        NativeSessionStore sessionStore,
        AtomicStateStore stateStore,
        Func<ITinyOcrEngine> tinyOcrFactory,
        NativeTimeoutGuard timeoutGuard,
        Func<DateTimeOffset>? clock = null,
        Action<string>? log = null,
        AvatarIndexV2? avatarIndex = null,
        string? avatarIndexPath = null,
        TraverseMetadataCatalog? traverseMetadata = null,
        string? assetsDirectory = null,
        Action<AvatarIndexV2?>? onAvatarIndexLoaded = null)
    {
        ArgumentNullException.ThrowIfNull(tinyOcrFactory);
        WorkspaceRoot = workspaceRoot;
        AssetLocator = new NativeAssetLocator(workspaceRoot, assetsDirectory);
        SessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        StateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        TimeoutGuard = timeoutGuard ?? throw new ArgumentNullException(nameof(timeoutGuard));
        Clock = clock;
        Log = log;

        _lazyTinyOcr = new Lazy<ITinyOcrEngine>(() =>
            tinyOcrFactory() ?? throw new InvalidOperationException("TinyOcrEngine factory returned null."));

        _lazyAvatarIndex = avatarIndex is not null
            ? new Lazy<AvatarIndexV2?>(avatarIndex)
            : new Lazy<AvatarIndexV2?>(() =>
            {
                var resolved = AssetLocator.ResolveAvatarIndexPath(avatarIndexPath);
                var loaded = resolved is not null ? AvatarIndexV2.TryLoad(resolved, out _) : null;
                onAvatarIndexLoaded?.Invoke(loaded);
                return loaded;
            });

        _lazyTraverseMetadata = traverseMetadata is not null
            ? new Lazy<TraverseMetadataCatalog>(traverseMetadata)
            : new Lazy<TraverseMetadataCatalog>(() => TraverseMetadataCatalog.LoadFromWorkspace(workspaceRoot, AssetLocator.AssetsDirectory));
    }

    public string WorkspaceRoot { get; }
    public NativeAssetLocator AssetLocator { get; }
    public string? AssetsDirectory => AssetLocator.AssetsDirectory;
    public NativeSessionStore SessionStore { get; }
    public AtomicStateStore StateStore { get; }
    public ITinyOcrEngine TinyOcrEngine => _lazyTinyOcr.Value;
    public ITinyOcrEngine GetTinyOcrEngine() => _lazyTinyOcr.Value;
    public bool IsTinyOcrCreated => _lazyTinyOcr.IsValueCreated;
    public NativeTimeoutGuard TimeoutGuard { get; }
    public Func<DateTimeOffset>? Clock { get; }
    public Action<string>? Log { get; }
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
    bool IncludeInAuto => true;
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
            ResourceRecordAction.HandlerName => new ResourceRecordAction(
                context.StateStore,
                timeoutGuard: context.TimeoutGuard,
                clock: context.Clock,
                sessions: context.SessionStore,
                tinyOcrProvider: context.GetTinyOcrEngine),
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
    public const string EagerLoadAssetsEnvVar = "HAA_DOCTOR_EAGER_LOAD_ASSETS";

    public static bool IsEagerLoadAssetsEnabled()
    {
        var raw = Environment.GetEnvironmentVariable(EagerLoadAssetsEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        return string.Equals(trimmed, "1", StringComparison.Ordinal) ||
               string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase);
    }

    public static NativeAgentCatalog Default { get; } = new([
        new Wave1NativeHandlerModule(),
        new Wave2NativeAgentModule(),
        new Wave2BRecognizerModule(),
        new Wave3NativeAgentModule(),
        new Wave4TextOcrModule()
    ]);

    private readonly IReadOnlyList<INativeHandlerModule> _modules;
    private readonly IReadOnlyList<NativeHandlerDescriptor> _allHandlers;
    private readonly IReadOnlyList<string> _allHandlerNames;
    private readonly IReadOnlyList<string> _autoHandlerNames;

    public NativeAgentCatalog(IReadOnlyList<INativeHandlerModule> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _modules = [.. modules];

        var descriptors = new List<NativeHandlerDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var autoSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            foreach (var descriptor in module.Handlers)
            {
                if (seen.Add(descriptor.Name))
                    descriptors.Add(descriptor);
                if (module.IncludeInAuto)
                    autoSet.Add(descriptor.Name);
            }
        }
        descriptors.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        _allHandlers = descriptors;
        _allHandlerNames = [.. descriptors.Select(d => d.Name)];
        _autoHandlerNames = [.. descriptors.Where(d => autoSet.Contains(d.Name)).Select(d => d.Name)];
    }

    public IReadOnlyList<INativeHandlerModule> Modules => _modules;
    public IReadOnlyList<NativeHandlerDescriptor> AllHandlers => _allHandlers;
    public IReadOnlyList<string> AllHandlerNames => _allHandlerNames;
    public IReadOnlyList<string> AutoHandlerNames => _autoHandlerNames;

    public (string NormalizedMode, IReadOnlyList<string> SelectedHandlers) ParseNativeHandlersMode(string? rawMode)
    {
        var trimmed = string.IsNullOrWhiteSpace(rawMode) ? "auto" : rawMode.Trim();
        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
            return ("auto", _autoHandlerNames);

        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            return ("all", _allHandlerNames);

        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return ("none", []);

        var selected = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, "auto", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var name in _autoHandlerNames)
                {
                    if (seen.Add(name))
                        selected.Add(name);
                }
                continue;
            }

            if (string.Equals(part, "all", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var name in _allHandlerNames)
                {
                    if (seen.Add(name))
                        selected.Add(name);
                }
                continue;
            }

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
                    $"Unknown native handler or wave '{part}' in --native-handlers. Expected 'auto', 'all', 'none', a wave ({string.Join(", ", knownWaves)}), or comma-separated subset of: {string.Join(", ", _allHandlerNames)}.",
                    nameof(rawMode));
            }

            if (seen.Add(canonical))
                selected.Add(canonical);
        }

        if (selected.Count == 0)
            throw new ArgumentException("Invalid empty --native-handlers value. Expected 'auto', 'all', 'none', wave name, or handler CSV.", nameof(rawMode));

        selected.Sort(StringComparer.Ordinal);
        return (string.Join(",", selected), selected);
    }

    public int Register(
        MaaCustomHandlerRegistry registry,
        string workspaceRoot,
        string? nativeHandlersMode = "auto",
        NativeAgentOptions? options = null)
        => Register(registry, workspaceRoot, nativeHandlersMode, options, tinyOcrFactory: null);

    public int Register(
        MaaCustomHandlerRegistry registry,
        string workspaceRoot,
        string? nativeHandlersMode,
        NativeAgentOptions? options,
        Func<ITinyOcrEngine>? tinyOcrFactory)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var (_, selected) = ParseNativeHandlersMode(nativeHandlersMode);
        if (selected.Count == 0)
            return 0;

        var opts = options ?? new NativeAgentOptions();
        var sessionStore = opts.SessionStore ?? new NativeSessionStore();
        var timeoutGuard = opts.TimeoutGuard ?? new NativeTimeoutGuard(opts.Clock);
        sessionStore.AttachTimeoutGuard(timeoutGuard);

        Func<ITinyOcrEngine> effectiveTinyOcrFactory = opts.TinyOcrEngine is not null
            ? () => opts.TinyOcrEngine
            : () =>
            {
                var created = tinyOcrFactory is not null
                    ? tinyOcrFactory()
                    : TinyOcrBridge.CreateBestAvailable(workspaceRoot, opts.TinyOcrDirectory, assetsDirectory: opts.AssetsDirectory);
                opts.Log?.Invoke($"[{(created is IHaaTextOcrEngine ? "HaaTextOCR" : "TinyOCR")}] {created.StatusDetail}");
                try
                {
                    registry.RegisterOwnedResource(created);
                }
                catch
                {
                    try { created.Dispose(); } catch { }
                    throw;
                }
                return created;
            };

        AvatarIndexV2? ownedAvatarIndex = null;
        var ctx = new NativeHandlerRegistrationContext(
            workspaceRoot: workspaceRoot,
            sessionStore: sessionStore,
            stateStore: opts.StateStore ?? new AtomicStateStore(workspaceRoot),
            tinyOcrFactory: effectiveTinyOcrFactory,
            timeoutGuard: timeoutGuard,
            clock: opts.Clock,
            log: opts.Log,
            avatarIndex: opts.AvatarIndex,
            avatarIndexPath: opts.AvatarIndexPath,
            assetsDirectory: opts.AssetsDirectory,
            onAvatarIndexLoaded: idx =>
            {
                if (opts.AvatarIndex is null && idx is not null && ReferenceEquals(ownedAvatarIndex, null))
                {
                    ownedAvatarIndex = idx;
                    try { registry.RegisterOwnedResource(idx); } catch { try { idx.Dispose(); } catch { } }
                }
            });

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
        string? tinyOcrDirectory = null,
        string? assetsDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return BuildDiagnosticChecksCore(
            names: registry.AllRegisteredNames,
            actions: registry.RegisteredActionNames,
            recognizers: registry.RegisteredRecognitionNames,
            skipEnv: registry.BuildSkipHandlersEnvValue(),
            requestedMode: requestedMode,
            workspaceRoot: workspaceRoot,
            tinyOcrDirectory: tinyOcrDirectory,
            assetsDirectory: assetsDirectory).HandlersCheck;
    }

    /// <summary>
    /// Builds both native_agent.handlers and native_agent.tiny_ocr diagnostic checks in a single pass.
    /// </summary>
    public IReadOnlyList<DiagnosticCheck> BuildDiagnosticChecks(
        MaaCustomHandlerRegistry registry,
        string requestedMode,
        string workspaceRoot,
        string? tinyOcrDirectory = null,
        string? assetsDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var (handlersCheck, tinyOcrCheck) = BuildDiagnosticChecksCore(
            names: registry.AllRegisteredNames,
            actions: registry.RegisteredActionNames,
            recognizers: registry.RegisteredRecognitionNames,
            skipEnv: registry.BuildSkipHandlersEnvValue(),
            requestedMode: requestedMode,
            workspaceRoot: workspaceRoot,
            tinyOcrDirectory: tinyOcrDirectory,
            assetsDirectory: assetsDirectory);
        return [handlersCheck, tinyOcrCheck];
    }

    /// <summary>
    /// Metadata-only diagnostic check for dry-run mode that computes identical native_agent.handlers
    /// diagnostics without instantiating any handlers or loading TinyOcrBridge / haa_ocr_tiny.dll.
    /// </summary>
    public DiagnosticCheck BuildDiagnosticCheck(
        string? requestedMode,
        string workspaceRoot,
        string? tinyOcrDirectory = null,
        string? assetsDirectory = null)
    {
        return BuildDiagnosticChecks(requestedMode, workspaceRoot, tinyOcrDirectory, assetsDirectory)[0];
    }

    /// <summary>
    /// Metadata-only diagnostic checks for dry-run mode returning both native_agent.handlers
    /// and native_agent.tiny_ocr without instantiating any handlers.
    /// </summary>
    public IReadOnlyList<DiagnosticCheck> BuildDiagnosticChecks(
        string? requestedMode,
        string workspaceRoot,
        string? tinyOcrDirectory = null,
        string? assetsDirectory = null)
    {
        var (normalizedMode, selected) = ParseNativeHandlersMode(requestedMode);
        var selectedSet = new HashSet<string>(selected, StringComparer.Ordinal);
        var actions = new List<string>();
        var recognizers = new List<string>();
        foreach (var descriptor in _allHandlers)
        {
            if (!selectedSet.Contains(descriptor.Name))
                continue;
            if (descriptor.Kind == NativeHandlerKind.Action)
                actions.Add(descriptor.Name);
            else
                recognizers.Add(descriptor.Name);
        }

        var skipEnv = selected.Count == 0 ? "" : string.Join(",", selected);
        var (handlersCheck, tinyOcrCheck) = BuildDiagnosticChecksCore(
            names: selected,
            actions: actions,
            recognizers: recognizers,
            skipEnv: skipEnv,
            requestedMode: normalizedMode,
            workspaceRoot: workspaceRoot,
            tinyOcrDirectory: tinyOcrDirectory,
            assetsDirectory: assetsDirectory);
        return [handlersCheck, tinyOcrCheck];
    }

    /// <summary>
    /// Builds a dedicated native_agent.tiny_ocr diagnostic check reporting ok when TinyOCR is
    /// available/loaded, warn on Windows when falling back to pipeline OCR (with missing file details),
    /// and info on non-Windows platforms.
    /// </summary>
    public DiagnosticCheck BuildTinyOcrDiagnosticCheck(
        string workspaceRoot,
        string? tinyOcrDirectory = null,
        string? assetsDirectory = null,
        bool? eagerLoadOverride = null,
        bool? isWindowsOverride = null,
        ITinyOcrEngine? eagerTinyOcrOverride = null)
    {
        var locator = new NativeAssetLocator(workspaceRoot, assetsDirectory);
        var tinyPaths = locator.ResolveTinyOcrAssets(tinyOcrDirectory);
        var eagerLoadEnabled = eagerLoadOverride ?? IsEagerLoadAssetsEnabled();
        var isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();

        if (eagerLoadEnabled && eagerTinyOcrOverride is null)
        {
            using var eagerTinyOcr = TinyOcrBridge.CreateBestAvailable(
                workspaceRoot,
                tinyOcrDirectory,
                assetsDirectory: locator.AssetsDirectory);
            var check = BuildTinyOcrDiagnosticCheckCore(
                tinyPaths,
                locator.AssetsDirectory,
                eagerLoadEnabled: true,
                isWindows: isWindows,
                eagerTinyOcr: eagerTinyOcr);
            GC.KeepAlive(eagerTinyOcr);
            return check;
        }

        return BuildTinyOcrDiagnosticCheckCore(
            tinyPaths,
            locator.AssetsDirectory,
            eagerLoadEnabled: eagerLoadEnabled,
            isWindows: isWindows,
            eagerTinyOcr: eagerTinyOcrOverride);
    }

    private static DiagnosticCheck BuildTinyOcrDiagnosticCheckCore(
        TinyOcrAssetPaths tinyPaths,
        string? resolvedAssetsDirectory,
        bool eagerLoadEnabled,
        bool isWindows,
        ITinyOcrEngine? eagerTinyOcr)
    {
        var missingFiles = FindMissingTinyOcrFiles(tinyPaths);
        var missingCsv = missingFiles.Count > 0 ? string.Join(",", missingFiles) : "none";
        var assetsPart = resolvedAssetsDirectory is not null ? $"; assets_dir={resolvedAssetsDirectory}" : "";
        var eagerPart = eagerLoadEnabled ? "; eager_load=true" : "";

        if (!isWindows)
        {
            var nonWinTinyStatus = eagerLoadEnabled && eagerTinyOcr is not null
                ? $"fallback ({eagerTinyOcr.StatusDetail})"
                : tinyPaths.Found
                    ? $"fallback (Windows-only DLL at {tinyPaths.DllPath})"
                    : $"fallback (Windows-only; missing: {missingCsv})";

            return new DiagnosticCheck(
                Id: "native_agent.tiny_ocr",
                Category: "native_agent",
                Status: "info",
                Message: "TinyOCR native acceleration is Windows-only; using pipeline OCR fallback on this platform.",
                Detail: $"tiny_ocr={nonWinTinyStatus}; platform=non-windows; missing_files={missingCsv}{assetsPart}{eagerPart}");
        }

        if (eagerLoadEnabled && eagerTinyOcr is not null)
        {
            if (eagerTinyOcr.IsAvailable)
            {
                return new DiagnosticCheck(
                    Id: "native_agent.tiny_ocr",
                    Category: "native_agent",
                    Status: "ok",
                    Message: "TinyOCR native acceleration loaded and ready.",
                    Detail: $"tiny_ocr=loaded ({eagerTinyOcr.StatusDetail}); missing_files=none{assetsPart}; eager_load=true");
            }

            var eagerWarnMessage = missingFiles.Count > 0
                ? $"TinyOCR unavailable; falling back to pipeline OCR (missing: {missingCsv})."
                : $"TinyOCR failed to load; falling back to pipeline OCR ({eagerTinyOcr.StatusDetail}).";

            return new DiagnosticCheck(
                Id: "native_agent.tiny_ocr",
                Category: "native_agent",
                Status: "warn",
                Message: eagerWarnMessage,
                Detail: $"tiny_ocr=fallback ({eagerTinyOcr.StatusDetail}); missing_files={missingCsv}{assetsPart}; eager_load=true");
        }

        if (tinyPaths.Found)
        {
            var keysPart = tinyPaths.KeysPath ?? "embedded";
            return new DiagnosticCheck(
                Id: "native_agent.tiny_ocr",
                Category: "native_agent",
                Status: "ok",
                Message: "TinyOCR assets resolved and available for native acceleration.",
                Detail: $"tiny_ocr=available ({tinyPaths.DllPath}); weights={tinyPaths.WeightsPath}; keys={keysPart}; variant={tinyPaths.Variant}; missing_files=none{assetsPart}");
        }

        return new DiagnosticCheck(
            Id: "native_agent.tiny_ocr",
            Category: "native_agent",
            Status: "warn",
            Message: $"TinyOCR assets missing ({missingCsv}); falling back to pipeline OCR.",
            Detail: $"tiny_ocr=fallback (missing: {missingCsv}); missing_files={missingCsv}{assetsPart}");
    }

    private static IReadOnlyList<string> FindMissingTinyOcrFiles(TinyOcrAssetPaths tinyPaths)
    {
        if (tinyPaths.Found)
            return [];

        string[] allRequired =
        [
            TinyOcrBridge.DllFileName,
            TinyOcrBridge.WeightsFileName,
            TinyOcrBridge.KeysFileName
        ];

        List<string>? bestMissing = null;
        foreach (var dir in tinyPaths.SearchedDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                continue;

            var hasMultiDll = File.Exists(Path.Combine(dir, HaaTextOcrBridge.DllFileName));
            var hasMultiBin = File.Exists(Path.Combine(dir, HaaTextOcrBridge.ModelFileName));
            var hasLegacyDll = File.Exists(Path.Combine(dir, TinyOcrBridge.DllFileName));
            var hasLegacyWeights = File.Exists(Path.Combine(dir, TinyOcrBridge.WeightsFileName));
            var hasLegacyKeys = File.Exists(Path.Combine(dir, TinyOcrBridge.KeysFileName));
            if (!hasLegacyKeys)
            {
                var parent = Directory.GetParent(dir)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent))
                    hasLegacyKeys = File.Exists(Path.Combine(parent, TinyOcrBridge.KeysFileName));
            }

            if ((hasMultiDll || hasMultiBin) && !(hasLegacyDll || hasLegacyWeights || hasLegacyKeys))
            {
                var multiMissing = new List<string>(2);
                if (!hasMultiDll)
                    multiMissing.Add(HaaTextOcrBridge.DllFileName);
                if (!hasMultiBin)
                    multiMissing.Add(HaaTextOcrBridge.ModelFileName);
                if (bestMissing is null || multiMissing.Count < bestMissing.Count)
                    bestMissing = multiMissing;
                continue;
            }

            var missing = new List<string>(3);
            if (!hasLegacyDll)
                missing.Add(TinyOcrBridge.DllFileName);
            if (!hasLegacyWeights)
                missing.Add(TinyOcrBridge.WeightsFileName);
            if (!hasLegacyKeys)
                missing.Add(TinyOcrBridge.KeysFileName);

            if (bestMissing is null || missing.Count < bestMissing.Count)
                bestMissing = missing;
        }

        return bestMissing is not null ? bestMissing : allRequired;
    }

    private (DiagnosticCheck HandlersCheck, DiagnosticCheck TinyOcrCheck) BuildDiagnosticChecksCore(
        IReadOnlyList<string> names,
        IReadOnlyList<string> actions,
        IReadOnlyList<string> recognizers,
        string skipEnv,
        string requestedMode,
        string workspaceRoot,
        string? tinyOcrDirectory,
        string? assetsDirectory)
    {
        var locator = new NativeAssetLocator(workspaceRoot, assetsDirectory);
        var tinyPaths = locator.ResolveTinyOcrAssets(tinyOcrDirectory);
        var tinyStatus = tinyPaths.Found
            ? $"available ({tinyPaths.DllPath}; variant={tinyPaths.Variant})"
            : "fallback (haa_text.dll / haa_ocr_tiny.dll not found)";

        var avatarIndexPath = locator.ResolveAvatarIndexPath();
        var traverseIndexDir = locator.ResolveTraverseIndexDirectory();
        var traverseImageDir = locator.ResolveTraverseImageDirectory();

        var avatarStatus = avatarIndexPath is not null ? $"available ({avatarIndexPath})" : "missing (avatar_descriptors_v2.npz not found)";
        var traverseMetaStatus = traverseIndexDir is not null ? $"available ({traverseIndexDir})" : "missing (index JSONs not found)";
        var traverseImagesStatus = traverseImageDir is not null ? $"available ({traverseImageDir})" : "missing (image templates dir not found)";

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
        var assetsPart = locator.AssetsDirectory is not null ? $"; assets_dir={locator.AssetsDirectory}" : "";
        var assetDetail = $"tiny_ocr={tinyStatus}; avatar_index={avatarStatus}; traverse_metadata={traverseMetaStatus}; traverse_images={traverseImagesStatus}{assetsPart}";

        if (names.Count == 0)
        {
            var disabledCheck = new DiagnosticCheck(
                Id: "native_agent.handlers",
                Category: "native_agent",
                Status: "info",
                Message: $"Native in-process handlers disabled (mode={requestedMode}); Python fallback handles all custom handlers.",
                Detail: $"mode={requestedMode}; count=0; actions=none; recognizers=none; modules=none; {assetDetail}");
            var disabledTinyCheck = BuildTinyOcrDiagnosticCheckCore(
                tinyPaths,
                locator.AssetsDirectory,
                eagerLoadEnabled: false,
                isWindows: OperatingSystem.IsWindows(),
                eagerTinyOcr: null);
            return (disabledCheck, disabledTinyCheck);
        }

        var eagerLoadEnabled = IsEagerLoadAssetsEnabled();
        var avatarLoadFailed = false;
        DiagnosticCheck tinyOcrCheck;
        if (eagerLoadEnabled)
        {
            string? avatarLoadError = null;
            using var loadedAvatarIndex = avatarIndexPath is not null
                ? AvatarIndexV2.TryLoad(avatarIndexPath, out avatarLoadError)
                : null;
            if (avatarIndexPath is not null)
            {
                if (loadedAvatarIndex is not null)
                {
                    avatarStatus = $"loaded ({avatarIndexPath}; chars={loadedAvatarIndex.CharCount}, ar={loadedAvatarIndex.ArCount}, mmap={loadedAvatarIndex.IsMemoryMapped})";
                }
                else
                {
                    avatarLoadFailed = true;
                    avatarStatus = $"load_failed ({avatarIndexPath}: {avatarLoadError ?? "unknown error"})";
                }
            }

            var loadedTraverseMetadata = TraverseMetadataCatalog.LoadFromWorkspace(workspaceRoot, locator.AssetsDirectory);
            if (traverseIndexDir is not null)
            {
                traverseMetaStatus =
                    $"loaded ({traverseIndexDir}; chars={loadedTraverseMetadata.CharacterPaths.Count}, lowstar={loadedTraverseMetadata.LowstarPaths.Count}, ar={loadedTraverseMetadata.ArPaths.Count})";
            }

            using var eagerTinyOcr = TinyOcrBridge.CreateBestAvailable(
                workspaceRoot,
                tinyOcrDirectory,
                assetsDirectory: locator.AssetsDirectory);
            tinyStatus = eagerTinyOcr.IsAvailable
                ? $"loaded ({eagerTinyOcr.StatusDetail})"
                : $"fallback ({eagerTinyOcr.StatusDetail})";
            tinyOcrCheck = BuildTinyOcrDiagnosticCheckCore(
                tinyPaths,
                locator.AssetsDirectory,
                eagerLoadEnabled: true,
                isWindows: OperatingSystem.IsWindows(),
                eagerTinyOcr: eagerTinyOcr);

            // Keep materialized vision/metadata assets resident alongside TinyOcrBridge
            // so process peak RSS reflects active loaded-asset memory footprint.
            GC.KeepAlive(loadedAvatarIndex);
            GC.KeepAlive(loadedTraverseMetadata);
            GC.KeepAlive(eagerTinyOcr);

            assetDetail =
                $"tiny_ocr={tinyStatus}; avatar_index={avatarStatus}; traverse_metadata={traverseMetaStatus}; traverse_images={traverseImagesStatus}{assetsPart}; eager_load=true";
        }
        else
        {
            tinyOcrCheck = BuildTinyOcrDiagnosticCheckCore(
                tinyPaths,
                locator.AssetsDirectory,
                eagerLoadEnabled: false,
                isWindows: OperatingSystem.IsWindows(),
                eagerTinyOcr: null);
        }

        var missingAssets = new List<string>();
        var needsAvatarIndex =
            nameSet.Contains(GroupAvatarInfoRecognizer.HandlerName) ||
            nameSet.Contains(TraverseMatchRecognizer.HandlerName) ||
            nameSet.Contains(FormationAction.HandlerName) ||
            nameSet.Contains(SelectSupportAction.HandlerName);
        var needsTraverseMeta =
            nameSet.Contains(TraverseMatchRecognizer.HandlerName) ||
            nameSet.Contains(FormationAction.HandlerName) ||
            nameSet.Contains(SelectSupportAction.HandlerName);
        var needsTraverseImages = nameSet.Contains(TraverseMatchRecognizer.HandlerName);

        if (needsAvatarIndex && (avatarIndexPath is null || avatarLoadFailed))
            missingAssets.Add("avatar_index");
        if (needsTraverseMeta && traverseIndexDir is null)
            missingAssets.Add("traverse_metadata");
        if (needsTraverseImages && traverseImageDir is null)
            missingAssets.Add("traverse_images");

        var hasMissingRequired = (!string.IsNullOrWhiteSpace(assetsDirectory) || avatarLoadFailed) && missingAssets.Count > 0;
        var missingCsv = missingAssets.Count > 0 ? string.Join(",", missingAssets) : "none";
        var message = hasMissingRequired
            ? $"Registered {names.Count} native handler(s) (mode={requestedMode}; actions={actions.Count}, recognizers={recognizers.Count}, modules={modulesCsv}) with missing required native assets ({missingCsv}): {string.Join(", ", names)}."
            : $"Registered {names.Count} native handler(s) (mode={requestedMode}; actions={actions.Count}, recognizers={recognizers.Count}, modules={modulesCsv}): {string.Join(", ", names)}.";

        var handlersCheck = new DiagnosticCheck(
            Id: "native_agent.handlers",
            Category: "native_agent",
            Status: hasMissingRequired ? "warn" : "ok",
            Message: message,
            Detail: $"mode={requestedMode}; skip_env={skipEnv}; actions={actionsCsv}; recognizers={recognizersCsv}; modules={modulesCsv}; missing_assets={missingCsv}; {assetDetail}");
        return (handlersCheck, tinyOcrCheck);
    }
}
