using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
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
    TimeSpan? AgentConnectTimeout = null,
    string? ResourceName = null,
    string? AgentBinaryDirectory = null,
    bool UseTcpAgent = true,
    string? PreferredAgentIdentifier = null,
    string AgentMode = "auto",
    string NativeHandlersMode = "auto",
    string? ScreencapMethods = null,
    string? InputMethods = null,
    string? EmulatorType = null,
    string? EmulatorPath = null,
    int? EmulatorIndex = null,
    string? ControllerConfig = null,
    bool NoEmulatorExtras = false,
    bool AutoLaunchEmulator = false,
    bool WaitForDevice = false,
    string? AdbConnectTarget = null,
    TimeSpan? BootTimeout = null,
    string? TaskFailureRecoveryEntry = null,
    string? TaskFailureRecoveryPipelineOverride = "{}")
{
    public static string NormalizeAgentMode(string? raw)
    {
        var mode = string.IsNullOrWhiteSpace(raw) ? "auto" : raw.Trim().ToLowerInvariant();
        if (mode is "auto" or "required" or "disabled")
            return mode;
        throw new ArgumentException($"Unsupported --agent-mode '{raw}'. Expected 'auto', 'required', or 'disabled'.", nameof(raw));
    }
}

public sealed record MaaNativeEvent(string Message, string DetailsJson);

public sealed record MaaNativeTaskResult(bool Succeeded, MaaStatus Status, string Message);

public sealed record MaaCapturedFrameInfo(int Width, int Height, int Channels, int ByteCount);

public sealed record MaaResourceBundleResolution(
    IReadOnlyList<string> BundlePaths,
    string? ResourceName,
    string? ErrorMessage);

