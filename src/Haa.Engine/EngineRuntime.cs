using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Top-level facade combining catalog, preview compiler, execution coordinator,
/// state reader, inventory store, and device service for a single workspace root.
/// </summary>
public sealed class EngineRuntime : IAsyncDisposable
{
    public string RootDirectory { get; }
    public string AssetsDirectory { get; }
    public string InstallHash { get; }

    public CatalogLoader CatalogLoader { get; }
    public RunPreviewService PreviewService { get; }
    public ExecutionLedger Ledger { get; }
    public RunCoordinator Coordinator { get; }
    public AppStateReader StateReader { get; }
    public InventoryStore Inventory { get; }
    public IDeviceProvider Devices { get; }
    public DiagnosticsService Diagnostics { get; }
    public HaaConfigStore ConfigStore { get; }
    public ProfileDraftBridge ProfileBridge { get; }

    public EngineRuntime(
        string rootDirectory,
        string? assetsDirectory = null,
        IExecutionBackend? backend = null,
        IDeviceProvider? deviceProvider = null,
        Func<CancellationToken, Task<IReadOnlyList<DiagnosticCheck>>>? diagnosticProbeAsync = null,
        bool enableExecutionHost = true)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(RootDirectory);

        AssetsDirectory = string.IsNullOrWhiteSpace(assetsDirectory)
            ? Path.Combine(RootDirectory, "assets")
            : Path.GetFullPath(assetsDirectory);

        InstallHash = PathHashing.ComputeInstallPathHash(RootDirectory);
        CatalogLoader = new CatalogLoader(RootDirectory);
        PreviewService = new RunPreviewService(CatalogLoader, AssetsDirectory);
        Ledger = new ExecutionLedger(RootDirectory, recoverOnStartup: enableExecutionHost);
        Coordinator = new RunCoordinator(RootDirectory, PreviewService, Ledger, backend);
        StateReader = new AppStateReader();
        Inventory = new InventoryStore(RootDirectory);
        Devices = deviceProvider ?? new DeviceService();
        Diagnostics = new DiagnosticsService(
            RootDirectory,
            AssetsDirectory,
            CatalogLoader,
            StateReader,
            Inventory,
            Ledger,
            Devices,
            diagnosticProbeAsync);
        ConfigStore = new HaaConfigStore(RootDirectory);
        ProfileBridge = new ProfileDraftBridge(ConfigStore, PreviewService);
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

    public async ValueTask DisposeAsync()
    {
        await Coordinator.DisposeAsync().ConfigureAwait(false);
        Ledger.Dispose();
    }
}
