using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Maa;

public sealed record MaaBackendOptions(
    string? MaaRuntimeDirectory = null,
    string? AssetsDirectory = null,
    string? AdbPath = null,
    string? PythonExecutable = null,
    string? AgentScriptPath = null,
    int DisplayShortSide = 720,
    TimeSpan? ConnectTimeout = null,
    TimeSpan? AgentConnectTimeout = null);

public sealed record MaaNativeEvent(string Message, string DetailsJson);

public sealed record MaaNativeTaskResult(bool Succeeded, MaaStatus Status, string Message);

public interface IMaaNativeSession : IDisposable
{
    string FrameworkVersion { get; }
    event Action<MaaNativeEvent>? TaskerEvent;
    void ConfigureGlobal(string logDir);
    Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct);
    Task<bool> ConnectControllerAsync(string adbPath, string deviceAddress, int displayShortSide, TimeSpan timeout, CancellationToken ct);
    string PrepareAgentClient(int timeoutMs);
    Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct);
    void DisconnectAgent();
    Task<MaaNativeTaskResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct);
    void PostStop();
}

public interface IMaaNativeSessionFactory
{
    MaaRuntimeProbeResult ProbeRuntime(string? configuredRuntimeDir, string workspaceRoot);
    IMaaNativeSession CreateSession(string runtimeDirectory);
}

public interface IAgentChildProcess : IDisposable
{
    int ProcessId { get; }
    bool AssignedToJobObject { get; }
    bool HasExited { get; }
    Task<bool> WaitForExitAsync(TimeSpan timeout);
    void ForceKillTree();
}

public interface IAgentChildProcessLauncher
{
    IAgentChildProcess Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Action<string, bool> onOutputLine);
}

public sealed class NativeMaaSessionFactory : IMaaNativeSessionFactory
{
    public MaaRuntimeProbeResult ProbeRuntime(string? configuredRuntimeDir, string workspaceRoot)
        => MaaRuntimeLocator.Probe(configuredRuntimeDir, workspaceRoot);

    public IMaaNativeSession CreateSession(string runtimeDirectory)
    {
        MaaNativeInterop.RegisterNativeSearchPaths(runtimeDirectory);
        return new NativeMaaSessionAdapter();
    }
}

public sealed class NativeMaaSessionAdapter : IMaaNativeSession
{
    private readonly object _lock = new();
    private nint _resource;
    private nint _controller;
    private nint _tasker;
    private nint _agentClient;
    private long _sinkId;
    private MaaEventCallback? _callback;
    private GCHandle _callbackPin;
    private bool _disposed;

    public string FrameworkVersion => MaaNativeInterop.GetVersionString();

    public event Action<MaaNativeEvent>? TaskerEvent;

    public NativeMaaSessionAdapter()
    {
        _resource = MaaNativeInterop.MaaResourceCreate();
        if (_resource == nint.Zero)
            throw new InvalidOperationException("Failed to create MaaResource.");

        _tasker = MaaNativeInterop.MaaTaskerCreate();
        if (_tasker == nint.Zero)
        {
            MaaNativeInterop.MaaResourceDestroy(_resource);
            _resource = nint.Zero;
            throw new InvalidOperationException("Failed to create MaaTasker.");
        }

        _callback = OnNativeEvent;
        _callbackPin = GCHandle.Alloc(_callback);
        var ptr = Marshal.GetFunctionPointerForDelegate(_callback);
        _sinkId = MaaNativeInterop.MaaTaskerAddSink(_tasker, ptr, nint.Zero);
        MaaNativeInterop.MaaTaskerBindResource(_tasker, _resource);
    }

    private void OnNativeEvent(nint handle, nint messageUtf8, nint detailsJsonUtf8, nint transArg)
    {
        try
        {
            var msg = messageUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(messageUtf8) ?? "" : "";
            var details = detailsJsonUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(detailsJsonUtf8) ?? "{}" : "{}";
            TaskerEvent?.Invoke(new MaaNativeEvent(msg, details));
        }
        catch
        {
            // Never let managed exceptions cross native callback boundary.
        }
    }

