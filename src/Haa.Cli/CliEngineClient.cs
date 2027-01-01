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
        bool enableExecutionHost = true,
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

        var runtime = CreateRuntime(fullRoot, assetsDirectory, includeDemoDevices, backendMode, maaOptions, enableExecutionHost);
        return new CliEngineClient(runtime, ownsRuntime: true, pipeClient: null);
    }

    public static EngineRuntime CreateRuntime(
        string rootDirectory,
        string? assetsDirectory = null,
        bool includeDemoDevices = false,
        string backendMode = "dry-run",
        MaaBackendOptions? maaOptions = null,
        bool enableExecutionHost = true)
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
                new NativeAgentOptions(SessionStore: sessionStore, AssetsDirectory: effectiveAssets, Log: CreateNativeHandlerLog(fullRoot)));
            var nativeDiagChecks = NativeAgentCatalog.Default.BuildDiagnosticChecks(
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
                    var all = new List<DiagnosticCheck>(maaChecks.Count + nativeDiagChecks.Count);
                    all.AddRange(maaChecks);
                    all.AddRange(nativeDiagChecks);
                    return all;
                },
                enableExecutionHost: enableExecutionHost);
        }

        var dryRunNativeDiagChecks = NativeAgentCatalog.Default.BuildDiagnosticChecks(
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
        var isSim = string.Equals(normalizedBackend, "sim", StringComparison.Ordinal);
        IExecutionBackend? nonMaaBackend = isSim ? new DeterministicSimBackend() : null;
        return new EngineRuntime(
            fullRoot,
            assetsDirectory,
            backend: nonMaaBackend,
            deviceProvider: effectiveDevices,
            diagnosticProbeAsync: async ct =>
            {
                var checks = new List<DiagnosticCheck>(2 + dryRunNativeDiagChecks.Count);
                if (isSim)
                {
                    checks.Add(new DiagnosticCheck(
                        Id: "sim.backend",
                        Category: "backend",
                        Status: "ok",
                        Message: "Deterministic simulation backend active (no MaaFramework or ADB required)."));
                }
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
                checks.AddRange(dryRunNativeDiagChecks);
                return checks;
            },
                enableExecutionHost: enableExecutionHost);
    }

    /// <summary>
    /// Routes native handler log lines to stderr and an append-only file under the workspace
    /// data directory. Previously the CLI runtime passed no Log callback, so every handler
    /// narration (support selection, formation, etc.) was silently dropped in RPC-stdio runs.
    /// </summary>
    private static Action<string> CreateNativeHandlerLog(string rootDirectory)
    {
        string? logPath = null;
        try
        {
            var dir = Path.Combine(rootDirectory, "data");
            Directory.CreateDirectory(dir);
            logPath = Path.Combine(dir, "engine.log");
        }
        catch
        {
            logPath = null;
        }
        var path = logPath;
        return line =>
        {
            try
            {
                Console.Error.WriteLine(line);
            }
            catch
            {
                // Stderr may be closed; the file channel below still applies.
            }
            if (path is null)
            {
                return;
            }
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 5_000_000)
                {
                    File.WriteAllText(path, string.Empty);
                }
                File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}| {line}{Environment.NewLine}");
            }
            catch
            {
                // Never let logging failures affect execution.
            }
        };
    }

    public static string NormalizeBackendMode(string? raw)
    {
        var mode = string.IsNullOrWhiteSpace(raw) ? "dry-run" : raw.Trim().ToLowerInvariant();
        if (mode is "dry-run" or "sim" or "maa")
            return mode;
        throw new ArgumentException($"Unsupported --backend '{raw}'. Expected 'dry-run', 'sim', or 'maa'.", nameof(raw));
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
            : _localRuntime!.Coordinator.ReadEventsAsync(request, ct);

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

    public async Task<RunIntentSummary?> WaitForTerminalAsync(
        string intentId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (_localRuntime is not null)
        {
            var intent = await _localRuntime.Coordinator
                .WaitForTerminalAsync(intentId, timeout, cancellationToken)
                .ConfigureAwait(false);
            return intent is null
                ? null
                : new RunIntentSummary(
                    intent.IntentId,
                    intent.ContentDigest,
                    intent.State,
                    intent.CreatedAtUtc,
                    intent.UpdatedAtUtc,
                    intent.Receipt);
        }

        DateTimeOffset? deadline = timeout.HasValue && timeout.Value != Timeout.InfiniteTimeSpan
            ? DateTimeOffset.UtcNow + timeout.Value
            : null;
        long afterSeq = 0;
        RunState? lastObservedState = null;

        while (true)
        {
            var events = await _pipeClient!
                .ReadEventsAsync(new EventsReadRequest(AfterSeq: afterSeq, Limit: 100, IntentId: intentId), cancellationToken)
                .ConfigureAwait(false);
            afterSeq = events.NextAfterSeq;
            if (events.Events.Count > 0)
            {
                lastObservedState = events.Events[^1].State;
            }

            if (events.LatestReceipt is { } receipt)
            {
                return new RunIntentSummary(
                    IntentId: intentId,
                    ContentDigest: receipt.ContentDigest,
                    State: receipt.TerminalState,
                    CreatedAtUtc: receipt.StartedAtUtc ?? receipt.FinishedAtUtc,
                    UpdatedAtUtc: receipt.FinishedAtUtc,
                    Receipt: receipt);
            }

            if (lastObservedState is { } state && state.IsTerminal())
            {
                var snap = await _pipeClient.GetStateSnapshotAsync(cancellationToken).ConfigureAwait(false);
                var matched = snap.RecentIntents.FirstOrDefault(i => string.Equals(i.IntentId, intentId, StringComparison.Ordinal));
                if (matched is not null)
                    return matched;

                var now = DateTimeOffset.UtcNow;
                return new RunIntentSummary(intentId, "", state, now, now, null);
            }

            if (deadline.HasValue && DateTimeOffset.UtcNow >= deadline.Value)
            {
                var snap = await _pipeClient.GetStateSnapshotAsync(cancellationToken).ConfigureAwait(false);
                var matched = snap.RecentIntents.FirstOrDefault(i => string.Equals(i.IntentId, intentId, StringComparison.Ordinal));
                if (matched is not null)
                    return matched;

                if (lastObservedState is { } latest)
                {
                    var now = DateTimeOffset.UtcNow;
                    return new RunIntentSummary(intentId, "", latest, now, now, null);
                }
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SubmitWaitOutcome> WaitForTerminalWithGracefulCancelAsync(
        string intentId,
        TimeSpan? timeout,
        bool cancelOnInterrupt,
        bool cancelOnTimeout,
        CancellationToken interruptToken,
        CancellationToken forceInterruptToken = default,
        TimeSpan? gracefulDrainTimeout = null)
    {
        var drainTimeout = gracefulDrainTimeout ?? TimeSpan.FromSeconds(10);
        try
        {
            var summary = await WaitForTerminalAsync(intentId, timeout, interruptToken).ConfigureAwait(false);
            if (summary is not null && summary.State.IsTerminal())
            {
                return new SubmitWaitOutcome(summary, TimedOut: false, Interrupted: false);
            }

            // Bounded wait elapsed before reaching a terminal state.
            if (cancelOnTimeout)
            {
                await CancelAsync(new RunCancelRequest(intentId, Force: false), CancellationToken.None).ConfigureAwait(false);
                summary = await WaitForTerminalAsync(intentId, drainTimeout, CancellationToken.None).ConfigureAwait(false);
                if (summary is null || !summary.State.IsTerminal())
                {
                    await CancelAsync(new RunCancelRequest(intentId, Force: true), CancellationToken.None).ConfigureAwait(false);
                    summary = await WaitForTerminalAsync(intentId, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
            }

            return new SubmitWaitOutcome(summary, TimedOut: true, Interrupted: false);
        }
        catch (OperationCanceledException) when (interruptToken.IsCancellationRequested)
        {
            RunIntentSummary? summary = null;
            if (cancelOnInterrupt)
            {
                await CancelAsync(new RunCancelRequest(intentId, Force: false), CancellationToken.None).ConfigureAwait(false);
                try
                {
                    summary = await WaitForTerminalAsync(intentId, drainTimeout, forceInterruptToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (forceInterruptToken.IsCancellationRequested)
                {
                    await CancelAsync(new RunCancelRequest(intentId, Force: true), CancellationToken.None).ConfigureAwait(false);
                    summary = await WaitForTerminalAsync(intentId, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }

                if (summary is null || !summary.State.IsTerminal())
                {
                    await CancelAsync(new RunCancelRequest(intentId, Force: true), CancellationToken.None).ConfigureAwait(false);
                    summary = await WaitForTerminalAsync(intentId, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
            }

            return new SubmitWaitOutcome(summary, TimedOut: false, Interrupted: true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsRuntime && _localRuntime is not null)
            await _localRuntime.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed record SubmitWaitOutcome(
    RunIntentSummary? Intent,
    bool TimedOut,
    bool Interrupted);

/// <summary>
/// Pure filter for targeted catalog inspection: returns a single matched task
/// and the transitive closure of its reachable options and case child options.
/// </summary>
public static class CatalogSubsetFilter
{
    public static CatalogDescribeResult FilterByTask(CatalogDescribeResult full, string? taskEntry)
    {
        ArgumentNullException.ThrowIfNull(full);
        if (string.IsNullOrWhiteSpace(taskEntry))
            return full;

        var key = taskEntry.Trim();
        var matched =
            full.Tasks.FirstOrDefault(t => string.Equals(t.Entry, key, StringComparison.Ordinal))
            ?? full.Tasks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.StableId) && string.Equals(t.StableId, key, StringComparison.Ordinal))
            ?? full.Tasks.FirstOrDefault(t => string.Equals(t.Name, key, StringComparison.Ordinal));

        if (matched is null)
        {
            return full with
            {
                Tasks = [],
                Options = new Dictionary<string, CatalogOptionSummary>(StringComparer.Ordinal)
            };
        }

        var filteredOptions = new Dictionary<string, CatalogOptionSummary>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);

        foreach (var optName in matched.Options)
        {
            if (!string.IsNullOrWhiteSpace(optName) && visited.Add(optName))
                queue.Enqueue(optName);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!full.Options.TryGetValue(current, out var optSummary))
                continue;

            filteredOptions[current] = optSummary;

            foreach (var c in optSummary.Cases)
            {
                foreach (var childOpt in c.ChildOptions)
                {
                    if (!string.IsNullOrWhiteSpace(childOpt) && visited.Add(childOpt))
                        queue.Enqueue(childOpt);
                }
            }
        }

        return full with
        {
            Tasks = [matched],
            Options = filteredOptions
        };
    }
}
