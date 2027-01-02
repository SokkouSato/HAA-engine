using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Top-level facade combining catalog, preview compiler, execution coordinator,
/// state reader, inventory store, and device service for a single workspace root.
/// </summary>
public sealed class EngineRuntime : IAsyncDisposable
{
    private readonly Lazy<InventoryStore> _inventory;
    private readonly Lazy<HaaConfigStore> _configStore;
    private readonly Lazy<ProfileDraftBridge> _profileBridge;

    public string RootDirectory { get; }
    public string AssetsDirectory { get; }
    public string InstallHash { get; }
    public string BackendMode { get; }

    public CatalogLoader CatalogLoader { get; }
    public RunPreviewService PreviewService { get; }
    public ExecutionLedger Ledger { get; }
    public RunCoordinator Coordinator { get; }
    public AppStateReader StateReader { get; }
    public InventoryStore Inventory => _inventory.Value;
    public IDeviceProvider Devices { get; }
    public DiagnosticsService Diagnostics { get; }
    public HaaConfigStore ConfigStore => _configStore.Value;
    public ProfileDraftBridge ProfileBridge => _profileBridge.Value;

    public EngineRuntime(
        string rootDirectory,
        string? assetsDirectory = null,
        IExecutionBackend? backend = null,
        IDeviceProvider? deviceProvider = null,
        Func<CancellationToken, Task<IReadOnlyList<DiagnosticCheck>>>? diagnosticProbeAsync = null,
        bool enableExecutionHost = true,
        ITaskDraftProjectionHook? taskProjectionHook = null,
        string backendMode = "dry-run")
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(RootDirectory);

        AssetsDirectory = string.IsNullOrWhiteSpace(assetsDirectory)
            ? ResolveDefaultAssetsDirectory(RootDirectory)
            : Path.GetFullPath(assetsDirectory);

        InstallHash = PathHashing.ComputeInstallPathHash(RootDirectory);
        BackendMode = string.IsNullOrWhiteSpace(backendMode) ? "dry-run" : backendMode.Trim().ToLowerInvariant();
        CatalogLoader = new CatalogLoader(RootDirectory);
        PreviewService = new RunPreviewService(
            CatalogLoader,
            AssetsDirectory,
            taskProjectionHook: taskProjectionHook);
        Ledger = new ExecutionLedger(RootDirectory, recoverOnStartup: enableExecutionHost);
        Coordinator = new RunCoordinator(RootDirectory, PreviewService, Ledger, backend);
        StateReader = new AppStateReader();
        _inventory = new Lazy<InventoryStore>(() => new InventoryStore(RootDirectory));
        Devices = deviceProvider ?? new DeviceService();
        Diagnostics = new DiagnosticsService(
            RootDirectory,
            AssetsDirectory,
            CatalogLoader,
            StateReader,
            () => Inventory,
            Ledger,
            Devices,
            diagnosticProbeAsync);
        _configStore = new Lazy<HaaConfigStore>(() => new HaaConfigStore(RootDirectory));
        _profileBridge = new Lazy<ProfileDraftBridge>(() => new ProfileDraftBridge(ConfigStore, PreviewService));
    }

    public Task<DiagnosticReport> InspectDiagnosticsAsync(
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
        => Diagnostics.InspectAsync(nowUtc, cancellationToken);

    public CatalogDescribeResult DescribeCatalog(string languageCode = "zh_cn")
    {
        var doc = CatalogLoader.Load(AssetsDirectory, languageCode, workspaceRoot: RootDirectory);
        return CatalogLoader.Describe(doc);
    }

    public EngineStateSnapshot GetStateSnapshot(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var appState = StateReader.ReadAppState(RootDirectory, nowUtc: now);
        var active = Ledger.GetActiveIntent();
        var recent = Ledger.GetRecentIntents(20);
        var invSummary = Inventory.GetSummary();

        return new EngineStateSnapshot(
            InstallHash: InstallHash,
            ObservedAtUtc: now,
            AppState: appState,
            ActiveIntentId: active?.IntentId,
            ActiveState: active?.State,
            RecentIntents: recent,
            LastEventSeq: Ledger.LastEventSeq,
            Inventory: invSummary);
    }

    public static string ResolveDefaultAssetsDirectory(string rootDirectory)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var assetsDir = Path.Combine(fullRoot, "assets");
        if (File.Exists(Path.Combine(assetsDir, "interface.json")))
            return assetsDir;

        var gameDir = Path.Combine(fullRoot, "game");
        if (File.Exists(Path.Combine(gameDir, "interface.json")))
            return gameDir;

        return assetsDir;
    }

    public async ValueTask DisposeAsync()
    {
        await Coordinator.DisposeAsync().ConfigureAwait(false);
        Ledger.Dispose();
    }
}
