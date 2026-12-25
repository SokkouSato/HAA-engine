using Haa.Engine;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;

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

        DeviceService? deviceService = null;
        if (includeDemoDevices)
        {
            deviceService = new DeviceService(
            [
                new DeviceInfo("emu-1", "MuMu-1", "adb", true, "1280x720", "home_screen"),
                new DeviceInfo("emu-auth", "MuMu-Auth", "adb", true, "1280x720", "account_transfer_authkey")
            ]);
        }

        var runtime = new EngineRuntime(fullRoot, assetsDirectory, deviceProvider: deviceService);
        return new CliEngineClient(runtime, ownsRuntime: true, pipeClient: null);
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

    public async ValueTask DisposeAsync()
    {
        if (_ownsRuntime && _localRuntime is not null)
            await _localRuntime.DisposeAsync().ConfigureAwait(false);
    }
}
