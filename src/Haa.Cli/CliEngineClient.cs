using Haa.Engine;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent;

namespace Haa.Cli;

/// <summary>
/// Unified engine client for CLI and MCP: attaches to an active `haa serve` Named Pipe
/// if listening, or falls back to a standalone headless EngineRuntime against --root.
/// </summary>
public sealed class CliEngineClient : IAsyncDisposable
{
    private readonly EngineRuntime? _localRuntime;
    private readonly bool _ownsRuntime;
    private readonly EnginePipeClient? _pipeClient;

    public bool IsAttachedToPipe => _pipeClient is not null;
    public string TransportMode => _pipeClient is not null ? $"pipe:{_pipeClient.PipeName}" : "standalone";

    private CliEngineClient(EngineRuntime? localRuntime, bool ownsRuntime, EnginePipeClient? pipeClient)
    {
        _localRuntime = localRuntime;
        _ownsRuntime = ownsRuntime;
        _pipeClient = pipeClient;
    }

    public static CliEngineClient FromLocalRuntime(EngineRuntime runtime)
        => new(runtime, ownsRuntime: false, pipeClient: null);

    public static async Task<CliEngineClient> ConnectOrCreateStandaloneAsync(
        string rootDirectory,
        string? assetsDirectory = null,
        string? pipeName = null,
        bool preferPipe = true,
        bool includeDemoDevices = false,
        string backendMode = "dry-run",
        MaaBackendOptions? maaOptions = null,
        CancellationToken cancellationToken = default)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var effectivePipe = string.IsNullOrWhiteSpace(pipeName)
            ? PathHashing.BuildEnginePipeName(fullRoot)
            : pipeName.Trim();

        if (preferPipe)
        {
            var probeClient = new EnginePipeClient(effectivePipe, TimeSpan.FromMilliseconds(400));
            if (await probeClient.TryPingAsync(cancellationToken).ConfigureAwait(false))
            {
                return new CliEngineClient(null, ownsRuntime: false, new EnginePipeClient(effectivePipe, TimeSpan.FromSeconds(5)));
            }
        }

