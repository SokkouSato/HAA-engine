using System.Collections.Concurrent;
using Haa.Engine;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent;

namespace Haa.Cli;

/// <summary>
/// Unified engine client for CLI and MCP: attaches to an active `haa serve` Named Pipe
/// if listening (or fails closed when an explicit --pipe cannot be reached / mismatches),
/// or creates a standalone headless EngineRuntime against --root.
/// </summary>
public sealed class CliEngineClient : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, object> NativeLogFileLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static ITaskDraftProjectionHook DefaultTaskProjectionHook => HousamoTaskDraftProjectionHook.Instance;

    private readonly EngineRuntime? _localRuntime;
    private readonly bool _ownsRuntime;
    private readonly EnginePipeClient? _pipeClient;
    private readonly PingResult? _attachedPing;

    public bool IsAttachedToPipe => _pipeClient is not null;
    public string TransportMode => _pipeClient is not null ? $"pipe:{_pipeClient.PipeName}" : "standalone";
    /** The standalone runtime's workspace root, or "" when attached to a pipe daemon. */
    public string RootDirectory => _localRuntime?.RootDirectory ?? "";
    public string HostRootDirectory => _localRuntime?.RootDirectory ?? _attachedPing?.RootDirectory ?? "";
    public string AssetsDirectory => _localRuntime?.AssetsDirectory ?? _attachedPing?.AssetsDirectory ?? "";
    public string BackendMode => _localRuntime?.BackendMode ?? _attachedPing?.BackendMode ?? "unknown";
    public bool HasRunnerLease => _localRuntime?.Ledger.HasRunnerLease ?? (_attachedPing?.HasRunnerLease ?? false);

    private CliEngineClient(
        EngineRuntime? localRuntime,
        bool ownsRuntime,
        EnginePipeClient? pipeClient,
        PingResult? attachedPing = null)
    {
        _localRuntime = localRuntime;
        _ownsRuntime = ownsRuntime;
        _pipeClient = pipeClient;
        _attachedPing = attachedPing;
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
        CancellationToken cancellationToken = default,
        bool requireBackendMatch = false)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var normalizedBackend = NormalizeBackendMode(backendMode);
        var explicitPipe = !string.IsNullOrWhiteSpace(pipeName);
        if (!preferPipe && explicitPipe)
        {
            throw new ArgumentException("--pipe cannot be combined with --standalone.", nameof(pipeName));
        }

        var effectivePipe = explicitPipe
            ? pipeName!.Trim()
            : PathHashing.BuildEnginePipeName(fullRoot);

        if (preferPipe)
        {
            var probeClient = new EnginePipeClient(
                effectivePipe,
                explicitPipe ? TimeSpan.FromSeconds(2) : TimeSpan.FromMilliseconds(400));

            PingResult? ping = null;
            Exception? probeError = null;
            try
            {
                ping = await probeClient.PingAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                probeError = ex;
            }

            if (ping is null || !ping.Ok)
            {
                if (explicitPipe)
                {
                    var detail = probeError?.Message ?? "host.ping returned ok=false";
                    throw new PipeRpcException(
                        probeError is PipeRpcException pr ? pr.ErrorCode : "PIPE_UNREACHABLE",
                        $"Failed to attach to explicit pipe '{effectivePipe}': {detail}",
                        probeError);
                }
            }
            else
            {
                var mustVerifyBackend = requireBackendMatch || !string.Equals(normalizedBackend, "dry-run", StringComparison.Ordinal);
                if (mustVerifyBackend &&
                    (string.IsNullOrWhiteSpace(ping.BackendMode) ||
                     !string.Equals(ping.BackendMode, normalizedBackend, StringComparison.OrdinalIgnoreCase)))
                {
                    var reportedBackend = string.IsNullOrWhiteSpace(ping.BackendMode) ? "<unknown>" : ping.BackendMode;
                    throw new PipeRpcException(
                        "BACKEND_MISMATCH",
                        $"Pipe '{effectivePipe}' is running backend '{reportedBackend}', which does not match requested '{normalizedBackend}'.");
                }

                return new CliEngineClient(
                    localRuntime: null,
                    ownsRuntime: false,
                    new EnginePipeClient(effectivePipe, TimeSpan.FromSeconds(5)),
                    attachedPing: ping);
            }
        }

        var runtime = CreateRuntime(fullRoot, assetsDirectory, includeDemoDevices, normalizedBackend, maaOptions, enableExecutionHost);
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
                ? ResolveDefaultAssetsDirectory(fullRoot)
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

            var hasCustomRecoveryEntry = maaOptions?.TaskFailureRecoveryEntry is not null;
            var resolvedMaaOptions = (maaOptions ?? new MaaBackendOptions()) with
            {
                AssetsDirectory = effectiveAssets,
                AgentMode = MaaBackendOptions.NormalizeAgentMode(maaOptions?.AgentMode),
                NativeHandlersMode = normalizedNativeMode,
                TaskFailureRecoveryEntry = hasCustomRecoveryEntry
                    ? maaOptions!.TaskFailureRecoveryEntry
                    : "Global.GoBackToHomePage",
                TaskFailureRecoveryPipelineOverride = hasCustomRecoveryEntry
                    ? (maaOptions!.TaskFailureRecoveryPipelineOverride ?? "{}")
                    : (string.IsNullOrWhiteSpace(maaOptions?.TaskFailureRecoveryPipelineOverride) ||
                       string.Equals(maaOptions!.TaskFailureRecoveryPipelineOverride.Trim(), "{}", StringComparison.Ordinal)
                        ? "{\"Global.GoBackToHomePage\":{\"on_error\":[]},\"Global.RecoverToHomePage\":{\"on_error\":[]}}"
                        : maaOptions.TaskFailureRecoveryPipelineOverride)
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
                enableExecutionHost: enableExecutionHost,
                taskProjectionHook: DefaultTaskProjectionHook,
                backendMode: normalizedBackend);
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
            effectiveAssets,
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
                enableExecutionHost: enableExecutionHost,
                taskProjectionHook: DefaultTaskProjectionHook,
                backendMode: normalizedBackend);
    }

    /// <summary>
    /// Routes native handler log lines to stderr and an append-only file under the workspace
    /// data directory, synchronized across concurrent native callbacks and rotated safely.
    /// </summary>
    public static Action<string> CreateNativeHandlerLog(string rootDirectory)
    {
        string? logPath = null;
        try
        {
            var dir = Path.Combine(Path.GetFullPath(rootDirectory), "data");
            Directory.CreateDirectory(dir);
            logPath = Path.GetFullPath(Path.Combine(dir, "engine.log"));
        }
        catch
        {
            logPath = null;
        }

        var path = logPath;
        var fileGate = path is not null
            ? NativeLogFileLocks.GetOrAdd(path, static _ => new object())
            : null;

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
            if (path is null || fileGate is null)
            {
                return;
            }
            try
            {
                lock (fileGate)
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > 5_000_000)
                    {
                        try
                        {
                            File.Move(path, path + ".1", overwrite: true);
                        }
                        catch
                        {
                            File.WriteAllText(path, string.Empty);
                        }
                    }
                    File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}| {line}{Environment.NewLine}");
                }
            }
            catch
            {
                // Never let logging failures affect execution.
            }
        };
    }

    public static string ResolveDefaultAssetsDirectory(string rootDirectory)
        => EngineRuntime.ResolveDefaultAssetsDirectory(rootDirectory);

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
            cancellationToken.ThrowIfCancellationRequested();

            var waitMs = 5000;
            if (deadline.HasValue)
            {
                var remMs = (int)Math.Ceiling((deadline.Value - DateTimeOffset.UtcNow).TotalMilliseconds);
                waitMs = remMs <= 0 ? 0 : Math.Clamp(remMs, 1, 5000);
            }

            var events = await _pipeClient!
                .ReadEventsAsync(
                    new EventsReadRequest(AfterSeq: afterSeq, Limit: 100, IntentId: intentId, WaitTimeoutMs: waitMs),
                    cancellationToken)
                .ConfigureAwait(false);
            afterSeq = events.NextAfterSeq;
            if (events.Events.Count > 0)
            {
                lastObservedState = events.Events[^1].State;
            }

            // Drain any remaining tail pages before honoring LatestReceipt or terminal state.
            while (events.HasMore)
            {
                cancellationToken.ThrowIfCancellationRequested();
                events = await _pipeClient!
                    .ReadEventsAsync(
                        new EventsReadRequest(AfterSeq: afterSeq, Limit: 100, IntentId: intentId, WaitTimeoutMs: 0),
                        cancellationToken)
                    .ConfigureAwait(false);
                afterSeq = events.NextAfterSeq;
                if (events.Events.Count > 0)
                {
                    lastObservedState = events.Events[^1].State;
                }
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