    public void ConfigureGlobal(string logDir)
    {
        if (!string.IsNullOrWhiteSpace(logDir))
            MaaNativeInterop.SetGlobalLogDir(logDir);
    }

    public async Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct)
    {
        MaaNativeInterop.MaaResourceClear(_resource);
        foreach (var path in bundlePaths)
        {
            ct.ThrowIfCancellationRequested();
            var id = MaaNativeInterop.MaaResourcePostBundle(_resource, path);
            if (id == 0)
                return false;
            var status = await WaitJobAsync(() => MaaNativeInterop.MaaResourceStatus(_resource, id), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (status != MaaStatus.Succeeded)
                return false;
        }
        return MaaNativeInterop.MaaResourceLoaded(_resource) != 0;
    }

    public async Task<bool> ConnectControllerAsync(
        string adbPath,
        string deviceAddress,
        int displayShortSide,
        TimeSpan timeout,
        CancellationToken ct)
    {
        nint oldCtrl;
        lock (_lock)
        {
            oldCtrl = _controller;
            _controller = nint.Zero;
        }
        if (oldCtrl != nint.Zero)
            MaaNativeInterop.MaaControllerDestroy(oldCtrl);

        var ctrl = MaaNativeInterop.MaaAdbControllerCreate(
            adbPath,
            deviceAddress,
            MaaAdbScreencapMethods.Default,
            MaaAdbInputMethods.Default,
            "{}",
            "");

        if (ctrl == nint.Zero)
            return false;

        lock (_lock)
            _controller = ctrl;

        if (displayShortSide > 0)
            MaaNativeInterop.SetControllerIntOption(ctrl, MaaCtrlOption.ScreenshotTargetShortSide, displayShortSide);

        var connId = MaaNativeInterop.MaaControllerPostConnection(ctrl);
        if (connId == 0)
            return false;

        var status = await WaitJobAsync(() => MaaNativeInterop.MaaControllerStatus(ctrl, connId), timeout, ct).ConfigureAwait(false);
        if (status != MaaStatus.Succeeded || MaaNativeInterop.MaaControllerConnected(ctrl) == 0)
            return false;

        lock (_lock)
        {
            if (_disposed || _controller != ctrl)
                return false;
            MaaNativeInterop.MaaTaskerBindController(_tasker, ctrl);
            if (_agentClient != nint.Zero)
                MaaNativeInterop.MaaAgentClientRegisterControllerSink(_agentClient, ctrl);
        }
        return true;
    }

    public string PrepareAgentClient(int timeoutMs)
    {
        nint oldClient;
        lock (_lock)
        {
            oldClient = _agentClient;
            _agentClient = nint.Zero;
        }
        if (oldClient != nint.Zero)
        {
            try { MaaNativeInterop.MaaAgentClientDisconnect(oldClient); } catch { }
            try { MaaNativeInterop.MaaAgentClientDestroy(oldClient); } catch { }
        }

        var client = MaaNativeInterop.MaaAgentClientCreateTcp(0);
        if (client == nint.Zero)
            throw new InvalidOperationException("Failed to create MaaAgentClient.");

        MaaNativeInterop.MaaAgentClientSetTimeout(client, Math.Max(1000, timeoutMs));
        MaaNativeInterop.MaaAgentClientBindResource(client, _resource);
        MaaNativeInterop.MaaAgentClientRegisterResourceSink(client, _resource);
        MaaNativeInterop.MaaAgentClientRegisterTaskerSink(client, _tasker);

        lock (_lock)
        {
            _agentClient = client;
            if (_controller != nint.Zero)
                MaaNativeInterop.MaaAgentClientRegisterControllerSink(client, _controller);
        }

        var buf = MaaNativeInterop.MaaStringBufferCreate();
        try
        {
            if (MaaNativeInterop.MaaAgentClientIdentifier(client, buf) == 0)
                throw new InvalidOperationException("Failed to read MaaAgentClient identifier.");
            return MaaNativeInterop.ReadStringBuffer(buf);
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(buf);
        }
    }

    public async Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct)
    {
        nint client;
        lock (_lock)
            client = _agentClient;
        if (client == nint.Zero)
            return false;

        MaaNativeInterop.MaaAgentClientSetTimeout(client, (long)Math.Max(1000, timeout.TotalMilliseconds));
        var connectTask = Task.Run(() => MaaNativeInterop.MaaAgentClientConnect(client) != 0);
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(timeout + TimeSpan.FromSeconds(2), delayCts.Token);
        var winner = await Task.WhenAny(connectTask, delayTask).ConfigureAwait(false);
        if (winner != connectTask)
        {
            DisconnectAgent();
            try { await connectTask.ConfigureAwait(false); } catch { }
            ct.ThrowIfCancellationRequested();
            return false;
        }

        delayCts.Cancel();
        return await connectTask.ConfigureAwait(false);
    }

    public void DisconnectAgent()
    {
        nint client;
        lock (_lock)
            client = _agentClient;
        if (client != nint.Zero)
        {
            try { MaaNativeInterop.MaaAgentClientDisconnect(client); }
            catch { }
        }
    }

    public async Task<MaaNativeTaskResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct)
    {
        var taskId = MaaNativeInterop.MaaTaskerPostTask(_tasker, entry, string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson);
        if (taskId == 0)
            return new MaaNativeTaskResult(false, MaaStatus.Invalid, $"MaaTaskerPostTask failed for '{entry}'.");

        using var reg = ct.Register(PostStop);
        var status = await WaitJobAsync(
            () => MaaNativeInterop.MaaTaskerStatus(_tasker, taskId),
            TimeSpan.FromHours(12),
            ct,
            cancelGrace: TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        return new MaaNativeTaskResult(status == MaaStatus.Succeeded, status, $"Task '{entry}' finished with status {status}.");
    }

    public void PostStop()
    {
        nint tasker;
        lock (_lock)
            tasker = _tasker;
        if (tasker != nint.Zero)
        {
            try { MaaNativeInterop.MaaTaskerPostStop(tasker); }
            catch { }
        }
    }

    private static async Task<MaaStatus> WaitJobAsync(
        Func<MaaStatus> poll,
        TimeSpan timeout,
        CancellationToken ct,
        TimeSpan? cancelGrace = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        DateTime? cancelDeadline = null;
        while (true)
        {
            var status = poll();
            if (status is MaaStatus.Succeeded or MaaStatus.Failed or MaaStatus.Cancelled or MaaStatus.Invalid)
                return status;

            var now = DateTime.UtcNow;
            if (now >= deadline)
                return MaaStatus.Failed;

            if (ct.IsCancellationRequested)
            {
                if (cancelGrace is null || cancelGrace.Value <= TimeSpan.Zero)
                    return MaaStatus.Cancelled;
                cancelDeadline ??= now + cancelGrace.Value;
                if (now >= cancelDeadline.Value)
                    return MaaStatus.Cancelled;
            }

            await Task.Delay(25, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        nint res, ctrl, tasker, client;
        long sinkId;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            res = _resource; _resource = nint.Zero;
            ctrl = _controller; _controller = nint.Zero;
            tasker = _tasker; _tasker = nint.Zero;
            client = _agentClient; _agentClient = nint.Zero;
            sinkId = _sinkId; _sinkId = 0;
        }

        if (client != nint.Zero)
        {
            try { MaaNativeInterop.MaaAgentClientDisconnect(client); } catch { }
            try { MaaNativeInterop.MaaAgentClientDestroy(client); } catch { }
        }
        if (tasker != nint.Zero)
        {
            if (sinkId != 0)
            {
                try { MaaNativeInterop.MaaTaskerRemoveSink(tasker, sinkId); } catch { }
            }
            try { MaaNativeInterop.MaaTaskerDestroy(tasker); } catch { }
        }
        if (ctrl != nint.Zero)
        {
            try { MaaNativeInterop.MaaControllerDestroy(ctrl); } catch { }
        }
        if (res != nint.Zero)
        {
            try { MaaNativeInterop.MaaResourceDestroy(res); } catch { }
        }
        if (_callbackPin.IsAllocated)
            _callbackPin.Free();
    }
}

/// <summary>
/// Launches Python Agent child processes bound inside a Windows Job Object (KILL_ON_JOB_CLOSE).
/// </summary>
public sealed class JobObjectAgentProcessLauncher : IAgentChildProcessLauncher
{
    private sealed class JobBoundProcess : IAgentChildProcess
    {
        private readonly Process _process;
        private readonly WindowsJobObject _job;
        private int _disposed;

        public int ProcessId => _process.Id;
        public bool AssignedToJobObject { get; }

        public bool HasExited
        {
            get
            {
                try { return _process.HasExited; }
                catch { return true; }
            }
        }

        public JobBoundProcess(Process process, WindowsJobObject job, bool assigned)
        {
            _process = process;
            _job = job;
            AssignedToJobObject = assigned;
        }

        public async Task<bool> WaitForExitAsync(TimeSpan timeout)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return HasExited;
            }
        }

        public void ForceKillTree()
        {
            try { _job.Terminate(1); } catch { }
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process already exited.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            ForceKillTree();
            try { _job.Dispose(); } catch { }
            try { _process.Dispose(); } catch { }
        }
    }

    public IAgentChildProcess Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Action<string, bool> onOutputLine)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(agentScriptPath);
        psi.ArgumentList.Add(identifier);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var (k, v) in environment)
            psi.Environment[k] = v;

        var job = new WindowsJobObject();
        Process? proc = null;
        try
        {
            proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start Python agent process '{pythonExe}'.");

            var assigned = job.TryAssignProcess(proc);

            proc.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutputLine(e.Data, false); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutputLine(e.Data, true); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            return new JobBoundProcess(proc, job, assigned);
        }
        catch
        {
            try { proc?.Kill(entireProcessTree: true); } catch { }
            try { proc?.Dispose(); } catch { }
            job.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Real MaaFramework execution backend bridging CompiledCommitment + RunBudget + SanitizedExecutionPolicy
/// to native MaaFramework.dll + Job-Object-wrapped Python Agent child process with two-stage cancellation
/// (force=false graceful PostStop -> force=true tree kill) and structured EngineEvent forwarding.
/// </summary>
public sealed class MaaExecutionBackend : IExecutionBackend
{
    private sealed class ActiveRunHandle
    {
        public IMaaNativeSession? Session { get; set; }
        public IAgentChildProcess? AgentProcess { get; set; }
        public int ForceStopFlag;
        public TaskCompletionSource<bool> ForceStopSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly MaaBackendOptions _options;
    private readonly IDeviceProvider _deviceProvider;
    private readonly Func<string?> _adbPathResolver;
    private readonly IMaaNativeSessionFactory _sessionFactory;
    private readonly IAgentChildProcessLauncher _agentLauncher;
    private readonly ConcurrentDictionary<string, ActiveRunHandle> _activeRuns = new(StringComparer.Ordinal);

    public event Action<EngineEvent>? EventEmitted;

    public MaaExecutionBackend(
        MaaBackendOptions? options = null,
        IDeviceProvider? deviceProvider = null,
        IMaaNativeSessionFactory? sessionFactory = null,
        IAgentChildProcessLauncher? agentLauncher = null,
        Func<string?>? adbPathResolver = null)
    {
        _options = options ?? new MaaBackendOptions();
        var defaultAdbProvider = deviceProvider as AdbDeviceProvider
            ?? (deviceProvider is null ? new AdbDeviceProvider(new AdbDeviceProviderOptions(ConfiguredAdbPath: _options.AdbPath)) : null);

        _deviceProvider = deviceProvider ?? defaultAdbProvider!;
        _adbPathResolver = adbPathResolver
            ?? (() => _options.AdbPath is { Length: > 0 } p && File.Exists(p)
                ? Path.GetFullPath(p)
                : defaultAdbProvider?.ResolvePrimaryAdbPath());
        _sessionFactory = sessionFactory ?? new NativeMaaSessionFactory();
        _agentLauncher = agentLauncher ?? new JobObjectAgentProcessLauncher();
    }

    public async Task<BackendExecutionResult> ExecuteAsync(
        ExecutionContextInfo context,
        CancellationToken gracefulCancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var intentId = context.IntentId;
        var commitment = context.Commitment;

        void Emit(string eventType, string stage, string reasonCode, string message)
        {
            var evt = new EngineEvent(intentId, eventType, stage, reasonCode, message, DateTimeOffset.UtcNow);
            try { context.EmitEvent?.Invoke(evt); } catch { }
            try { EventEmitted?.Invoke(evt); } catch { }
        }

        Emit("maa.preflight", "preflight", "PREFLIGHT_START", $"Preparing MaaFramework execution for {commitment.Tasks.Count} task(s).");

        // 1. Enforce permanent budget safety invariant and generate budget.v1 config.
        if (commitment.Budget.AllowPremium)
        {
            Emit("maa.preflight", "preflight", "PREMIUM_SPEND_FORBIDDEN", "allowPremium=true is permanently forbidden.");
            return new BackendExecutionResult(false, false, "PREMIUM_SPEND_FORBIDDEN", "allowPremium=true is permanently forbidden.");
        }

        var budgetDoc = MaaBudgetPayloadBuilder.CreateDocument(intentId, commitment);
        var budgetFilePath = MaaBudgetPayloadBuilder.PersistBudgetV1File(context.WorkspaceRoot, budgetDoc);
        Emit("maa.budget_injected", "preflight", "BUDGET_V1_READY", $"Persisted budget.v1 policy to '{budgetFilePath}'.");

        // 2. Locate MaaFramework native runtime cleanly.
        var runtimeProbe = _sessionFactory.ProbeRuntime(_options.MaaRuntimeDirectory, context.WorkspaceRoot);
        if (!runtimeProbe.Found || string.IsNullOrWhiteSpace(runtimeProbe.RuntimeDirectory))
        {
            var searched = string.Join("; ", runtimeProbe.SearchedDirectories);
            var msg = $"MaaFramework native runtime ({MaaRuntimeLocator.FrameworkFileName}) was not found. Searched: {searched}";
            Emit("maa.preflight", "preflight", "MAA_RUNTIME_NOT_FOUND", msg);
            return new BackendExecutionResult(false, false, "MAA_RUNTIME_NOT_FOUND", msg);
        }

        // 3. Resolve ADB executable.
        var adbPath = _adbPathResolver();
        if (string.IsNullOrWhiteSpace(adbPath))
        {
            const string msg = "ADB executable not found. Configure --adb-path or install Android platform-tools / emulator ADB.";
            Emit("maa.preflight", "preflight", "ADB_NOT_FOUND", msg);
            return new BackendExecutionResult(false, false, "ADB_NOT_FOUND", msg);
        }

        // 4. Resolve target online device.
        var discovery = await _deviceProvider.DiscoverAsync(gracefulCancellationToken).ConfigureAwait(false);
        DeviceInfo? targetDevice;
        if (!string.IsNullOrWhiteSpace(commitment.DeviceId))
        {
            targetDevice = discovery.Devices.FirstOrDefault(d =>
                string.Equals(d.DeviceId, commitment.DeviceId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (targetDevice is null)
            {
                var msg = $"Target device '{commitment.DeviceId}' was not found via ADB discovery.";
                Emit("maa.preflight", "preflight", "DEVICE_NOT_FOUND", msg);
                return new BackendExecutionResult(false, false, "DEVICE_NOT_FOUND", msg);
            }
            if (!targetDevice.Online)
            {
                var msg = $"Target device '{targetDevice.DeviceId}' is offline.";
                Emit("maa.preflight", "preflight", "DEVICE_OFFLINE", msg);
                return new BackendExecutionResult(false, false, "DEVICE_OFFLINE", msg);
            }
        }
        else
        {
            targetDevice = discovery.Devices.FirstOrDefault(d => d.Online);
            if (targetDevice is null)
            {
                const string msg = "No online ADB device was found.";
                Emit("maa.preflight", "preflight", "DEVICE_OFFLINE", msg);
                return new BackendExecutionResult(false, false, "DEVICE_OFFLINE", msg);
            }
        }

        var handle = new ActiveRunHandle();
        _activeRuns[intentId] = handle;

        IMaaNativeSession? session = null;
        IAgentChildProcess? agentProc = null;

        try
        {
            session = _sessionFactory.CreateSession(runtimeProbe.RuntimeDirectory);
            handle.Session = session;

            session.TaskerEvent += nativeEvt =>
            {
                Emit("maa.task_event", "running", "MAA_EVENT", $"{nativeEvt.Message}: {nativeEvt.DetailsJson}");
            };

            var logDir = Path.Combine(context.WorkspaceRoot, "data", "execution", "maa-logs", intentId);
            Directory.CreateDirectory(logDir);
            session.ConfigureGlobal(logDir);

            // 5. Load Maa resource bundles from assets directory.
            var assetsDir = !string.IsNullOrWhiteSpace(_options.AssetsDirectory)
                ? Path.GetFullPath(_options.AssetsDirectory)
                : Path.Combine(context.WorkspaceRoot, "assets");
            var bundlePaths = ResolveResourceBundles(assetsDir);
            if (bundlePaths.Count > 0)
            {
                var loaded = await session.LoadResourcesAsync(bundlePaths, gracefulCancellationToken).ConfigureAwait(false);
                if (!loaded)
                {
                    Emit("maa.resources", "startup", "MAA_RESOURCE_LOAD_FAILED", "Failed to load MaaFramework resource bundles.");
                    return new BackendExecutionResult(false, false, "MAA_RESOURCE_LOAD_FAILED", "Failed to load MaaFramework resource bundles.");
                }
            }

            // 6. Start Python Agent child process inside Windows Job Object if configured/present.
            var agentScript = ResolveAgentScriptPath(context.WorkspaceRoot, assetsDir);
            if (!string.IsNullOrWhiteSpace(agentScript))
            {
                var pythonExe = ResolvePythonExecutable(context.WorkspaceRoot);
                if (string.IsNullOrWhiteSpace(pythonExe))
                {
                    Emit("maa.agent", "startup", "PYTHON_NOT_FOUND", "Python executable not found for Maa Agent.");
                    return new BackendExecutionResult(false, false, "PYTHON_NOT_FOUND", "Python executable not found for Maa Agent.");
                }

                var agentTimeout = _options.AgentConnectTimeout ?? TimeSpan.FromSeconds(20);
                var identifier = session.PrepareAgentClient((int)agentTimeout.TotalMilliseconds);
                var env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["HAA_INTENT_ID"] = intentId,
                    ["HAA_BUDGET_V1_PATH"] = budgetFilePath,
                    ["MAAFW_BINARY_PATH"] = runtimeProbe.RuntimeDirectory
                };

                agentProc = _agentLauncher.Start(
                    pythonExe,
                    agentScript,
                    identifier,
                    Path.GetDirectoryName(agentScript) ?? context.WorkspaceRoot,
                    env,
                    (line, isErr) => Emit(isErr ? "maa.agent_stderr" : "maa.agent_stdout", "agent", isErr ? "AGENT_STDERR" : "AGENT_STDOUT", line));
                handle.AgentProcess = agentProc;

                Emit("maa.agent_started", "startup", "AGENT_STARTED",
                    $"Started Python agent pid={agentProc.ProcessId} jobObject={agentProc.AssignedToJobObject}.");

                var agentConnected = await session.ConnectAgentAsync(agentTimeout, gracefulCancellationToken).ConfigureAwait(false);
                if (!agentConnected)
                {
                    Emit("maa.agent", "startup", "MAA_AGENT_CONNECT_FAILED", "Timed out connecting to Maa Python Agent.");
                    return new BackendExecutionResult(false, false, "MAA_AGENT_CONNECT_FAILED", "Timed out connecting to Maa Python Agent.");
                }
            }

            // 7. Connect ADB controller.
            var connectTimeout = _options.ConnectTimeout ?? TimeSpan.FromSeconds(15);
            var connected = await session.ConnectControllerAsync(
                adbPath,
                targetDevice.DeviceId,
                _options.DisplayShortSide,
                connectTimeout,
                gracefulCancellationToken).ConfigureAwait(false);
            if (!connected)
            {
                var msg = $"Failed to connect MaaAdbController to device '{targetDevice.DeviceId}'.";
                Emit("maa.controller", "startup", "MAA_CONTROLLER_CONNECT_FAILED", msg);
                return new BackendExecutionResult(false, false, "MAA_CONTROLLER_CONNECT_FAILED", msg);
            }

            Emit("maa.controller_connected", "startup", "CONTROLLER_CONNECTED",
                $"Connected MaaFramework ({session.FrameworkVersion}) to '{targetDevice.DeviceId}'.");

            // Wire stage-1 graceful cancellation to native PostStop().
            using var gracefulReg = gracefulCancellationToken.Register(() =>
            {
                Emit("maa.graceful_stop", "stopping", "GRACEFUL_POST_STOP", "Graceful stop requested; invoking MaaTaskerPostStop.");
                session.PostStop();
            });

            // 8. Execute each compiled task sequentially with budget.v1 enforced.
            var completedCount = 0;
            foreach (var task in commitment.Tasks)
            {
                if (Volatile.Read(ref handle.ForceStopFlag) != 0)
                {
                    return new BackendExecutionResult(false, true, "FORCE_STOPPED", "Execution force-stopped.");
                }
                if (gracefulCancellationToken.IsCancellationRequested)
                {
                    return new BackendExecutionResult(false, true, "STOPPED_GRACEFULLY", "Execution stopped gracefully before next task.");
                }

                var overrideWithBudget = MaaBudgetPayloadBuilder.EnsurePipelineBudgetOverride(task.PipelineOverrideJson, commitment.Budget);
                Emit("maa.task_started", "running", "TASK_STARTED", $"Starting task '{task.Entry}' ({task.Name}).");

                var runTask = session.RunTaskAsync(task.Entry, overrideWithBudget, gracefulCancellationToken);
                var winner = await Task.WhenAny(runTask, handle.ForceStopSignal.Task).ConfigureAwait(false);
                if (winner == handle.ForceStopSignal.Task || Volatile.Read(ref handle.ForceStopFlag) != 0)
                {
                    return new BackendExecutionResult(false, true, "FORCE_STOPPED", $"Force-stopped during task '{task.Entry}'.");
                }

                var taskRes = await runTask.ConfigureAwait(false);
                if (taskRes.Status == MaaStatus.Cancelled || gracefulCancellationToken.IsCancellationRequested)
                {
                    Emit("maa.task_stopped", "stopping", "STOPPED_GRACEFULLY", $"Task '{task.Entry}' stopped gracefully.");
                    return new BackendExecutionResult(false, true, "STOPPED_GRACEFULLY", $"Task '{task.Entry}' stopped gracefully.");
                }

                if (!taskRes.Succeeded)
                {
                    Emit("maa.task_failed", "running", "MAA_TASK_FAILED", $"Task '{task.Entry}' failed: {taskRes.Message}");
                    return new BackendExecutionResult(false, false, "MAA_TASK_FAILED", $"Task '{task.Entry}' failed ({taskRes.Status}): {taskRes.Message}");
                }

                completedCount++;
                Emit("maa.task_completed", "running", "TASK_COMPLETED", $"Completed task '{task.Entry}' ({completedCount}/{commitment.Tasks.Count}).");
            }

            return new BackendExecutionResult(
                Succeeded: true,
                Stopped: false,
                ReasonCode: "COMPLETED",
                Message: $"Executed {completedCount} MaaFramework task(s) on '{targetDevice.DeviceId}'.");
        }
        catch (OperationCanceledException)
        {
            var forced = Volatile.Read(ref handle.ForceStopFlag) != 0;
            return new BackendExecutionResult(
                Succeeded: false,
                Stopped: true,
                ReasonCode: forced ? "FORCE_STOPPED" : "STOPPED_GRACEFULLY",
                Message: forced ? "Execution force-stopped." : "Execution cancelled gracefully.");
        }
        finally
        {
            _activeRuns.TryRemove(intentId, out _);

            if (session is not null)
            {
                try { session.DisconnectAgent(); } catch { }
                try { session.Dispose(); } catch { }
            }

            if (agentProc is not null)
            {
                try
                {
                    if (!agentProc.HasExited)
                        await agentProc.WaitForExitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch { }
                try { agentProc.Dispose(); } catch { }
            }
        }
    }

    public Task ForceStopAsync(string intentId, CancellationToken cancellationToken = default)
    {
        if (!_activeRuns.TryGetValue(intentId, out var handle))
            return Task.CompletedTask;

        Interlocked.Exchange(ref handle.ForceStopFlag, 1);

        try { handle.Session?.PostStop(); } catch { }
        try { handle.Session?.DisconnectAgent(); } catch { }
        try { handle.AgentProcess?.ForceKillTree(); } catch { }

        handle.ForceStopSignal.TrySetResult(true);
        return Task.CompletedTask;
    }

    private static IReadOnlyList<string> ResolveResourceBundles(string assetsDir)
    {
        var bundles = new List<string>();
        var baseDir = Path.Combine(assetsDir, "resource", "base");
        if (Directory.Exists(baseDir))
            bundles.Add(baseDir);
        else if (Directory.Exists(Path.Combine(assetsDir, "resource")))
            bundles.Add(Path.Combine(assetsDir, "resource"));
        return bundles;
    }

    private string? ResolveAgentScriptPath(string workspaceRoot, string assetsDir)
    {
        if (!string.IsNullOrWhiteSpace(_options.AgentScriptPath))
            return File.Exists(_options.AgentScriptPath) ? Path.GetFullPath(_options.AgentScriptPath) : null;

        var candidates = new[]
        {
            Path.Combine(assetsDir, "agent", "main.py"),
            Path.Combine(workspaceRoot, "agent", "main.py")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private string? ResolvePythonExecutable(string workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(_options.PythonExecutable) && File.Exists(_options.PythonExecutable))
            return Path.GetFullPath(_options.PythonExecutable);

        var candidates = new[]
        {
            Path.Combine(workspaceRoot, ".venv", "Scripts", "python.exe"),
            Path.Combine(workspaceRoot, "python", "python.exe")
        };
        var found = candidates.FirstOrDefault(File.Exists);
        if (found is not null)
            return found;

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        var pyName = OperatingSystem.IsWindows() ? "python.exe" : "python3";
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), pyName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }
}