public interface IMaaNativeSession : IDisposable
{
    string FrameworkVersion { get; }
    bool IsConnected { get; }
    bool IsResourceLoaded { get; }
    bool IsTaskerInited { get; }
    bool IsAgentConnected { get; }
    event Action<MaaNativeEvent>? TaskerEvent;
    void ConfigureGlobal(string logDir);
    int RegisterCustomHandlers(MaaCustomHandlerRegistry registry);
    int RegisterCustomHandlers(MaaCustomHandlerRegistry registry, string? sessionKey) => RegisterCustomHandlers(registry);
    Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct);
    Task<bool> ConnectControllerAsync(
        string adbPath,
        string deviceAddress,
        int displayShortSide,
        TimeSpan timeout,
        CancellationToken ct,
        string? agentBinaryPath = null);
    Task<bool> ConnectControllerAsync(
        string adbPath,
        string deviceAddress,
        int displayShortSide,
        TimeSpan timeout,
        CancellationToken ct,
        string? agentBinaryPath,
        MaaConnectOptions? connectOptions)
        => ConnectControllerAsync(adbPath, deviceAddress, displayShortSide, timeout, ct, agentBinaryPath);
    Task<MaaCapturedFrameInfo?> CaptureScreenAsync(TimeSpan timeout, CancellationToken ct);
    (int Width, int Height)? GetResolution();
    string? GetDeviceUuid();
    string PrepareAgentClient(int timeoutMs, bool useTcp = true, string? preferredIdentifier = null);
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
    internal sealed class TaskerEventSinkState(
        Action<MaaNativeEvent> onEvent,
        Func<MaaNativeCallbackException, bool>? onException = null)
    {
        private int _active = 1;
        public bool IsActive => Volatile.Read(ref _active) != 0;
        public Func<MaaNativeCallbackException, bool>? OnException { get; } = onException;
        public void Deactivate() => Interlocked.Exchange(ref _active, 0);
        public void Dispatch(MaaNativeEvent evt) => onEvent(evt);
    }

    internal sealed class NativeTeardownOps
    {
        public Action<nint> TaskerPostStop { get; init; } = static h => MaaNativeInterop.MaaTaskerPostStop(h);
        public Action<nint, long> TaskerRemoveSink { get; init; } = static (h, id) => MaaNativeInterop.MaaTaskerRemoveSink(h, id);
        public Action<nint> TaskerDestroy { get; init; } = static h => MaaNativeInterop.MaaTaskerDestroy(h);
        public Action<nint> AgentDisconnect { get; init; } = static h => MaaNativeInterop.MaaAgentClientDisconnect(h);
        public Action<nint> AgentDestroy { get; init; } = static h => MaaNativeInterop.MaaAgentClientDestroy(h);
        public Action<nint> ControllerDestroy { get; init; } = static h => MaaNativeInterop.MaaControllerDestroy(h);
        public Action<nint> ResourceDestroy { get; init; } = static h => MaaNativeInterop.MaaResourceDestroy(h);
    }

    private readonly object _lock = new();
    private readonly NativeTeardownOps _teardownOps;
    private readonly Func<MaaCustomHandlerRegistry, nint, string?, MaaNativeCustomHandlerBinding> _attachCustomHandlers;
    private readonly List<MaaNativeCustomHandlerBinding> _lateUnregisteredBindings = [];
    private int _activeHandlerRegistrations;
    private nint _resource;
    private nint _controller;
    private nint _tasker;
    private nint _agentClient;
    private Task<bool>? _activeAgentConnectTask;
    private bool _controllerBound;
    private bool _controllerSinkRegistered;
    private long _sinkId;
    private readonly TaskerEventSinkState _eventSinkState;
    private GCHandle _eventSinkPin;
    private MaaNativeCustomHandlerBinding? _customHandlerBinding;
    private bool _disposed;

    internal bool HasAllocatedEventSinkPin
    {
        get
        {
            lock (_lock)
                return _eventSinkPin.IsAllocated;
        }
    }

    internal nint EventSinkTransArg
    {
        get
        {
            lock (_lock)
                return _eventSinkPin.IsAllocated ? GCHandle.ToIntPtr(_eventSinkPin) : nint.Zero;
        }
    }

    public string FrameworkVersion => MaaNativeInterop.GetVersionString();

    public bool IsConnected
    {
        get
        {
            nint ctrl;
            lock (_lock)
                ctrl = _controller;
            return !_disposed && ctrl != nint.Zero && MaaNativeInterop.MaaControllerConnected(ctrl) != 0;
        }
    }

    public bool IsResourceLoaded
    {
        get
        {
            nint res;
            lock (_lock)
                res = _resource;
            return !_disposed && res != nint.Zero && MaaNativeInterop.MaaResourceLoaded(res) != 0;
        }
    }

    public bool IsTaskerInited
    {
        get
        {
            nint tasker;
            lock (_lock)
                tasker = _tasker;
            return !_disposed && tasker != nint.Zero && MaaNativeInterop.MaaTaskerInited(tasker) != 0;
        }
    }

    public bool IsAgentConnected
    {
        get
        {
            nint client;
            lock (_lock)
                client = _agentClient;
            return !_disposed && client != nint.Zero && MaaNativeInterop.MaaAgentClientConnected(client) != 0;
        }
    }

    public event Action<MaaNativeEvent>? TaskerEvent;
    public event Action<MaaNativeCallbackException>? CallbackException;

    private bool TryDispatchCallbackException(MaaNativeCallbackException info)
    {
        var handler = CallbackException;
        if (handler is null)
            return false;
        handler(info);
        return true;
    }

    public NativeMaaSessionAdapter()
    {
        _teardownOps = new NativeTeardownOps();
        _attachCustomHandlers = static (reg, res, sk) => reg.AttachToResource(res, sk);
        _resource = MaaNativeInterop.MaaResourceCreate();
        if (_resource == nint.Zero)
            throw new InvalidOperationException("Failed to create MaaResource.");

        // Shipped bundles carry no DirectML runtime, so pin MaaFramework's ONNX inference to CPU.
        // Auto would probe the DirectML execution provider on every resource load and log a
        // failed-append error before falling back; GPU OCR acceleration comes from the
        // HAA32-multi bridge (opt-in HAA_OCR_CUDA), not from MaaFramework.
        MaaNativeInterop.SetResourceIntOption(
            _resource,
            MaaResOption.InferenceExecutionProvider,
            (int)MaaInferenceExecutionProvider.CPU);

        _tasker = MaaNativeInterop.MaaTaskerCreate();
        if (_tasker == nint.Zero)
        {
            MaaNativeInterop.MaaResourceDestroy(_resource);
            _resource = nint.Zero;
            throw new InvalidOperationException("Failed to create MaaTasker.");
        }

        _eventSinkState = new TaskerEventSinkState(evt => TaskerEvent?.Invoke(evt), TryDispatchCallbackException);
        _eventSinkPin = GCHandle.Alloc(_eventSinkState, GCHandleType.Normal);
        try
        {
            _sinkId = MaaNativeInterop.MaaTaskerAddSink(
                _tasker,
                GetTaskerEventCallbackPointer(),
                GCHandle.ToIntPtr(_eventSinkPin));
            MaaNativeInterop.MaaTaskerBindResource(_tasker, _resource);
        }
        catch
        {
            _eventSinkState.Deactivate();
            if (_sinkId != 0)
            {
                try { MaaNativeInterop.MaaTaskerRemoveSink(_tasker, _sinkId); } catch { }
                _sinkId = 0;
            }
            try { MaaNativeInterop.MaaTaskerDestroy(_tasker); } catch { }
            try { MaaNativeInterop.MaaResourceDestroy(_resource); } catch { }
            _tasker = nint.Zero;
            _resource = nint.Zero;
            if (_eventSinkPin.IsAllocated)
                _eventSinkPin.Free();
            _eventSinkPin = default;
            throw;
        }
    }

    internal NativeMaaSessionAdapter(
        nint resourceHandle,
        nint taskerHandle,
        nint controllerHandle,
        nint agentClientHandle,
        long sinkId,
        MaaNativeCustomHandlerBinding? customHandlerBinding,
        NativeTeardownOps teardownOps,
        Func<MaaCustomHandlerRegistry, nint, string?, MaaNativeCustomHandlerBinding>? attachCustomHandlers = null,
        bool controllerBound = false)
    {
        _teardownOps = teardownOps ?? throw new ArgumentNullException(nameof(teardownOps));
        _attachCustomHandlers = attachCustomHandlers ?? (static (reg, res, sk) => reg.AttachToResource(res, sk));
        _resource = resourceHandle;
        _tasker = taskerHandle;
        _controller = controllerHandle;
        _agentClient = agentClientHandle;
        _sinkId = sinkId;
        _controllerBound = controllerBound;
        _customHandlerBinding = customHandlerBinding;
        _eventSinkState = new TaskerEventSinkState(evt => TaskerEvent?.Invoke(evt), TryDispatchCallbackException);
        _eventSinkPin = GCHandle.Alloc(_eventSinkState, GCHandleType.Normal);
    }

    public static unsafe nint GetTaskerEventCallbackPointer()
    {
        delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void> ptr = &OnNativeTaskerEvent;
        return (nint)ptr;
    }

    internal static unsafe void InvokeTaskerEventForTesting(
        nint handle,
        nint messageUtf8,
        nint detailsJsonUtf8,
        nint transArg)
    {
        var fn = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)GetTaskerEventCallbackPointer();
        fn(handle, messageUtf8, detailsJsonUtf8, transArg);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeTaskerEvent(
        nint handle,
        nint messageUtf8,
        nint detailsJsonUtf8,
        nint transArg)
    {
        TaskerEventSinkState? state = null;
        var msg = "";

        try
        {
            if (transArg == nint.Zero)
                return;

            var pin = GCHandle.FromIntPtr(transArg);
            if (!pin.IsAllocated || pin.Target is not TaskerEventSinkState resolvedState || !resolvedState.IsActive)
                return;

            state = resolvedState;
            msg = messageUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(messageUtf8) ?? "" : "";
            var details = detailsJsonUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(detailsJsonUtf8) ?? "{}" : "{}";
            state.Dispatch(new MaaNativeEvent(msg, details));
        }
        catch (Exception ex)
        {
            MaaCustomHandlerRegistry.ReportNativeCallbackException(
                state?.OnException,
                new MaaNativeCallbackException(
                    CallbackKind: "tasker_event",
                    HandlerName: msg,
                    NodeName: msg,
                    TaskId: 0,
                    SessionKey: null,
                    ExceptionType: ex.GetType().FullName ?? ex.GetType().Name,
                    Message: ex.Message,
                    Exception: ex));
            // Never let managed exceptions cross native callback boundary.
        }
    }

    public void ConfigureGlobal(string logDir)
    {
        ThrowIfDisposed();
        if (!string.IsNullOrWhiteSpace(logDir))
            MaaNativeInterop.SetGlobalLogDir(logDir);
    }

    public int RegisterCustomHandlers(MaaCustomHandlerRegistry registry)
        => RegisterCustomHandlers(registry, sessionKey: null);

    private void RetireBinding(MaaNativeCustomHandlerBinding? binding)
    {
        if (binding is null)
            return;

        try { binding.UnregisterHandlers(); } catch { }
        lock (_lock)
        {
            _lateUnregisteredBindings.Add(binding);
        }
    }

    public int RegisterCustomHandlers(MaaCustomHandlerRegistry registry, string? sessionKey)
    {
        ArgumentNullException.ThrowIfNull(registry);

        nint res;
        MaaNativeCustomHandlerBinding? oldBinding;
        lock (_lock)
        {
            ThrowIfDisposed();
            res = _resource;
            oldBinding = _customHandlerBinding;
            _customHandlerBinding = null;
            _activeHandlerRegistrations++;
        }

        MaaNativeCustomHandlerBinding? displacedBinding = null;
        try
        {
            RetireBinding(oldBinding);

            if (registry.Count == 0 || res == nint.Zero)
                return 0;

            var binding = _attachCustomHandlers(registry, res, sessionKey);

            var disposedConcurrently = false;
            lock (_lock)
            {
                if (_disposed)
                {
                    disposedConcurrently = true;
                }
                else
                {
                    displacedBinding = _customHandlerBinding;
                    _customHandlerBinding = binding;
                }
            }

            if (disposedConcurrently)
            {
                // Dispose() is blocked waiting for _activeHandlerRegistrations == 0 before
                // calling ResourceDestroy(res), so res is still alive. Perform phase 1
                // (UnregisterHandlers) now outside _lock, then hand the binding to Dispose()
                // so phase 2 (ReleasePins) executes strictly after ResourceDestroy(res).
                RetireBinding(binding);
                ThrowIfDisposed();
            }

            RetireBinding(displacedBinding);
            return binding.RegisteredActionCount + binding.RegisteredRecognitionCount;
        }
        finally
        {
            lock (_lock)
            {
                _activeHandlerRegistrations--;
                if (_activeHandlerRegistrations == 0)
                    Monitor.PulseAll(_lock);
            }
        }
    }

    public async Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct)
    {
        ThrowIfDisposed();
        MaaNativeInterop.MaaResourceClear(_resource);
        foreach (var path in bundlePaths)
        {
            ct.ThrowIfCancellationRequested();
            var id = MaaNativeInterop.MaaResourcePostBundle(_resource, path);
            if (id == 0)
                return false;
            var status = await WaitJobAsync(() => MaaNativeInterop.MaaResourceStatus(_resource, id), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (status == MaaStatus.Cancelled && ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            if (status != MaaStatus.Succeeded)
                return false;
        }
        return MaaNativeInterop.MaaResourceLoaded(_resource) != 0;
    }

    public Task<bool> ConnectControllerAsync(
        string adbPath,
        string deviceAddress,
        int displayShortSide,
        TimeSpan timeout,
        CancellationToken ct,
        string? agentBinaryPath = null)
        => ConnectControllerAsync(adbPath, deviceAddress, displayShortSide, timeout, ct, agentBinaryPath, connectOptions: null);

    public async Task<bool> ConnectControllerAsync(
        string adbPath,
        string deviceAddress,
        int displayShortSide,
        TimeSpan timeout,
        CancellationToken ct,
        string? agentBinaryPath,
        MaaConnectOptions? connectOptions)
    {
        ThrowIfDisposed();
        DestroyController();

        var screencapMethods = connectOptions?.ScreencapMethods ?? MaaAdbScreencapMethods.Default;
        var inputMethods = connectOptions?.InputMethods ?? MaaAdbInputMethods.Default;
        var configJson = string.IsNullOrWhiteSpace(connectOptions?.ControllerConfigJson)
            ? "{}"
            : connectOptions.ControllerConfigJson;

        var ctrl = MaaNativeInterop.MaaAdbControllerCreate(
            adbPath,
            deviceAddress,
            screencapMethods,
            inputMethods,
            configJson,
            agentBinaryPath ?? "");

        if (ctrl == nint.Zero)
            return false;

        lock (_lock)
        {
            if (_disposed)
            {
                MaaNativeInterop.MaaControllerDestroy(ctrl);
                return false;
            }
            _controller = ctrl;
            _controllerBound = false;
            _controllerSinkRegistered = false;
        }

        if (displayShortSide > 0)
            MaaNativeInterop.SetControllerIntOption(ctrl, MaaCtrlOption.ScreenshotTargetShortSide, displayShortSide);

        var connId = MaaNativeInterop.MaaControllerPostConnection(ctrl);
        if (connId == 0)
            return false;

        var status = await WaitJobAsync(() => MaaNativeInterop.MaaControllerStatus(ctrl, connId), timeout, ct).ConfigureAwait(false);
        if (status == MaaStatus.Cancelled && ct.IsCancellationRequested)
            ct.ThrowIfCancellationRequested();
        if (status != MaaStatus.Succeeded || MaaNativeInterop.MaaControllerConnected(ctrl) == 0)
            return false;

        lock (_lock)
        {
            if (_disposed || _controller != ctrl)
                return false;
            if (_tasker != nint.Zero)
                MaaNativeInterop.MaaTaskerBindController(_tasker, ctrl);
            _controllerBound = true;
            if (_agentClient != nint.Zero && !_controllerSinkRegistered)
            {
                MaaNativeInterop.MaaAgentClientRegisterControllerSink(_agentClient, ctrl);
                _controllerSinkRegistered = true;
            }
        }
        return true;
    }

    public async Task<MaaCapturedFrameInfo?> CaptureScreenAsync(TimeSpan timeout, CancellationToken ct)
    {
        ThrowIfDisposed();
        nint ctrl;
        lock (_lock)
            ctrl = _controller;

        if (ctrl == nint.Zero || MaaNativeInterop.MaaControllerConnected(ctrl) == 0)
            return null;

        var capId = MaaNativeInterop.MaaControllerPostScreencap(ctrl);
        if (capId == 0)
            return null;

        var status = await WaitJobAsync(() => MaaNativeInterop.MaaControllerStatus(ctrl, capId), timeout, ct).ConfigureAwait(false);
        if (status == MaaStatus.Cancelled && ct.IsCancellationRequested)
            ct.ThrowIfCancellationRequested();
        if (status != MaaStatus.Succeeded)
            return null;

        var imgBuf = MaaNativeInterop.MaaImageBufferCreate();
        if (imgBuf == nint.Zero)
            return null;

        try
        {
            if (MaaNativeInterop.MaaControllerCachedImage(ctrl, imgBuf) == 0)
                return null;
            if (MaaNativeInterop.MaaImageBufferIsEmpty(imgBuf) != 0)
                return null;

            var width = MaaNativeInterop.MaaImageBufferWidth(imgBuf);
            var height = MaaNativeInterop.MaaImageBufferHeight(imgBuf);
            var channels = MaaNativeInterop.MaaImageBufferChannels(imgBuf);
            var rawPtr = MaaNativeInterop.MaaImageBufferGetRawData(imgBuf);
            if (width <= 0 || height <= 0 || channels <= 0 || rawPtr == nint.Zero)
                return null;

            var byteCount = checked(width * height * channels);
            return new MaaCapturedFrameInfo(width, height, channels, byteCount);
        }
        finally
        {
            MaaNativeInterop.MaaImageBufferDestroy(imgBuf);
        }
    }

    public (int Width, int Height)? GetResolution()
    {
        nint ctrl;
        lock (_lock)
            ctrl = _controller;
        if (_disposed || ctrl == nint.Zero)
            return null;
        return MaaNativeInterop.MaaControllerGetResolution(ctrl, out var w, out var h) != 0
            ? (w, h)
            : null;
    }

    public string? GetDeviceUuid()
    {
        nint ctrl;
        lock (_lock)
            ctrl = _controller;
        if (_disposed || ctrl == nint.Zero)
            return null;

        var buf = MaaNativeInterop.MaaStringBufferCreate();
        if (buf == nint.Zero)
            return null;
        try
        {
            if (MaaNativeInterop.MaaControllerGetUuid(ctrl, buf) == 0)
                return null;
            var uuid = MaaNativeInterop.ReadStringBuffer(buf);
            return string.IsNullOrWhiteSpace(uuid) ? null : uuid.Trim();
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(buf);
        }
    }

    public string PrepareAgentClient(int timeoutMs, bool useTcp = true, string? preferredIdentifier = null)
    {
        ThrowIfDisposed();
        DestroyAgentClient();

        nint client;
        if (useTcp)
        {
            client = MaaNativeInterop.MaaAgentClientCreateTcp(0);
        }
        else if (!string.IsNullOrWhiteSpace(preferredIdentifier))
        {
            var idBuf = MaaNativeInterop.MaaStringBufferCreate();
            try
            {
                MaaNativeInterop.MaaStringBufferSet(idBuf, preferredIdentifier.Trim());
                client = MaaNativeInterop.MaaAgentClientCreateV2(idBuf);
            }
            finally
            {
                MaaNativeInterop.MaaStringBufferDestroy(idBuf);
            }
        }
        else
        {
            client = MaaNativeInterop.MaaAgentClientCreateV2(nint.Zero);
        }

        if (client == nint.Zero)
            throw new InvalidOperationException("Failed to create MaaAgentClient.");

        MaaNativeInterop.MaaAgentClientSetTimeout(client, Math.Max(1000, timeoutMs));
        MaaNativeInterop.MaaAgentClientBindResource(client, _resource);
        MaaNativeInterop.MaaAgentClientRegisterResourceSink(client, _resource);
        MaaNativeInterop.MaaAgentClientRegisterTaskerSink(client, _tasker);

        lock (_lock)
        {
            if (_disposed)
            {
                MaaNativeInterop.MaaAgentClientDestroy(client);
                ThrowIfDisposed();
            }
            _agentClient = client;
            _controllerSinkRegistered = false;
            if (_controller != nint.Zero && _controllerBound)
            {
                MaaNativeInterop.MaaAgentClientRegisterControllerSink(client, _controller);
                _controllerSinkRegistered = true;
            }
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
        Task<bool> connectTask;
        lock (_lock)
        {
            ThrowIfDisposed();
            client = _agentClient;
            if (client == nint.Zero)
                return false;

            MaaNativeInterop.MaaAgentClientSetTimeout(client, (long)Math.Max(1000, timeout.TotalMilliseconds));
            connectTask = Task.Run(() => MaaNativeInterop.MaaAgentClientConnect(client) != 0);
            _activeAgentConnectTask = connectTask;
        }

        try
        {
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
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeAgentConnectTask, connectTask))
                    _activeAgentConnectTask = null;
            }
        }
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
        nint tasker;
        lock (_lock)
        {
            ThrowIfDisposed();
            tasker = _tasker;
        }
        if (tasker == nint.Zero)
            return new MaaNativeTaskResult(false, MaaStatus.Invalid, $"MaaTasker is not available for '{entry}'.");

        var taskId = MaaNativeInterop.MaaTaskerPostTask(tasker, entry, string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson);
        if (taskId == 0)
            return new MaaNativeTaskResult(false, MaaStatus.Invalid, $"MaaTaskerPostTask failed for '{entry}'.");

        using var reg = ct.Register(PostStop);
        var status = await WaitJobAsync(
            () =>
            {
                lock (_lock)
                {
                    if (_disposed || _tasker != tasker)
                        return MaaStatus.Cancelled;
                    return MaaNativeInterop.MaaTaskerStatus(tasker, taskId);
                }
            },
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

    internal void DestroyController()
    {
        nint oldCtrl;
        nint oldTasker = nint.Zero;
        long oldSink = 0;
        lock (_lock)
        {
            oldCtrl = _controller;
            _controller = nint.Zero;
            if (_tasker != nint.Zero && _controllerBound)
            {
                oldTasker = _tasker;
                _tasker = nint.Zero;
                oldSink = _sinkId;
                _sinkId = 0;
            }
            _controllerBound = false;
            _controllerSinkRegistered = false;
        }
        if (oldTasker != nint.Zero)
        {
            try { _teardownOps.TaskerPostStop(oldTasker); } catch { }
            if (oldSink != 0)
            {
                try { _teardownOps.TaskerRemoveSink(oldTasker, oldSink); } catch { }
            }
            try { _teardownOps.TaskerDestroy(oldTasker); } catch { }
        }
        if (oldCtrl != nint.Zero)
            _teardownOps.ControllerDestroy(oldCtrl);
    }

    private void DestroyAgentClient()
    {
        nint client;
        Task<bool>? connectTask;
        lock (_lock)
        {
            client = _agentClient;
            _agentClient = nint.Zero;
            connectTask = _activeAgentConnectTask;
            _controllerSinkRegistered = false;
        }
        if (client != nint.Zero)
        {
            try { MaaNativeInterop.MaaAgentClientDisconnect(client); } catch { }
            if (connectTask is not null && !connectTask.IsCompleted)
            {
                try { connectTask.GetAwaiter().GetResult(); } catch { }
            }
            lock (_lock)
            {
                if (ReferenceEquals(_activeAgentConnectTask, connectTask))
                    _activeAgentConnectTask = null;
            }
            try { MaaNativeInterop.MaaAgentClientDestroy(client); } catch { }
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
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
        Task<bool>? connectTask;
        MaaNativeCustomHandlerBinding? customHandlerBinding;
        GCHandle eventSinkPin;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _eventSinkState.Deactivate();
            res = _resource; _resource = nint.Zero;
            ctrl = _controller; _controller = nint.Zero;
            tasker = _tasker; _tasker = nint.Zero;
            client = _agentClient; _agentClient = nint.Zero;
            connectTask = _activeAgentConnectTask;
            customHandlerBinding = _customHandlerBinding;
            _customHandlerBinding = null;
            _controllerBound = false;
            _controllerSinkRegistered = false;
            sinkId = _sinkId; _sinkId = 0;
            eventSinkPin = _eventSinkPin;
        }

        // Strict teardown order:
        // 1. Disconnect agent client first so any active remote RPC unblocks before TaskerDestroy joins workers.
        if (client != nint.Zero)
        {
            try { _teardownOps.AgentDisconnect(client); } catch { }
        }

        // 2. Stop tasker, remove event sink, and destroy tasker so all native worker threads exit.
        if (tasker != nint.Zero)
        {
            try { _teardownOps.TaskerPostStop(tasker); } catch { }
            if (sinkId != 0)
            {
                try { _teardownOps.TaskerRemoveSink(tasker, sinkId); } catch { }
            }
            try { _teardownOps.TaskerDestroy(tasker); } catch { }
        }

        // 3. Await pending connect task and destroy MaaAgentClient.
        if (client != nint.Zero)
        {
            if (connectTask is not null && !connectTask.IsCompleted)
            {
                try { connectTask.GetAwaiter().GetResult(); } catch { }
            }
            try { _teardownOps.AgentDestroy(client); } catch { }
        }

        // 3. Destroy MaaController.
        if (ctrl != nint.Zero)
        {
            try { _teardownOps.ControllerDestroy(ctrl); } catch { }
        }

        // 4. Wait for any in-flight RegisterCustomHandlers calls to finish attaching and
        // running phase 1 (UnregisterHandlers) before we destroy MaaResource.
        List<MaaNativeCustomHandlerBinding>? lateBindings = null;
        lock (_lock)
        {
            while (_activeHandlerRegistrations > 0)
                Monitor.Wait(_lock);
            if (_lateUnregisteredBindings.Count > 0)
            {
                lateBindings = [.. _lateUnregisteredBindings];
                _lateUnregisteredBindings.Clear();
            }
        }

        // 5. Unregister custom handlers from MaaResource (phase 1) before destroying MaaResource.
        if (customHandlerBinding is not null)
        {
            try { customHandlerBinding.UnregisterHandlers(); } catch { }
        }

        // 6. Destroy MaaResource.
        if (res != nint.Zero)
        {
            try { _teardownOps.ResourceDestroy(res); } catch { }
        }

        // 7. Release all GCHandle pins only after native tasker and resource are fully destroyed.
        if (customHandlerBinding is not null)
        {
            try { customHandlerBinding.ReleasePins(); } catch { }
        }

        if (lateBindings is not null)
        {
            foreach (var lateBinding in lateBindings)
            {
                try { lateBinding.ReleasePins(); } catch { }
            }
        }

        if (eventSinkPin.IsAllocated)
            eventSinkPin.Free();
        lock (_lock)
        {
            _eventSinkPin = default;
        }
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
public sealed class MaaExecutionBackend : IExecutionBackend, IDisposable
{
    private sealed class ActiveRunHandle
    {
        public IMaaNativeSession? Session { get; set; }
        public IAgentChildProcess? AgentProcess { get; set; }
        public int ForceStopFlag;
        public CancellationTokenSource ForceStopCts { get; } = new();
        public TaskCompletionSource<bool> ForceStopSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static readonly TimeSpan DefaultForceStopDrainTimeout = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan DefaultTaskFailureRecoveryTimeout = TimeSpan.FromSeconds(35);

    private readonly MaaBackendOptions _options;
    private readonly IDeviceProvider _deviceProvider;
    private readonly Func<string?> _adbPathResolver;
    private readonly IMaaNativeSessionFactory _sessionFactory;
    private readonly IAgentChildProcessLauncher _agentLauncher;
    private readonly MaaCustomHandlerRegistry? _customHandlers;
    private readonly IMaaRunSessionLifecycle? _sessionLifecycle;
    private readonly TimeSpan _forceStopDrainTimeout;
    private readonly IAdbCommandRunner _adbCommandRunner;
    private readonly IAdbEnvironment _adbEnvironment;
    private readonly IEmulatorLauncher _emulatorLauncher;
    private readonly TimeSpan? _bootPollInterval;
    private readonly Func<string, int, int?>? _ldPlayerPidResolver;
    private readonly ConcurrentDictionary<string, ActiveRunHandle> _activeRuns = new(StringComparer.Ordinal);
    private int _disposed;

    public event Action<EngineEvent>? EventEmitted;

    public MaaExecutionBackend(
        MaaBackendOptions? options = null,
        IDeviceProvider? deviceProvider = null,
        IMaaNativeSessionFactory? sessionFactory = null,
        IAgentChildProcessLauncher? agentLauncher = null,
        Func<string?>? adbPathResolver = null,
        MaaCustomHandlerRegistry? customHandlers = null,
        IMaaRunSessionLifecycle? sessionLifecycle = null,
        TimeSpan? forceStopDrainTimeout = null,
        IAdbCommandRunner? adbCommandRunner = null,
        IAdbEnvironment? adbEnvironment = null,
        IEmulatorLauncher? emulatorLauncher = null,
        TimeSpan? bootPollInterval = null,
        Func<string, int, int?>? ldPlayerPidResolver = null)
    {
        _options = options ?? new MaaBackendOptions();
        _adbEnvironment = adbEnvironment ?? new DefaultAdbEnvironment();
        _adbCommandRunner = adbCommandRunner ?? new DefaultAdbCommandRunner();
        _emulatorLauncher = emulatorLauncher ?? new DefaultEmulatorLauncher(_adbEnvironment);
        _bootPollInterval = bootPollInterval;
        _ldPlayerPidResolver = ldPlayerPidResolver;

        var defaultAdbProvider = deviceProvider as AdbDeviceProvider
            ?? (deviceProvider is null ? new AdbDeviceProvider(new AdbDeviceProviderOptions(ConfiguredAdbPath: _options.AdbPath), _adbCommandRunner, _adbEnvironment) : null);

        _deviceProvider = deviceProvider ?? defaultAdbProvider!;
        _adbPathResolver = adbPathResolver
            ?? (() => _options.AdbPath is { Length: > 0 } p && File.Exists(p)
                ? Path.GetFullPath(p)
                : defaultAdbProvider?.ResolvePrimaryAdbPath());
        _sessionFactory = sessionFactory ?? new NativeMaaSessionFactory();
        _agentLauncher = agentLauncher ?? new JobObjectAgentProcessLauncher();
        _customHandlers = customHandlers;
        _sessionLifecycle = sessionLifecycle;
        _forceStopDrainTimeout = forceStopDrainTimeout is { } d && d > TimeSpan.Zero
            ? d
            : DefaultForceStopDrainTimeout;
    }

    public async Task<BackendExecutionResult> ExecuteAsync(
        ExecutionContextInfo context,
        CancellationToken gracefulCancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(context);
        var intentId = context.IntentId;
        var commitment = context.Commitment;

        void Emit(string eventType, string stage, string reasonCode, string message, int? taskIndex = null)
        {
            var evt = new EngineEvent(intentId, eventType, stage, reasonCode, message, DateTimeOffset.UtcNow, taskIndex);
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
            const string msg = "ADB executable not found. Configure --adb / --adb-path or install Android platform-tools / emulator ADB.";
            Emit("maa.preflight", "preflight", "ADB_NOT_FOUND", msg);
            return new BackendExecutionResult(false, false, "ADB_NOT_FOUND", msg);
        }

        // 4. Resolve target online device (with optional allowlisted emulator auto-launch and boot readiness wait).
        var discoveredEmulators = _adbEnvironment.DiscoverEmulators(_options.AdbPath ?? adbPath);
        var discovery = await _deviceProvider.DiscoverAsync(gracefulCancellationToken).ConfigureAwait(false);
        DeviceInfo? targetDevice;
        var requestedDeviceId = string.IsNullOrWhiteSpace(commitment.DeviceId) ? null : commitment.DeviceId.Trim();

        if (!string.IsNullOrWhiteSpace(requestedDeviceId))
        {
            targetDevice = discovery.Devices.FirstOrDefault(d =>
                string.Equals(d.DeviceId, requestedDeviceId, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            targetDevice = discovery.Devices.FirstOrDefault(d => d.Online);
        }

        var deviceIsOnline = targetDevice is { Online: true };
        if (!deviceIsOnline && !_options.AutoLaunchEmulator && !_options.WaitForDevice)
        {
            if (!string.IsNullOrWhiteSpace(requestedDeviceId))
            {
                if (targetDevice is null)
                {
                    var msg = $"Target device '{commitment.DeviceId}' was not found via ADB discovery.";
                    Emit("maa.preflight", "preflight", "DEVICE_NOT_FOUND", msg);
                    return new BackendExecutionResult(false, false, "DEVICE_NOT_FOUND", msg);
                }
                var offlineMsg = $"Target device '{targetDevice.DeviceId}' is offline.";
                Emit("maa.preflight", "preflight", "DEVICE_OFFLINE", offlineMsg);
                return new BackendExecutionResult(false, false, "DEVICE_OFFLINE", offlineMsg);
            }
            const string noDeviceMsg = "No online ADB device was found.";
            Emit("maa.preflight", "preflight", "DEVICE_OFFLINE", noDeviceMsg);
            return new BackendExecutionResult(false, false, "DEVICE_OFFLINE", noDeviceMsg);
        }

        if (!deviceIsOnline || _options.WaitForDevice)
        {
            EmulatorKind resolvedKind;
            try
            {
                resolvedKind = MaaConnectOptionsBuilder.ParseEmulatorKind(_options.EmulatorType);
            }
            catch (ArgumentException ex)
            {
                Emit("maa.preflight", "preflight", "INVALID_CONNECT_OPTIONS", ex.Message);
                return new BackendExecutionResult(false, false, "INVALID_CONNECT_OPTIONS", ex.Message);
            }

            if (resolvedKind == EmulatorKind.Unknown)
            {
                resolvedKind = discoveredEmulators.FirstOrDefault(e => e.Kind != EmulatorKind.Unknown)?.Kind
                    ?? MaaConnectOptionsBuilder.InferEmulatorKindFromSerial(requestedDeviceId ?? _options.AdbConnectTarget);
            }

            var emulatorIndex = _options.EmulatorIndex
                ?? MaaConnectOptionsBuilder.InferEmulatorIndex(resolvedKind, requestedDeviceId ?? _options.AdbConnectTarget)
                ?? 0;

            if (!deviceIsOnline && _options.AutoLaunchEmulator)
            {
                Emit("maa.emulator_launch", "preflight", "EMULATOR_LAUNCH_START",
                    $"Launching {resolvedKind} emulator instance {emulatorIndex}.");

                var launchResult = await _emulatorLauncher.LaunchAsync(
                    resolvedKind,
                    emulatorIndex,
                    _options.EmulatorPath,
                    gracefulCancellationToken).ConfigureAwait(false);

                if (!launchResult.Started)
                {
                    Emit("maa.emulator_launch", "preflight", "EMULATOR_LAUNCH_FAILED", launchResult.Message);
                    return new BackendExecutionResult(false, false, "EMULATOR_LAUNCH_FAILED", launchResult.Message);
                }

                Emit("maa.emulator_launch", "preflight", "EMULATOR_LAUNCHED", launchResult.Message);
            }

            var bootProbe = new AndroidBootReadinessProbe(_adbCommandRunner);
            var bootResult = await bootProbe.WaitUntilReadyAsync(
                new AndroidBootReadinessOptions(
                    AdbPath: adbPath,
                    RequestedDeviceId: deviceIsOnline ? targetDevice!.DeviceId : requestedDeviceId,
                    AdbConnectTarget: _options.AdbConnectTarget,
                    EmulatorKind: resolvedKind,
                    EmulatorIndex: emulatorIndex,
                    Timeout: _options.BootTimeout,
                    PollInterval: _bootPollInterval,
                    OnProgress: (evtType, reason, msg) => Emit(evtType, "preflight", reason, msg)),
                gracefulCancellationToken).ConfigureAwait(false);

            if (!bootResult.Ready || string.IsNullOrWhiteSpace(bootResult.DeviceId))
            {
                var reasonCode = bootResult.FailureReasonCode ?? "ANDROID_BOOT_TIMEOUT";
                return new BackendExecutionResult(false, false, reasonCode, bootResult.Message);
            }

            if (!deviceIsOnline)
            {
                targetDevice = new DeviceInfo(
                    DeviceId: bootResult.DeviceId,
                    Name: bootResult.DeviceId,
                    Kind: "adb",
                    Online: true,
                    Resolution: "unknown",
                    CurrentScreenTag: null);
            }
        }

        // 4b. Build MaaAdbController connection options (bitmasks + MuMu/LDPlayer extras or raw JSON override).
        MaaConnectOptions connectOptions;
        try
        {
            connectOptions = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ScreencapMethods: _options.ScreencapMethods,
                InputMethods: _options.InputMethods,
                EmulatorType: _options.EmulatorType,
                EmulatorPath: _options.EmulatorPath,
                EmulatorIndex: _options.EmulatorIndex,
                ControllerConfig: _options.ControllerConfig,
                NoEmulatorExtras: _options.NoEmulatorExtras,
                DeviceAddress: targetDevice!.DeviceId,
                AdbPath: adbPath,
                DiscoveredEmulators: discoveredEmulators,
                LdPlayerPidResolver: _ldPlayerPidResolver));
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException)
        {
            Emit("maa.preflight", "preflight", "INVALID_CONNECT_OPTIONS", ex.Message);
            return new BackendExecutionResult(false, false, "INVALID_CONNECT_OPTIONS", ex.Message);
        }

        // 5. Resolve resource bundles & optional agent script before allocating native handles.
        var assetsDir = !string.IsNullOrWhiteSpace(_options.AssetsDirectory)
            ? Path.GetFullPath(_options.AssetsDirectory)
            : EngineRuntime.ResolveDefaultAssetsDirectory(context.WorkspaceRoot);
        var bundleResolution = ResolveResourceBundles(assetsDir, commitment.LanguageCode, _options.ResourceName);
        if (!string.IsNullOrWhiteSpace(bundleResolution.ErrorMessage))
        {
            Emit("maa.preflight", "preflight", "MAA_RESOURCE_NOT_FOUND", bundleResolution.ErrorMessage);
            return new BackendExecutionResult(false, false, "MAA_RESOURCE_NOT_FOUND", bundleResolution.ErrorMessage);
        }

        var agentMode = MaaBackendOptions.NormalizeAgentMode(_options.AgentMode);
        var recoveryEntry = string.IsNullOrWhiteSpace(_options.TaskFailureRecoveryEntry)
            ? null
            : _options.TaskFailureRecoveryEntry.Trim();
        var recoveryOverride = string.IsNullOrWhiteSpace(_options.TaskFailureRecoveryPipelineOverride)
            ? "{}"
            : _options.TaskFailureRecoveryPipelineOverride;
        var coverage = MaaPipelineHandlerAnalyzer.Analyze(
            bundleResolution.BundlePaths,
            commitment.Tasks,
            _customHandlers,
            recoveryEntry,
            recoveryOverride);

        string? agentScript = null;
        string? pythonExe = null;
        if (string.Equals(agentMode, "disabled", StringComparison.Ordinal))
        {
            if (coverage.MissingHandlers.Count > 0)
            {
                var missingCsv = string.Join(", ", coverage.MissingHandlers);
                var msg = $"Missing required native custom handler(s) under --no-agent / --agent-mode disabled: {missingCsv}.";
                Emit("maa.preflight", "preflight", "MISSING_NATIVE_HANDLERS", msg);
                return new BackendExecutionResult(false, false, "MISSING_NATIVE_HANDLERS", msg);
            }

            if (coverage.HasUncertainCoverage)
            {
                var diagText = coverage.Diagnostics.Count > 0
                    ? string.Join("; ", coverage.Diagnostics)
                    : "Pipeline reachability analysis reported uncertain coverage.";
                var msg = $"Uncertain pipeline handler coverage under --no-agent / --agent-mode disabled: {diagText}";
                Emit("maa.preflight", "preflight", "UNCERTAIN_PIPELINE_COVERAGE", msg);
                return new BackendExecutionResult(false, false, "UNCERTAIN_PIPELINE_COVERAGE", msg);
            }
        }
        else if (string.Equals(agentMode, "auto", StringComparison.Ordinal) && coverage.IsComplete)
        {
            Emit("maa.preflight", "preflight", "ZERO_PYTHON_CUTOVER",
                $"All reachable pipeline custom handlers are covered natively (actions={coverage.RequiredActions.Count}, recognizers={coverage.RequiredRecognizers.Count}); skipping Python agent startup.");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(_options.AgentScriptPath) && !File.Exists(_options.AgentScriptPath))
            {
                var msg = $"Configured agent script not found: '{_options.AgentScriptPath}'.";
                Emit("maa.preflight", "preflight", "AGENT_SCRIPT_NOT_FOUND", msg);
                return new BackendExecutionResult(false, false, "AGENT_SCRIPT_NOT_FOUND", msg);
            }

            agentScript = ResolveAgentScriptPath(context.WorkspaceRoot, assetsDir, _options.AgentScriptPath);
            if (string.IsNullOrWhiteSpace(agentScript))
            {
                if (string.Equals(agentMode, "required", StringComparison.Ordinal))
                {
                    const string msg = "Agent script not found while --agent-mode required is active.";
                    Emit("maa.preflight", "preflight", "AGENT_SCRIPT_NOT_FOUND", msg);
                    return new BackendExecutionResult(false, false, "AGENT_SCRIPT_NOT_FOUND", msg);
                }

                if (coverage.MissingHandlers.Count > 0)
                {
                    var missingCsv = string.Join(", ", coverage.MissingHandlers);
                    var msg = $"Missing required native custom handler(s) under --agent-mode auto and no Python agent script was found: {missingCsv}.";
                    Emit("maa.preflight", "preflight", "MISSING_NATIVE_HANDLERS", msg);
                    return new BackendExecutionResult(false, false, "MISSING_NATIVE_HANDLERS", msg);
                }

                if (coverage.HasUncertainCoverage)
                {
                    var diagText = coverage.Diagnostics.Count > 0
                        ? string.Join("; ", coverage.Diagnostics)
                        : "Pipeline reachability analysis reported uncertain coverage.";
                    var msg = $"Uncertain pipeline handler coverage under --agent-mode auto and no Python agent script was found: {diagText}";
                    Emit("maa.preflight", "preflight", "UNCERTAIN_PIPELINE_COVERAGE", msg);
                    return new BackendExecutionResult(false, false, "UNCERTAIN_PIPELINE_COVERAGE", msg);
                }
            }

            if (!string.IsNullOrWhiteSpace(agentScript))
            {
                if (!string.IsNullOrWhiteSpace(_options.PythonExecutable) && !File.Exists(_options.PythonExecutable))
                {
                    var msg = $"Configured Python executable not found: '{_options.PythonExecutable}'.";
                    Emit("maa.preflight", "preflight", "PYTHON_NOT_FOUND", msg);
                    return new BackendExecutionResult(false, false, "PYTHON_NOT_FOUND", msg);
                }

                pythonExe = ResolvePythonExecutable(context.WorkspaceRoot, _options.PythonExecutable);
                if (string.IsNullOrWhiteSpace(pythonExe))
                {
                    Emit("maa.agent", "startup", "PYTHON_NOT_FOUND", "Python executable not found for Maa Agent.");
                    return new BackendExecutionResult(false, false, "PYTHON_NOT_FOUND", "Python executable not found for Maa Agent.");
                }
            }
        }

        var agentBinaryDir = ResolveAgentBinaryDirectory(
            context.WorkspaceRoot,
            runtimeProbe.RuntimeDirectory,
            _options.AgentBinaryDirectory);

        var usesPythonAgent = !string.IsNullOrWhiteSpace(agentScript) && !string.IsNullOrWhiteSpace(pythonExe);
        string? budgetFilePath = null;
        string? sessionStatePath = null;
        var handle = new ActiveRunHandle();
        _activeRuns[intentId] = handle;

        IMaaNativeSession? session = null;
        NativeMaaSessionAdapter? nativeSession = null;
        IAgentChildProcess? agentProc = null;
        var maaLogsRoot = Path.Combine(context.WorkspaceRoot, "data", "execution", "maa-logs");
        var logDir = Path.Combine(maaLogsRoot, intentId);

        Action<MaaNativeCallbackException>? onRegistryCallbackException = null;
        Action<MaaNativeCallbackException>? onSessionCallbackException = null;

        void EmitCallbackException(MaaNativeCallbackException cbEx)
        {
            Emit(
                "maa.native_callback_error",
                "running",
                "NATIVE_CALLBACK_EXCEPTION",
                $"[{cbEx.CallbackKind}] handler='{cbEx.HandlerName}' node='{cbEx.NodeName}' taskId={cbEx.TaskId} {cbEx.ExceptionType}: {cbEx.Message}");
        }

        try
        {
            if (usesPythonAgent)
            {
                budgetFilePath = MaaBudgetPayloadBuilder.PersistBudgetV1File(context.WorkspaceRoot, budgetDoc);
                sessionStatePath = BuildSessionStateFilePath(context.WorkspaceRoot, intentId);
                Emit("maa.budget_injected", "preflight", "BUDGET_V1_READY", $"Persisted budget.v1 policy to '{budgetFilePath}'.");
            }
            else
            {
                Emit("maa.budget_injected", "preflight", "BUDGET_V1_READY", "Bound in-memory budget.v1 policy (zero-Python run).");
            }

            _sessionLifecycle?.BeginRun(intentId, sessionStatePath, budgetDoc, budgetFilePath);

            if (_customHandlers is not null)
            {
                onRegistryCallbackException = cbEx =>
                {
                    if (string.IsNullOrEmpty(cbEx.SessionKey) ||
                        string.Equals(cbEx.SessionKey, intentId, StringComparison.Ordinal))
                    {
                        EmitCallbackException(cbEx);
                    }
                };
                _customHandlers.CallbackException += onRegistryCallbackException;
            }

            session = _sessionFactory.CreateSession(runtimeProbe.RuntimeDirectory);
            handle.Session = session;

            if (session is NativeMaaSessionAdapter adapter)
            {
                nativeSession = adapter;
                onSessionCallbackException = EmitCallbackException;
                nativeSession.CallbackException += onSessionCallbackException;
            }

            session.TaskerEvent += nativeEvt =>
            {
                Emit("maa.task_event", "running", "MAA_EVENT", $"{nativeEvt.Message}: {nativeEvt.DetailsJson}");
            };

            Directory.CreateDirectory(logDir);
            session.ConfigureGlobal(logDir);

            // 6. Load Maa resource bundles from assets directory.
            if (bundleResolution.BundlePaths.Count > 0)
            {
                var loaded = await session.LoadResourcesAsync(bundleResolution.BundlePaths, gracefulCancellationToken).ConfigureAwait(false);
                if (!loaded)
                {
                    Emit("maa.resources", "startup", "MAA_RESOURCE_LOAD_FAILED", "Failed to load MaaFramework resource bundles.");
                    return new BackendExecutionResult(false, false, "MAA_RESOURCE_LOAD_FAILED", "Failed to load MaaFramework resource bundles.");
                }
                Emit("maa.resources_loaded", "startup", "RESOURCES_LOADED",
                    $"Loaded {bundleResolution.BundlePaths.Count} MaaFramework resource bundle(s) ({bundleResolution.ResourceName ?? "default"}).");
            }

            var skipHandlersCsv = _customHandlers?.BuildSkipHandlersEnvValue() ?? "";

            // 7. Start Python Agent child process inside Windows Job Object if required/active.
            // Connect agent BEFORE registering native handlers so in-process native handlers always retain
            // precedence on MaaResource even if a legacy Python script ignores HAA_AGENT_SKIP_HANDLERS.
            if (usesPythonAgent)
            {
                var agentTimeout = _options.AgentConnectTimeout ?? TimeSpan.FromSeconds(20);
                var identifier = session.PrepareAgentClient(
                    (int)agentTimeout.TotalMilliseconds,
                    useTcp: _options.UseTcpAgent,
                    preferredIdentifier: _options.PreferredAgentIdentifier);
                var env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["HAA_INTENT_ID"] = intentId,
                    ["HAA_BUDGET_V1_PATH"] = budgetFilePath!,
                    ["HAA_SESSION_STATE_PATH"] = sessionStatePath!,
                    ["MAAFW_BINARY_PATH"] = runtimeProbe.RuntimeDirectory
                };
                if (!string.IsNullOrWhiteSpace(skipHandlersCsv))
                {
                    env["HAA_AGENT_SKIP_HANDLERS"] = skipHandlersCsv;
                }

                agentProc = _agentLauncher.Start(
                    pythonExe!,
                    agentScript!,
                    identifier,
                    Path.GetDirectoryName(agentScript) ?? context.WorkspaceRoot,
                    env,
                    (line, isErr) => Emit(isErr ? "maa.agent_stderr" : "maa.agent_stdout", "agent", isErr ? "AGENT_STDERR" : "AGENT_STDOUT", line));
                handle.AgentProcess = agentProc;

                Emit("maa.agent_started", "startup", "AGENT_STARTED",
                    $"Started Python agent pid={agentProc.ProcessId} jobObject={agentProc.AssignedToJobObject} id={identifier}.");

                var agentConnected = await session.ConnectAgentAsync(agentTimeout, gracefulCancellationToken).ConfigureAwait(false);
                if (!agentConnected)
                {
                    Emit("maa.agent", "startup", "MAA_AGENT_CONNECT_FAILED", "Timed out connecting to Maa Python Agent.");
                    return new BackendExecutionResult(false, false, "MAA_AGENT_CONNECT_FAILED", "Timed out connecting to Maa Python Agent.");
                }

                Emit("maa.agent_connected", "startup", "AGENT_CONNECTED", $"Connected Maa Python Agent ({identifier}).");
            }

            // 7b. Register in-process native custom handlers AFTER agent connection so native handlers win.
            if (_customHandlers is not null && _customHandlers.Count > 0)
            {
                var registeredCount = session.RegisterCustomHandlers(_customHandlers, intentId);
                Emit("maa.native_handlers_registered", "startup", "NATIVE_HANDLERS_REGISTERED",
                    $"Registered {registeredCount} in-process native handler(s): {skipHandlersCsv}.");
            }

            // 8. Connect ADB controller.
            var connectTimeout = _options.ConnectTimeout ?? TimeSpan.FromSeconds(15);
            var connected = await session.ConnectControllerAsync(
                adbPath,
                targetDevice.DeviceId,
                _options.DisplayShortSide,
                connectTimeout,
                gracefulCancellationToken,
                agentBinaryDir,
                connectOptions).ConfigureAwait(false);
            if (!connected)
            {
                var msg = $"Failed to connect MaaAdbController to device '{targetDevice.DeviceId}'.";
                Emit("maa.controller", "startup", "MAA_CONTROLLER_CONNECT_FAILED", msg);
                return new BackendExecutionResult(false, false, "MAA_CONTROLLER_CONNECT_FAILED", msg);
            }

            if (!session.IsTaskerInited)
            {
                const string msg = "MaaTasker did not initialize after binding resource and controller.";
                Emit("maa.controller", "startup", "MAA_TASKER_NOT_INITED", msg);
                return new BackendExecutionResult(false, false, "MAA_TASKER_NOT_INITED", msg);
            }

            Emit("maa.controller_connected", "startup", "CONTROLLER_CONNECTED",
                $"Connected MaaFramework ({session.FrameworkVersion}) to '{targetDevice.DeviceId}'.");

            // Wire stage-1 graceful cancellation to native PostStop().
            using var gracefulReg = gracefulCancellationToken.Register(() =>
            {
                Emit("maa.graceful_stop", "stopping", "GRACEFUL_POST_STOP", "Graceful stop requested; invoking MaaTaskerPostStop.");
                session.PostStop();
            });

            // 9. Execute each compiled task sequentially with budget.v1 enforced.
            var completedCount = 0;
            var failedTasks = new List<string>();
            for (var taskIndex = 0; taskIndex < commitment.Tasks.Count; taskIndex++)
            {
                var task = commitment.Tasks[taskIndex];
                if (Volatile.Read(ref handle.ForceStopFlag) != 0)
                {
                    return new BackendExecutionResult(false, true, "FORCE_STOPPED", "Execution force-stopped.");
                }
                if (gracefulCancellationToken.IsCancellationRequested)
                {
                    return new BackendExecutionResult(false, true, "STOPPED_GRACEFULLY", "Execution stopped gracefully before next task.");
                }
                if (taskIndex > 0)
                {
                    _sessionLifecycle?.OnTaskBoundary(intentId);
                }

                // Single compilation truth: RunPreviewService (plus optional domain projection)
                // already compiled task.PipelineOverrideJson; adapter consumes it directly.
                var pipelineOverride = string.IsNullOrWhiteSpace(task.PipelineOverrideJson)
                    ? "{}"
                    : task.PipelineOverrideJson;
                Emit("maa.task_started", "running", "TASK_STARTED", $"Starting task '{task.Entry}' ({task.Name}).", taskIndex);

                using var runLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(gracefulCancellationToken, handle.ForceStopCts.Token);
                var runTask = session.RunTaskAsync(task.Entry, pipelineOverride, runLinkedCts.Token);
                var winner = await Task.WhenAny(runTask, handle.ForceStopSignal.Task).ConfigureAwait(false);
                if (winner == handle.ForceStopSignal.Task || Volatile.Read(ref handle.ForceStopFlag) != 0)
                {
                    // Bounded drain window so RunTaskAsync / WaitJobAsync can exit cleanly before session.Dispose() destroys _tasker.
                    if (!runTask.IsCompleted)
                    {
                        try
                        {
                            await Task.WhenAny(runTask, Task.Delay(_forceStopDrainTimeout)).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    return new BackendExecutionResult(false, true, "FORCE_STOPPED", $"Force-stopped during task '{task.Entry}'.");
                }

                var taskRes = await runTask.ConfigureAwait(false);
                if (taskRes.Status == MaaStatus.Cancelled || gracefulCancellationToken.IsCancellationRequested)
                {
                    Emit("maa.task_stopped", "stopping", "STOPPED_GRACEFULLY", $"Task '{task.Entry}' stopped gracefully.", taskIndex);
                    return new BackendExecutionResult(false, true, "STOPPED_GRACEFULLY", $"Task '{task.Entry}' stopped gracefully.");
                }

                if (!taskRes.Succeeded)
                {
                    Emit("maa.task_failed", "running", "MAA_TASK_FAILED", $"Task '{task.Entry}' failed: {taskRes.Message}", taskIndex);
                    failedTasks.Add(task.Entry);

                    if (taskIndex + 1 < commitment.Tasks.Count)
                    {
                        if (!string.IsNullOrEmpty(recoveryEntry) &&
                            Volatile.Read(ref handle.ForceStopFlag) == 0 &&
                            !gracefulCancellationToken.IsCancellationRequested)
                        {
                            Emit("maa.task_recovery", "running", "TASK_RECOVERY", $"Attempting task-failure recovery '{recoveryEntry}' before continuing remaining tasks.", taskIndex);
                            try
                            {
                                using var recoveryCts = CancellationTokenSource.CreateLinkedTokenSource(
                                    gracefulCancellationToken,
                                    handle.ForceStopCts.Token);
                                recoveryCts.CancelAfter(DefaultTaskFailureRecoveryTimeout);
                                var recoveryTask = session.RunTaskAsync(recoveryEntry, recoveryOverride, recoveryCts.Token);
                                var recoveryWinner = await Task.WhenAny(recoveryTask, handle.ForceStopSignal.Task).ConfigureAwait(false);
                                if (recoveryWinner == handle.ForceStopSignal.Task || Volatile.Read(ref handle.ForceStopFlag) != 0)
                                {
                                    if (!recoveryTask.IsCompleted)
                                    {
                                        try
                                        {
                                            await Task.WhenAny(recoveryTask, Task.Delay(_forceStopDrainTimeout)).ConfigureAwait(false);
                                        }
                                        catch { }
                                    }
                                    return new BackendExecutionResult(false, true, "FORCE_STOPPED", $"Force-stopped during recovery after task '{task.Entry}'.");
                                }

                                var recoveryRes = await recoveryTask.ConfigureAwait(false);
                                if (gracefulCancellationToken.IsCancellationRequested)
                                {
                                    Emit("maa.task_stopped", "stopping", "STOPPED_GRACEFULLY", $"Task recovery after '{task.Entry}' stopped gracefully.", taskIndex);
                                    return new BackendExecutionResult(false, true, "STOPPED_GRACEFULLY", $"Task recovery after '{task.Entry}' stopped gracefully.");
                                }
                                if (recoveryRes.Status == MaaStatus.Cancelled && !recoveryCts.IsCancellationRequested)
                                {
                                    Emit("maa.task_stopped", "stopping", "STOPPED_GRACEFULLY", $"Task recovery after '{task.Entry}' stopped gracefully.", taskIndex);
                                    return new BackendExecutionResult(false, true, "STOPPED_GRACEFULLY", $"Task recovery after '{task.Entry}' stopped gracefully.");
                                }
                            }
                            catch (OperationCanceledException) when (gracefulCancellationToken.IsCancellationRequested || Volatile.Read(ref handle.ForceStopFlag) != 0)
                            {
                                throw;
                            }
                            catch
                            {
                                // Best-effort recovery: ignore failure or timeout if recovery entry fails or is absent.
                            }
                        }
                        continue;
                    }

                    if (failedTasks.Count == 1)
                        return new BackendExecutionResult(false, false, "MAA_TASK_FAILED", $"Task '{task.Entry}' failed ({taskRes.Status}): {taskRes.Message}");
                    continue;
                }

                completedCount++;
                Emit("maa.task_completed", "running", "TASK_COMPLETED", $"Completed task '{task.Entry}' ({completedCount}/{commitment.Tasks.Count}).", taskIndex);
            }

            if (failedTasks.Count > 0)
            {
                return new BackendExecutionResult(
                    Succeeded: false,
                    Stopped: false,
                    ReasonCode: "MAA_TASK_FAILED",
                    Message: $"Completed {completedCount}/{commitment.Tasks.Count} task(s); failed: {string.Join(", ", failedTasks)}.");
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

            if (session is not null)
            {
                try { session.Dispose(); } catch { }
            }

            if (nativeSession is not null && onSessionCallbackException is not null)
            {
                nativeSession.CallbackException -= onSessionCallbackException;
            }

            if (_customHandlers is not null && onRegistryCallbackException is not null)
            {
                _customHandlers.CallbackException -= onRegistryCallbackException;
            }

            if (_sessionLifecycle is not null)
            {
                try { _sessionLifecycle.EndRun(intentId); } catch { }
            }

            if (!string.IsNullOrWhiteSpace(sessionStatePath))
            {
                try
                {
                    if (File.Exists(sessionStatePath))
                        File.Delete(sessionStatePath);
                }
                catch { }

                try
                {
                    var lockPath = sessionStatePath + ".lock";
                    if (File.Exists(lockPath))
                        File.Delete(lockPath);
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(budgetFilePath))
            {
                try
                {
                    if (File.Exists(budgetFilePath))
                        File.Delete(budgetFilePath);
                }
                catch { }
            }

            try { handle.ForceStopCts.Dispose(); } catch { }
            PruneLogDirectory(logDir);
            PruneOldMaaLogDirectories(maaLogsRoot, maxRetainedDirs: 20);

            Emit("maa.teardown", "teardown", "TEARDOWN_COMPLETE", "Released MaaFramework native handles and agent resources.");
        }
    }

    public static int PruneLogDirectory(
        string logDirectory,
        int maxFiles = 24,
        long maxTotalBytes = 32L * 1024 * 1024)
    {
        if (maxFiles < 0 || maxTotalBytes < 0 || string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
            return 0;

        try
        {
            var files = new DirectoryInfo(logDirectory)
                .GetFiles("*", SearchOption.AllDirectories)
                .Where(f => !string.Equals(f.Extension, ".lock", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.LastWriteTimeUtc)
                .ThenBy(f => f.FullName, StringComparer.Ordinal)
                .ToList();

            var remainingCount = files.Count;
            long remainingBytes = 0;
            foreach (var f in files)
            {
                try { remainingBytes += f.Length; } catch { }
            }

            var deleted = 0;
            foreach (var file in files)
            {
                if (remainingCount <= maxFiles && remainingBytes <= maxTotalBytes)
                    break;

                long len = 0;
                try { len = file.Length; } catch { }

                try
                {
                    file.Delete();
                    deleted++;
                    remainingCount--;
                    remainingBytes = Math.Max(0, remainingBytes - len);
                }
                catch
                {
                    // Best-effort pruning: skip files held open externally.
                }
            }

            return deleted;
        }
        catch
        {
            return 0;
        }
    }

    internal static void PruneOldMaaLogDirectories(string logsRoot, int maxRetainedDirs = 20)
    {
        if (maxRetainedDirs < 0 || string.IsNullOrWhiteSpace(logsRoot) || !Directory.Exists(logsRoot))
            return;

        try
        {
            var dirs = new DirectoryInfo(logsRoot)
                .GetDirectories()
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .ThenByDescending(d => d.Name, StringComparer.Ordinal)
                .Skip(maxRetainedDirs)
                .ToList();

            foreach (var dir in dirs)
            {
                try { dir.Delete(recursive: true); } catch { }
            }
        }
        catch
        {
            // Best-effort log pruning.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _customHandlers?.Dispose(); } catch { }
    }

    public Task ForceStopAsync(string intentId, CancellationToken cancellationToken = default)
    {
        if (!_activeRuns.TryGetValue(intentId, out var handle))
            return Task.CompletedTask;

        Interlocked.Exchange(ref handle.ForceStopFlag, 1);

        try { handle.Session?.PostStop(); } catch { }
        try { handle.ForceStopCts.Cancel(); } catch { }
        try { handle.Session?.DisconnectAgent(); } catch { }
        try { handle.AgentProcess?.ForceKillTree(); } catch { }

        handle.ForceStopSignal.TrySetResult(true);
        return Task.CompletedTask;
    }

    public static string BuildSessionStateFilePath(string workspaceRoot, string intentId)
    {
        var sessionsDir = Path.Combine(workspaceRoot, "data", "execution", "sessions");
        var sb = new StringBuilder(intentId.Length);
        foreach (var ch in intentId)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        }
        var safeId = sb.Length > 0 ? sb.ToString() : "run";
        return Path.Combine(sessionsDir, $"{safeId}.session.json");
    }

    public static MaaResourceBundleResolution ResolveResourceBundles(
        string assetsDir,
        string? languageCode = null,
        string? resourceName = null)
    {
        if (string.IsNullOrWhiteSpace(assetsDir) || !Directory.Exists(assetsDir))
            return new MaaResourceBundleResolution([], null, null);

        var fullAssets = Path.GetFullPath(assetsDir);
        var interfacePath = Path.Combine(fullAssets, "interface.json");

        if (File.Exists(interfacePath))
        {
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(interfacePath, Encoding.UTF8)) as JsonObject;
                if (root?["resource"] is JsonArray resArr && resArr.Count > 0)
                {
                    var specs = new List<(string Name, List<string> Paths)>();
                    foreach (var item in resArr.OfType<JsonObject>())
                    {
                        var name = item["name"]?.GetValue<string>() ?? "";
                        var paths = new List<string>();
                        if (item["path"] is JsonArray pathArr)
                        {
                            foreach (var p in pathArr)
                            {
                                if (p is JsonValue pv && pv.TryGetValue<string>(out var raw) && !string.IsNullOrWhiteSpace(raw))
                                    paths.Add(raw.Trim());
                            }
                        }
                        if (paths.Count > 0)
                            specs.Add((name, paths));
                    }

                    if (specs.Count > 0)
                    {
                        var selected = specs[0];
                        var found = false;

                        if (!string.IsNullOrWhiteSpace(resourceName))
                        {
                            var want = resourceName.Trim();
                            foreach (var s in specs)
                            {
                                if (string.Equals(s.Name, want, StringComparison.OrdinalIgnoreCase))
                                {
                                    selected = s;
                                    found = true;
                                    break;
                                }
                            }
                            if (!found)
                            {
                                return new MaaResourceBundleResolution(
                                    [],
                                    null,
                                    $"Requested resource '{want}' was not found in '{interfacePath}'.");
                            }
                        }

                        if (!found && !string.IsNullOrWhiteSpace(languageCode))
                        {
                            var langHint = languageCode.Trim().ToLowerInvariant() switch
                            {
                                "en_us" or "en" => "Official_EN",
                                "ja_jp" or "ja" or "jp" => "Official_JP",
                                "zh_tw" or "tw" => "Official_TW",
                                "zh_cn" or "zh" or "cn" => "Official_CN",
                                _ => null
                            };
                            if (langHint is not null)
                            {
                                foreach (var s in specs)
                                {
                                    if (string.Equals(s.Name, langHint, StringComparison.OrdinalIgnoreCase))
                                    {
                                        selected = s;
                                        break;
                                    }
                                }
                            }
                        }

                        var resolved = new List<string>(selected.Paths.Count);
                        foreach (var rel in selected.Paths)
                        {
                            var full = Path.GetFullPath(Path.Combine(fullAssets, rel.Replace('/', Path.DirectorySeparatorChar)));
                            if (!Directory.Exists(full))
                            {
                                return new MaaResourceBundleResolution(
                                    [],
                                    selected.Name,
                                    $"Resource bundle directory not found for '{selected.Name}': '{full}'.");
                            }
                            resolved.Add(full);
                        }

                        return new MaaResourceBundleResolution(resolved, selected.Name, null);
                    }
                }
            }
            catch (Exception ex)
            {
                return new MaaResourceBundleResolution([], null, $"Failed to parse resource bundles from '{interfacePath}': {ex.Message}");
            }
        }

        var fallbackBundles = new List<string>();
        var baseDir = Path.Combine(fullAssets, "resource", "base");
        if (Directory.Exists(baseDir))
            fallbackBundles.Add(baseDir);
        else if (Directory.Exists(Path.Combine(fullAssets, "resource")))
            fallbackBundles.Add(Path.Combine(fullAssets, "resource"));

        return new MaaResourceBundleResolution(fallbackBundles, fallbackBundles.Count > 0 ? "fallback" : null, null);
    }

    public static string? ResolveAgentScriptPath(
        string workspaceRoot,
        string assetsDir,
        string? configuredAgentScript = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredAgentScript))
            return File.Exists(configuredAgentScript) ? Path.GetFullPath(configuredAgentScript) : null;

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(assetsDir))
        {
            candidates.Add(Path.Combine(assetsDir, "agent", "main.py"));
            var assetsParent = Directory.GetParent(Path.GetFullPath(assetsDir))?.FullName;
            if (!string.IsNullOrWhiteSpace(assetsParent))
            {
                candidates.Add(Path.Combine(assetsParent, "src", "agent", "main.py"));
                candidates.Add(Path.Combine(assetsParent, "agent", "main.py"));
            }
        }
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            candidates.Add(Path.Combine(workspaceRoot, "src", "agent", "main.py"));
            candidates.Add(Path.Combine(workspaceRoot, "agent", "main.py"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? ResolvePythonExecutable(string workspaceRoot, string? configuredPython = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPython))
            return File.Exists(configuredPython) ? Path.GetFullPath(configuredPython) : null;

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var candidates = new[]
            {
                Path.Combine(workspaceRoot, "runtime", "python", "python.exe"),
                Path.Combine(workspaceRoot, ".venv", "Scripts", "python.exe"),
                Path.Combine(workspaceRoot, "python", "python.exe")
            };
            var found = candidates.FirstOrDefault(File.Exists);
            if (found is not null)
                return Path.GetFullPath(found);
        }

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

    public static string ResolveAgentBinaryDirectory(
        string workspaceRoot,
        string? runtimeDirectory = null,
        string? configuredAgentBinaryDir = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredAgentBinaryDir) && Directory.Exists(configuredAgentBinaryDir))
            return Path.GetFullPath(configuredAgentBinaryDir);

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            candidates.Add(Path.Combine(workspaceRoot, "MaaAgentBinary"));
            candidates.Add(Path.Combine(workspaceRoot, "runtime", "python", "Lib", "site-packages", "MaaAgentBinary"));
            candidates.Add(Path.Combine(workspaceRoot, ".venv", "Lib", "site-packages", "MaaAgentBinary"));
        }
        if (!string.IsNullOrWhiteSpace(runtimeDirectory))
        {
            var fullRt = Path.GetFullPath(runtimeDirectory);
            candidates.Add(Path.Combine(fullRt, "MaaAgentBinary"));
            var parent1 = Directory.GetParent(fullRt)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent1))
            {
                candidates.Add(Path.Combine(parent1, "MaaAgentBinary"));
                var parent2 = Directory.GetParent(parent1)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent2))
                    candidates.Add(Path.Combine(parent2, "MaaAgentBinary"));
            }
        }

        var hit = candidates.FirstOrDefault(Directory.Exists);
        return hit is not null ? Path.GetFullPath(hit) : "";
    }
}