        var runtime = CreateRuntime(fullRoot, assetsDirectory, includeDemoDevices, backendMode, maaOptions);
        return new CliEngineClient(runtime, ownsRuntime: true, pipeClient: null);
    }

    public static EngineRuntime CreateRuntime(
        string rootDirectory,
        string? assetsDirectory = null,
        bool includeDemoDevices = false,
        string backendMode = "dry-run",
        MaaBackendOptions? maaOptions = null)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var normalizedBackend = NormalizeBackendMode(backendMode);
        var (normalizedNativeMode, _) = NativeAgentCatalog.Default.ParseNativeHandlersMode(maaOptions?.NativeHandlersMode);
        var effectiveAssets = !string.IsNullOrWhiteSpace(maaOptions?.AssetsDirectory)
            ? Path.GetFullPath(maaOptions.AssetsDirectory)
            : string.IsNullOrWhiteSpace(assetsDirectory)
                ? Path.Combine(fullRoot, "assets")
                : Path.GetFullPath(assetsDirectory);

        if (string.Equals(normalizedBackend, "maa", StringComparison.Ordinal))
        {
            var sessionStore = new NativeSessionStore();
            var nativeRegistry = NativeAgentCatalog.Default.CreateRegistry(
                fullRoot,
                normalizedNativeMode,
                new NativeAgentOptions(SessionStore: sessionStore, AssetsDirectory: effectiveAssets));
            var nativeDiagCheck = NativeAgentCatalog.Default.BuildDiagnosticCheck(
                nativeRegistry,
                normalizedNativeMode,
                fullRoot,
                assetsDirectory: effectiveAssets);

            var resolvedMaaOptions = (maaOptions ?? new MaaBackendOptions()) with
            {
                AssetsDirectory = effectiveAssets,
                AgentMode = MaaBackendOptions.NormalizeAgentMode(maaOptions?.AgentMode),
                NativeHandlersMode = normalizedNativeMode
            };

            var adbDevices = new AdbDeviceProvider(new AdbDeviceProviderOptions(
                ConfiguredAdbPath: resolvedMaaOptions.AdbPath));
            var maaBackend = new MaaExecutionBackend(
                options: resolvedMaaOptions,
                deviceProvider: adbDevices,
                customHandlers: nativeRegistry,
                sessionLifecycle: sessionStore);

            return new EngineRuntime(
                fullRoot,
                effectiveAssets,
                backend: maaBackend,
                deviceProvider: adbDevices,
                diagnosticProbeAsync: async ct =>
                {
                    var maaChecks = await MaaDiagnosticsProvider.ProbeChecksAsync(resolvedMaaOptions, fullRoot, cancellationToken: ct).ConfigureAwait(false);
                    var all = new List<DiagnosticCheck>(maaChecks.Count + 1);
                    all.AddRange(maaChecks);
                    all.Add(nativeDiagCheck);
                    return all;
                });
        }

        var dryRunNativeDiagCheck = NativeAgentCatalog.Default.BuildDiagnosticCheck(
            normalizedNativeMode,
            fullRoot,
            assetsDirectory: effectiveAssets);

        DeviceService? deviceService = null;
        if (includeDemoDevices)
        {
            deviceService = new DeviceService(
            [
                new DeviceInfo("emu-1", "MuMu-1", "adb", true, "1280x720", "home_screen"),
                new DeviceInfo("emu-auth", "MuMu-Auth", "adb", true, "1280x720", "account_transfer_authkey")
            ]);
        }

        var effectiveDevices = (IDeviceProvider?)deviceService ?? new DeviceService();
        return new EngineRuntime(
            fullRoot,
            assetsDirectory,
            deviceProvider: effectiveDevices,
            diagnosticProbeAsync: async ct =>
            {
                var checks = new List<DiagnosticCheck>(2);
                var discovered = await effectiveDevices.DiscoverAsync(ct).ConfigureAwait(false);
                var onlineCount = discovered.Devices.Count(d => d.Online);
                checks.Add(new DiagnosticCheck(
                    Id: "device.discovery",
                    Category: "device",
                    Status: onlineCount > 0 ? "ok" : "info",
                    Message: onlineCount > 0
                        ? $"Detected {onlineCount} online device(s) ({discovered.Devices.Count} total)."
                        : $"No online devices detected ({discovered.Devices.Count} total).",
                    Detail: onlineCount > 0
                        ? string.Join(", ", discovered.Devices.Where(d => d.Online).Select(d => d.DeviceId))
                        : null));
                checks.Add(dryRunNativeDiagCheck);
                return checks;
            });
    }

    public static string NormalizeBackendMode(string? raw)
    {
        var mode = string.IsNullOrWhiteSpace(raw) ? "dry-run" : raw.Trim().ToLowerInvariant();
        if (mode is "dry-run" or "maa")
            return mode;
        throw new ArgumentException($"Unsupported --backend '{raw}'. Expected 'dry-run' or 'maa'.", nameof(raw));
    }

    public Task<CatalogDescribeResult> DescribeCatalogAsync(string languageCode = "zh_cn", CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.DescribeCatalogAsync(languageCode, ct)
            : Task.FromResult(_localRuntime!.DescribeCatalog(languageCode));

    public Task<EngineStateSnapshot> GetStateSnapshotAsync(CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.GetStateSnapshotAsync(ct)
            : Task.FromResult(_localRuntime!.GetStateSnapshot());

    public Task<DeviceDiscoverResult> DiscoverDevicesAsync(CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.DiscoverDevicesAsync(ct)
            : _localRuntime!.Devices.DiscoverAsync(ct);

    public Task<ScreenCaptureResult> CaptureScreenAsync(ScreenCaptureRequest request, CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.CaptureScreenAsync(request, ct)
            : _localRuntime!.Devices.CaptureScreenAsync(request.DeviceId, request.Reason, ct);

    public Task<RunPreviewResult> PreviewAsync(RunDraft draft, CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.PreviewAsync(draft, ct)
            : Task.FromResult(_localRuntime!.Coordinator.Preview(draft));

    public Task<RunSubmitResult> SubmitAsync(RunSubmitRequest request, CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.SubmitAsync(request, ct)
            : _localRuntime!.Coordinator.SubmitAsync(request, cancellationToken: ct);

    public Task<RunCancelResult> CancelAsync(RunCancelRequest request, CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.CancelAsync(request, ct)
            : _localRuntime!.Coordinator.CancelAsync(request, ct);

    public Task<EventsReadResult> ReadEventsAsync(EventsReadRequest request, CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.ReadEventsAsync(request, ct)
            : Task.FromResult(_localRuntime!.Coordinator.ReadEvents(request));

    public Task<InventoryImportResult> ImportInventoryAsync(InventorySnapshotV1 snapshot, CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.ImportInventoryAsync(snapshot, ct)
            : Task.FromResult(_localRuntime!.Inventory.Import(snapshot));

    public Task<InventoryQueryResult> QueryInventoryAsync(InventoryQueryRequest request, CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.QueryInventoryAsync(request, ct)
            : Task.FromResult(_localRuntime!.Inventory.Query(request));

    public Task<DiagnosticReport> InspectDiagnosticsAsync(CancellationToken ct = default)
        => _pipeClient is not null
            ? _pipeClient.InspectDiagnosticsAsync(ct)
            : _localRuntime!.InspectDiagnosticsAsync(cancellationToken: ct);

    public async ValueTask DisposeAsync()
    {
        if (_ownsRuntime && _localRuntime is not null)
            await _localRuntime.DisposeAsync().ConfigureAwait(false);
    }
}
