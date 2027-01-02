using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Haa.Engine.Maa;

public readonly record struct MaaRect(int X, int Y, int Width, int Height);

public sealed class MaaBgrFrame
{
    public byte[] Data { get; }
    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public int Stride { get; }

    public MaaBgrFrame(byte[] data, int width, int height, int channels = 3, int? stride = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        var effectiveStride = stride ?? checked(width * channels);
        if (effectiveStride < checked(width * channels))
            throw new ArgumentOutOfRangeException(nameof(stride));
        if (data.Length < checked(effectiveStride * height))
            throw new ArgumentException("Frame buffer is smaller than height * stride.", nameof(data));

        Data = data;
        Width = width;
        Height = height;
        Channels = channels;
        Stride = effectiveStride;
    }

    public int ByteLength => checked(Stride * Height);

    public ReadOnlySpan<byte> AsSpan() => Data.AsSpan(0, ByteLength);

    public bool IsStandard720pBgr => Width == 1280 && Height == 720 && Channels == 3;
}

public sealed record MaaOcrItem(string Text, MaaRect Box, double Score);

public sealed record MaaRecognitionDetail(
    long RecoId,
    string Name,
    string Algorithm,
    bool Hit,
    MaaRect? Box,
    string RawDetailJson,
    IReadOnlyList<MaaOcrItem> FilteredResults,
    IReadOnlyList<MaaOcrItem> AllResults);

public sealed record MaaActionParam
{
    private Lazy<MaaRecognitionDetail?>? _recognitionDetailLazy;
    private MaaRecognitionDetail? _recognitionDetail;

    public long TaskId { get; init; }
    public string NodeName { get; init; }
    public string CustomActionName { get; init; }
    public string CustomActionParam { get; init; }
    public long RecoId { get; init; }
    public MaaRect Box { get; init; }

    public MaaRecognitionDetail? RecognitionDetail
    {
        get => _recognitionDetailLazy is not null ? _recognitionDetailLazy.Value : _recognitionDetail;
        init
        {
            _recognitionDetailLazy = null;
            _recognitionDetail = value;
        }
    }

    public MaaActionParam(
        long TaskId,
        string NodeName,
        string CustomActionName,
        string CustomActionParam,
        long RecoId,
        MaaRect Box,
        MaaRecognitionDetail? RecognitionDetail = null)
    {
        this.TaskId = TaskId;
        this.NodeName = NodeName;
        this.CustomActionName = CustomActionName;
        this.CustomActionParam = CustomActionParam;
        this.RecoId = RecoId;
        this.Box = Box;
        _recognitionDetail = RecognitionDetail;
    }

    private MaaActionParam(
        long taskId,
        string nodeName,
        string customActionName,
        string customActionParam,
        long recoId,
        MaaRect box,
        Func<MaaRecognitionDetail?>? recognitionDetailResolver)
    {
        TaskId = taskId;
        NodeName = nodeName;
        CustomActionName = customActionName;
        CustomActionParam = customActionParam;
        RecoId = recoId;
        Box = box;
        if (recognitionDetailResolver is not null)
        {
            _recognitionDetailLazy = new Lazy<MaaRecognitionDetail?>(
                recognitionDetailResolver,
                LazyThreadSafetyMode.ExecutionAndPublication);
        }
    }

    public static MaaActionParam CreateLazy(
        long taskId,
        string nodeName,
        string customActionName,
        string customActionParam,
        long recoId,
        MaaRect box,
        Func<MaaRecognitionDetail?>? recognitionDetailResolver)
        => new(taskId, nodeName, customActionName, customActionParam, recoId, box, recognitionDetailResolver);

    public void Deconstruct(
        out long taskId,
        out string nodeName,
        out string customActionName,
        out string customActionParam,
        out long recoId,
        out MaaRect box,
        out MaaRecognitionDetail? recognitionDetail)
    {
        taskId = TaskId;
        nodeName = NodeName;
        customActionName = CustomActionName;
        customActionParam = CustomActionParam;
        recoId = RecoId;
        box = Box;
        recognitionDetail = RecognitionDetail;
    }
}

/// <summary>
/// Disposable lease owning a <see cref="MaaBgrFrame"/> and its optional underlying <see cref="PooledBufferLease"/>.
/// Disposing returns any rented buffer to <see cref="System.Buffers.ArrayPool{T}.Shared"/> idempotently.
/// </summary>
public struct PooledFrameLease : IDisposable
{
    private MaaBgrFrame? _frame;
    private PooledBufferLease _bufferLease;

    public PooledFrameLease(MaaBgrFrame? frame, PooledBufferLease bufferLease = default)
    {
        _frame = frame;
        _bufferLease = bufferLease;
    }

    public readonly MaaBgrFrame? Frame => _frame;
    public readonly bool HasFrame => _frame is not null;
    public readonly bool IsPooled => _bufferLease.IsPooled;

    public void Dispose()
    {
        _frame = null;
        _bufferLease.Dispose();
    }
}

public sealed record MaaRecognitionParam(
    long TaskId,
    string NodeName,
    string CustomRecognitionName,
    string CustomRecognitionParam,
    MaaBgrFrame Frame,
    MaaRect Roi);

public sealed record MaaRecognitionResult(
    bool Matched,
    MaaRect Box,
    string DetailJson = "{}");

/// <summary>
/// Lifecycle hook allowing external native-agent session stores to bind run-scoped session state
/// files on run start and release/delete them on teardown without violating lower-triangular layering.
/// </summary>
public interface IMaaRunSessionLifecycle
{
    void BeginRun(string sessionKey, string? sessionStateFilePath);
    void BeginRun(string sessionKey, string? sessionStateFilePath, BudgetV1Document? budget, string? budgetFilePath = null)
        => BeginRun(sessionKey, sessionStateFilePath);
    void OnTaskBoundary(string sessionKey) { }
    void EndRun(string sessionKey);
}

/// <summary>
/// Lightweight ambient session scope propagated across in-process native custom handler callbacks
/// so shared services (such as NativeTimeoutGuard) can resolve the active run's session key
/// without coupling Haa.Engine.Maa to Haa.Engine.NativeAgent.
/// </summary>
public static class MaaActionContext
{
    private static readonly AsyncLocal<string?> AmbientSessionKey = new();

    public static string? CurrentSessionKey => AmbientSessionKey.Value;

    public static IDisposable PushSessionScope(string? sessionKey)
    {
        var previous = AmbientSessionKey.Value;
        AmbientSessionKey.Value = string.IsNullOrWhiteSpace(sessionKey) ? null : sessionKey.Trim();
        return new SessionScopeHandle(previous);
    }

    private sealed class SessionScopeHandle(string? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                AmbientSessionKey.Value = previous;
            }
        }
    }
}

/// <summary>
/// Segregated controller input surface exposed via IMaaActionContext.Controller.
/// </summary>
public interface IMaaControllerContext
{
    bool Click(int x, int y, int contact = 0, int pressure = 1);
    bool TouchDown(int contact, int x, int y, int pressure = 1);
    bool TouchMove(int contact, int x, int y, int pressure = 1);
    bool TouchUp(int contact);
    bool Swipe(int x1, int y1, int x2, int y2, int durationMs);
    bool ClickKey(int keycode);
    bool KeyDown(int keycode);
    bool KeyUp(int keycode);
    bool InputText(string text);
    bool StartApp(string intent);
    bool StopApp(string intent);
    string? Shell(string command, long timeoutMs = 20000);
    bool Scroll(int dx, int dy);
}

/// <summary>
/// Segregated resource query and override surface exposed via IMaaActionContext.Resource.
/// </summary>
public interface IMaaResourceContext
{
    bool OverridePipeline(string pipelineOverrideJson);
    bool OverrideNext(string nodeName, IReadOnlyList<string> nextList);
    bool OverrideImage(string imageName, MaaBgrFrame image);
    IReadOnlyList<string> GetNodeList();
    string? GetNodeDataJson(string nodeName);
    string? GetHash();
}

public interface IMaaActionContext
{
    string SessionKey { get; }
    bool IsStopping { get; }
    bool RunTask(string entry, string pipelineOverrideJson = "{}");
    MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}");
    bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}");
    string? GetNodeDataJson(string nodeName);
    MaaBgrFrame? GetCachedImage();
    MaaBgrFrame? CaptureScreen();

    bool TryGetCachedImagePooled(out PooledFrameLease lease)
    {
        var frame = GetCachedImage();
        if (frame is null)
        {
            lease = default;
            return false;
        }
        lease = new PooledFrameLease(frame);
        return true;
    }

    bool TryCaptureScreenPooled(out PooledFrameLease lease)
    {
        var frame = CaptureScreen();
        if (frame is null)
        {
            lease = default;
            return false;
        }
        lease = new PooledFrameLease(frame);
        return true;
    }

    bool RefreshScreen() => CaptureScreen() is not null;
    bool Click(int x, int y, int contact = 0, int pressure = 1);
    bool TouchDown(int contact, int x, int y, int pressure = 1);
    bool TouchMove(int contact, int x, int y, int pressure = 1);
    bool TouchUp(int contact);
    MaaRecognitionDetail? GetRecognitionDetail(long recoId);
    void SleepMs(int milliseconds);

    IMaaControllerContext Controller => new ForwardingMaaControllerContext(this);
    IMaaResourceContext Resource => NullMaaResourceContext.Instance;
    bool OverridePipeline(string pipelineOverrideJson) => false;
    bool OverrideNext(string nodeName, IReadOnlyList<string> nextList) => false;
    bool OverrideImage(string imageName, MaaBgrFrame image) => false;
    IMaaActionContext? Clone() => null;
}

internal sealed class ForwardingMaaControllerContext(IMaaActionContext context) : IMaaControllerContext
{
    public bool Click(int x, int y, int contact = 0, int pressure = 1) => context.Click(x, y, contact, pressure);
    public bool TouchDown(int contact, int x, int y, int pressure = 1) => context.TouchDown(contact, x, y, pressure);
    public bool TouchMove(int contact, int x, int y, int pressure = 1) => context.TouchMove(contact, x, y, pressure);
    public bool TouchUp(int contact) => context.TouchUp(contact);
    public bool Swipe(int x1, int y1, int x2, int y2, int durationMs) => false;
    public bool ClickKey(int keycode) => false;
    public bool KeyDown(int keycode) => false;
    public bool KeyUp(int keycode) => false;
    public bool InputText(string text) => false;
    public bool StartApp(string intent) => false;
    public bool StopApp(string intent) => false;
    public string? Shell(string command, long timeoutMs = 20000) => null;
    public bool Scroll(int dx, int dy) => false;
}

internal sealed class NullMaaResourceContext : IMaaResourceContext
{
    public static readonly NullMaaResourceContext Instance = new();
    public bool OverridePipeline(string pipelineOverrideJson) => false;
    public bool OverrideNext(string nodeName, IReadOnlyList<string> nextList) => false;
    public bool OverrideImage(string imageName, MaaBgrFrame image) => false;
    public IReadOnlyList<string> GetNodeList() => [];
    public string? GetNodeDataJson(string nodeName) => null;
    public string? GetHash() => null;
}

/// <summary>
/// NativeAOT-safe declarative manifest of dynamic pipeline nodes and custom handlers
/// invoked by a native custom handler at runtime via RunTask, RunRecognition, or RunAction.
/// </summary>
public sealed record MaaHandlerDependencyMetadata(
    IReadOnlyList<string>? RunTaskTargets = null,
    IReadOnlyList<string>? RunRecognitionTargets = null,
    IReadOnlyList<string>? RunActionTargets = null,
    IReadOnlyList<string>? DirectActionHandlers = null,
    IReadOnlyList<string>? DirectRecognitionHandlers = null,
    bool HasUnresolvableDynamicTargets = false,
    string? DynamicTargetReason = null,
    IReadOnlyList<string>? OptionalRunTargets = null)
{
    public static MaaHandlerDependencyMetadata Empty { get; } = new();

    public IReadOnlyList<string> EffectiveRunTaskTargets => RunTaskTargets ?? [];
    public IReadOnlyList<string> EffectiveRunRecognitionTargets => RunRecognitionTargets ?? [];
    public IReadOnlyList<string> EffectiveRunActionTargets => RunActionTargets ?? [];
    public IReadOnlyList<string> EffectiveDirectActionHandlers => DirectActionHandlers ?? [];
    public IReadOnlyList<string> EffectiveDirectRecognitionHandlers => DirectRecognitionHandlers ?? [];
    public IReadOnlyList<string> EffectiveOptionalRunTargets => OptionalRunTargets ?? [];
}

/// <summary>
/// Optional interface implemented by native custom actions or recognizers to declare
/// dynamic pipeline node or custom handler dependencies without reflection.
/// </summary>
public interface IMaaCustomHandlerDependencyProvider
{
    MaaHandlerDependencyMetadata Dependencies { get; }
}

public interface IMaaCustomAction
{
    string Name { get; }
    bool Run(IMaaActionContext context, MaaActionParam param);
}

public interface IMaaCustomRecognizer
{
    string Name { get; }
    MaaRecognitionResult Analyze(IMaaActionContext context, MaaRecognitionParam param);
}

/// <summary>
/// Wraps a live MaaContext* handle inside an in-process custom action/recognition callback.
/// Owns pooled frame leases rented via <see cref="GetCachedImage"/> and <see cref="CaptureScreen"/>
/// and returns them to <see cref="System.Buffers.ArrayPool{T}.Shared"/> on <see cref="Dispose"/>.
/// </summary>
public sealed class NativeMaaActionContext : IMaaActionContext, IDisposable
{
    internal delegate bool TryGetCachedImagePooledDelegate(out PooledFrameLease lease);

    public const int Cv8UC1 = 0;
    public const int Cv8UC3 = 16;
    public const int Cv8UC4 = 24;
    internal const int DefaultSleepPollIntervalMs = 25;
    internal const int MaxTrackedLeases = 8;

    private readonly nint _contextHandle;
    private readonly nint _taskerHandle;
    private readonly string? _sessionKey;
    private readonly NativeMaaControllerContext _controllerContext;
    private readonly NativeMaaResourceContext _resourceContext;
    private readonly Func<bool>? _refreshScreenOverride;
    private readonly TryGetCachedImagePooledDelegate? _tryGetCachedImagePooledOverride;
    private readonly object _leaseLock = new();
    private List<PooledFrameLease>? _trackedLeases;
    private bool _disposed;

    public NativeMaaActionContext(nint contextHandle, string? sessionKey = null)
    {
        if (contextHandle == nint.Zero)
            throw new ArgumentException("MaaContext handle must be non-zero.", nameof(contextHandle));
        _contextHandle = contextHandle;
        _taskerHandle = MaaNativeInterop.MaaContextGetTasker(contextHandle);
        _sessionKey = string.IsNullOrWhiteSpace(sessionKey) ? null : sessionKey.Trim();
        _controllerContext = new NativeMaaControllerContext(GetControllerHandle);
        _resourceContext = new NativeMaaResourceContext(GetResourceHandle);
    }

    internal NativeMaaActionContext(
        string? sessionKey,
        Func<bool>? refreshScreenOverride,
        TryGetCachedImagePooledDelegate? tryGetCachedImagePooledOverride,
        nint taskerHandleForTesting = default)
    {
        _contextHandle = nint.Zero;
        _taskerHandle = taskerHandleForTesting;
        _sessionKey = string.IsNullOrWhiteSpace(sessionKey) ? null : sessionKey.Trim();
        _controllerContext = new NativeMaaControllerContext(GetControllerHandle);
        _resourceContext = new NativeMaaResourceContext(GetResourceHandle);
        _refreshScreenOverride = refreshScreenOverride;
        _tryGetCachedImagePooledOverride = tryGetCachedImagePooledOverride;
    }

    internal int TrackedLeaseCount
    {
        get
        {
            lock (_leaseLock)
                return _trackedLeases?.Count ?? 0;
        }
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_leaseLock)
                return _disposed;
        }
    }

    public void Dispose()
    {
        List<PooledFrameLease>? leases;
        lock (_leaseLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            leases = _trackedLeases;
            _trackedLeases = null;
        }

        if (leases is null)
            return;

        for (var i = leases.Count - 1; i >= 0; i--)
        {
            try
            {
                var lease = leases[i];
                lease.Dispose();
            }
            catch
            {
                // Never throw from Dispose, especially across [UnmanagedCallersOnly] C-ABI boundaries.
            }
        }
    }

    public string SessionKey => _sessionKey
        ?? (_taskerHandle != nint.Zero
            ? $"tasker:0x{_taskerHandle.ToInt64():x}"
            : $"ctx:0x{_contextHandle.ToInt64():x}");

    public bool IsStopping => _taskerHandle != nint.Zero && MaaNativeInterop.MaaTaskerStopping(_taskerHandle) != 0;

    public IMaaControllerContext Controller => _controllerContext;
    public IMaaResourceContext Resource => _resourceContext;

    public bool RunTask(string entry, string pipelineOverrideJson = "{}")
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;
        var overrideText = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
        var taskId = MaaNativeInterop.MaaContextRunTask(_contextHandle, entry, overrideText);
        return taskId != 0;
    }

    public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}")
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (string.IsNullOrWhiteSpace(entry) || !TryNormalizeToBgr24Pooled(frame, out var bgrLease))
            return null;

        using (bgrLease)
        {
            var imgBuf = MaaNativeInterop.MaaImageBufferCreate();
            if (imgBuf == nint.Zero)
                return null;

            try
            {
                unsafe
                {
                    fixed (byte* ptr = bgrLease.ReadOnlySpan)
                    {
                        if (MaaNativeInterop.MaaImageBufferSetRawData(imgBuf, (nint)ptr, frame.Width, frame.Height, Cv8UC3) == 0)
                            return null;
                    }
                }

                var overrideText = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
                var recoId = MaaNativeInterop.MaaContextRunRecognition(_contextHandle, entry, overrideText, imgBuf);
                return recoId == 0 ? null : GetRecognitionDetail(recoId);
            }
            finally
            {
                MaaNativeInterop.MaaImageBufferDestroy(imgBuf);
            }
        }
    }

    public bool OverridePipeline(string pipelineOverrideJson)
    {
        var overrideText = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
        return MaaNativeInterop.MaaContextOverridePipeline(_contextHandle, overrideText) != 0;
    }

    public bool OverrideNext(string nodeName, IReadOnlyList<string> nextList)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
            return false;
        ArgumentNullException.ThrowIfNull(nextList);

        var listBuf = MaaNativeInterop.MaaStringListBufferCreate();
        if (listBuf == nint.Zero)
            return false;

        try
        {
            if (!MaaNativeInterop.PopulateStringListBuffer(listBuf, nextList))
                return false;
            return MaaNativeInterop.MaaContextOverrideNext(_contextHandle, nodeName, listBuf) != 0;
        }
        finally
        {
            MaaNativeInterop.MaaStringListBufferDestroy(listBuf);
        }
    }

    public bool OverrideImage(string imageName, MaaBgrFrame image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (string.IsNullOrWhiteSpace(imageName) || !TryNormalizeToBgr24Pooled(image, out var bgrLease))
            return false;

        using (bgrLease)
        {
            var imgBuf = MaaNativeInterop.MaaImageBufferCreate();
            if (imgBuf == nint.Zero)
                return false;

            try
            {
                unsafe
                {
                    fixed (byte* ptr = bgrLease.ReadOnlySpan)
                    {
                        if (MaaNativeInterop.MaaImageBufferSetRawData(imgBuf, (nint)ptr, image.Width, image.Height, Cv8UC3) == 0)
                            return false;
                    }
                }
                return MaaNativeInterop.MaaContextOverrideImage(_contextHandle, imageName, imgBuf) != 0;
            }
            finally
            {
                MaaNativeInterop.MaaImageBufferDestroy(imgBuf);
            }
        }
    }

    public IMaaActionContext? Clone()
    {
        var cloned = MaaNativeInterop.MaaContextClone(_contextHandle);
        return cloned == nint.Zero ? null : new NativeMaaActionContext(cloned, _sessionKey);
    }

    public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}")
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;

        var rectBuf = MaaNativeInterop.MaaRectCreate();
        if (rectBuf == nint.Zero)
            return false;

        try
        {
            MaaNativeInterop.MaaRectSet(rectBuf, box.X, box.Y, box.Width, box.Height);
            var overrideText = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
            var actId = MaaNativeInterop.MaaContextRunAction(_contextHandle, entry, overrideText, rectBuf, recoDetail ?? "");
            return actId != 0;
        }
        finally
        {
            MaaNativeInterop.MaaRectDestroy(rectBuf);
        }
    }

    public string? GetNodeDataJson(string nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
            return null;

        var strBuf = MaaNativeInterop.MaaStringBufferCreate();
        if (strBuf == nint.Zero)
            return null;

        try
        {
            if (MaaNativeInterop.MaaContextGetNodeData(_contextHandle, nodeName, strBuf) == 0)
                return null;
            return MaaNativeInterop.ReadStringBuffer(strBuf);
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(strBuf);
        }
    }

    public bool RefreshScreen()
    {
        if (_refreshScreenOverride is not null)
            return _refreshScreenOverride();

        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return false;

        var id = MaaNativeInterop.MaaControllerPostScreencap(ctrl);
        if (id == 0)
            return false;
        return MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool TryGetCachedImagePooled(out PooledFrameLease lease)
    {
        if (_tryGetCachedImagePooledOverride is not null)
            return _tryGetCachedImagePooledOverride(out lease);

        lease = default;
        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return false;

        var imgBuf = MaaNativeInterop.MaaImageBufferCreate();
        if (imgBuf == nint.Zero)
            return false;

        try
        {
            if (MaaNativeInterop.MaaControllerCachedImage(ctrl, imgBuf) == 0)
                return false;
            if (!TryCopyImageBufferPooled(imgBuf, out var frame, out var bufferLease) || frame is null)
            {
                bufferLease.Dispose();
                return false;
            }
            lease = new PooledFrameLease(frame, bufferLease);
            return true;
        }
        finally
        {
            MaaNativeInterop.MaaImageBufferDestroy(imgBuf);
        }
    }

    public bool TryCaptureScreenPooled(out PooledFrameLease lease)
    {
        lease = default;
        if (!RefreshScreen())
            return false;
        return TryGetCachedImagePooled(out lease);
    }

    public MaaBgrFrame? GetCachedImage()
    {
        if (IsDisposed)
            return null;

        if (!CanTrackAdditionalLease())
            return GetCachedImageManagedFallback();

        if (!TryGetCachedImagePooled(out var lease) || lease.Frame is null)
        {
            lease.Dispose();
            return null;
        }
        return TrackFrameLease(lease);
    }

    public MaaBgrFrame? CaptureScreen()
    {
        if (IsDisposed)
            return null;

        if (!CanTrackAdditionalLease())
        {
            if (!RefreshScreen())
                return null;
            return GetCachedImageManagedFallback();
        }

        if (!TryCaptureScreenPooled(out var lease) || lease.Frame is null)
        {
            lease.Dispose();
            return null;
        }
        return TrackFrameLease(lease);
    }

    private bool CanTrackAdditionalLease()
    {
        lock (_leaseLock)
            return !_disposed && (_trackedLeases is null || _trackedLeases.Count < MaxTrackedLeases);
    }

    private MaaBgrFrame? GetCachedImageManagedFallback()
    {
        if (_tryGetCachedImagePooledOverride is not null)
        {
            if (!_tryGetCachedImagePooledOverride(out var lease) || lease.Frame is null)
            {
                lease.Dispose();
                return null;
            }
            try
            {
                return CopyToManagedFrame(lease.Frame);
            }
            finally
            {
                lease.Dispose();
            }
        }

        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return null;

        var imgBuf = MaaNativeInterop.MaaImageBufferCreate();
        if (imgBuf == nint.Zero)
            return null;

        try
        {
            if (MaaNativeInterop.MaaControllerCachedImage(ctrl, imgBuf) == 0)
                return null;
            return CopyImageBuffer(imgBuf);
        }
        finally
        {
            MaaNativeInterop.MaaImageBufferDestroy(imgBuf);
        }
    }

    private static MaaBgrFrame CopyToManagedFrame(MaaBgrFrame frame)
    {
        var byteCount = checked(frame.Stride * frame.Height);
        var copy = new byte[byteCount];
        Buffer.BlockCopy(frame.Data, 0, copy, 0, byteCount);
        return new MaaBgrFrame(copy, frame.Width, frame.Height, frame.Channels, frame.Stride);
    }

    private MaaBgrFrame? TrackFrameLease(PooledFrameLease lease)
    {
        var frame = lease.Frame;
        if (frame is null)
        {
            lease.Dispose();
            return null;
        }

        lock (_leaseLock)
        {
            if (_disposed)
            {
                lease.Dispose();
                return null;
            }
            _trackedLeases ??= [];
            if (_trackedLeases.Count < MaxTrackedLeases)
            {
                _trackedLeases.Add(lease);
                return frame;
            }
        }

        try
        {
            return CopyToManagedFrame(frame);
        }
        finally
        {
            lease.Dispose();
        }
    }

    public bool Click(int x, int y, int contact = 0, int pressure = 1)
        => _controllerContext.Click(x, y, contact, pressure);

    public bool TouchDown(int contact, int x, int y, int pressure = 1)
        => _controllerContext.TouchDown(contact, x, y, pressure);

    public bool TouchMove(int contact, int x, int y, int pressure = 1)
        => _controllerContext.TouchMove(contact, x, y, pressure);

    public bool TouchUp(int contact)
        => _controllerContext.TouchUp(contact);

    public MaaRecognitionDetail? GetRecognitionDetail(long recoId)
    {
        if (IsDisposed || _taskerHandle == nint.Zero || recoId == 0)
            return null;

        var nameBuf = MaaNativeInterop.MaaStringBufferCreate();
        var algoBuf = MaaNativeInterop.MaaStringBufferCreate();
        var boxBuf = MaaNativeInterop.MaaRectCreate();
        var detailBuf = MaaNativeInterop.MaaStringBufferCreate();

        if (nameBuf == nint.Zero || algoBuf == nint.Zero || boxBuf == nint.Zero || detailBuf == nint.Zero)
        {
            if (nameBuf != nint.Zero) MaaNativeInterop.MaaStringBufferDestroy(nameBuf);
            if (algoBuf != nint.Zero) MaaNativeInterop.MaaStringBufferDestroy(algoBuf);
            if (boxBuf != nint.Zero) MaaNativeInterop.MaaRectDestroy(boxBuf);
            if (detailBuf != nint.Zero) MaaNativeInterop.MaaStringBufferDestroy(detailBuf);
            return null;
        }

        try
        {
            var ok = MaaNativeInterop.MaaTaskerGetRecognitionDetail(
                _taskerHandle,
                recoId,
                nameBuf,
                algoBuf,
                out var hitByte,
                boxBuf,
                detailBuf,
                nint.Zero,
                nint.Zero);

            if (ok == 0)
                return null;

            var name = MaaNativeInterop.ReadStringBuffer(nameBuf);
            var algo = MaaNativeInterop.ReadStringBuffer(algoBuf);
            var rawJson = MaaNativeInterop.ReadStringBuffer(detailBuf);
            var hit = hitByte != 0;
            var box = hit ? MaaNativeInterop.ReadRect(boxBuf) : (MaaRect?)null;

            return ParseRecognitionDetail(recoId, name, algo, hit, box, rawJson);
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(nameBuf);
            MaaNativeInterop.MaaStringBufferDestroy(algoBuf);
            MaaNativeInterop.MaaRectDestroy(boxBuf);
            MaaNativeInterop.MaaStringBufferDestroy(detailBuf);
        }
    }

    public void SleepMs(int milliseconds)
        => SleepWithStopCheck(milliseconds, () => IsStopping, DefaultSleepPollIntervalMs);

    public static void SleepWithStopCheck(int milliseconds, Func<bool> isStopping, int pollIntervalMs = DefaultSleepPollIntervalMs)
    {
        ArgumentNullException.ThrowIfNull(isStopping);
        if (milliseconds <= 0)
            return;

        var sliceMs = Math.Max(1, pollIntervalMs);
        var sw = Stopwatch.StartNew();
        while (!isStopping())
        {
            var remaining = milliseconds - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0)
                break;
            Thread.Sleep(Math.Min(sliceMs, remaining));
        }
    }

    public static bool TryGetOpenCvMatType(int channels, out int matType)
    {
        switch (channels)
        {
            case 1:
                matType = Cv8UC1;
                return true;
            case 3:
                matType = Cv8UC3;
                return true;
            case 4:
                matType = Cv8UC4;
                return true;
            default:
                matType = 0;
                return false;
        }
    }

    public static MaaRecognitionDetail ParseRecognitionDetail(
        long recoId,
        string name,
        string algorithm,
        bool hit,
        MaaRect? box,
        string rawDetailJson)
    {
        var filtered = new List<MaaOcrItem>();
        var all = new List<MaaOcrItem>();

        if (!string.IsNullOrWhiteSpace(rawDetailJson))
        {
            try
            {
                if (JsonNode.Parse(rawDetailJson) is JsonObject obj)
                {
                    ParseResultArray(obj["filtered"] as JsonArray, filtered);
                    ParseResultArray(obj["all"] as JsonArray, all);
                }
            }
            catch
            {
                // Keep raw JSON even if malformed.
            }
        }

        return new MaaRecognitionDetail(recoId, name, algorithm, hit, box, rawDetailJson, filtered, all);
    }

    internal static MaaBgrFrame? CopyImageBuffer(nint imgBuf)
    {
        if (imgBuf == nint.Zero || MaaNativeInterop.MaaImageBufferIsEmpty(imgBuf) != 0)
            return null;

        var width = MaaNativeInterop.MaaImageBufferWidth(imgBuf);
        var height = MaaNativeInterop.MaaImageBufferHeight(imgBuf);
        var channels = MaaNativeInterop.MaaImageBufferChannels(imgBuf);
        var rawPtr = MaaNativeInterop.MaaImageBufferGetRawData(imgBuf);
        if (width <= 0 || height <= 0 || channels <= 0 || rawPtr == nint.Zero)
            return null;

        var byteCount = checked(width * height * channels);
        var copy = new byte[byteCount];
        Marshal.Copy(rawPtr, copy, 0, byteCount);
        return new MaaBgrFrame(copy, width, height, channels, checked(width * channels));
    }

    internal static bool TryCopyRawImagePooled(
        nint rawPtr,
        int width,
        int height,
        int channels,
        out MaaBgrFrame? frame,
        out PooledBufferLease lease)
    {
        frame = null;
        lease = default;
        if (width <= 0 || height <= 0 || channels <= 0 || rawPtr == nint.Zero)
            return false;

        var stride = checked(width * channels);
        var byteCount = checked(stride * height);
        var rented = PooledBufferLease.Rent(byteCount);
        try
        {
            var backing = rented.DangerousGetArray()!;
            Marshal.Copy(rawPtr, backing, 0, byteCount);
            frame = new MaaBgrFrame(backing, width, height, channels, stride);
            lease = rented;
            return true;
        }
        catch
        {
            rented.Dispose();
            throw;
        }
    }

    internal static bool TryCopyImageBufferPooled(nint imgBuf, out MaaBgrFrame? frame, out PooledBufferLease lease)
    {
        frame = null;
        lease = default;
        if (imgBuf == nint.Zero || MaaNativeInterop.MaaImageBufferIsEmpty(imgBuf) != 0)
            return false;

        var width = MaaNativeInterop.MaaImageBufferWidth(imgBuf);
        var height = MaaNativeInterop.MaaImageBufferHeight(imgBuf);
        var channels = MaaNativeInterop.MaaImageBufferChannels(imgBuf);
        var rawPtr = MaaNativeInterop.MaaImageBufferGetRawData(imgBuf);
        return TryCopyRawImagePooled(rawPtr, width, height, channels, out frame, out lease);
    }

    private nint GetControllerHandle()
        => _taskerHandle != nint.Zero ? MaaNativeInterop.MaaTaskerGetController(_taskerHandle) : nint.Zero;

    private nint GetResourceHandle()
        => _taskerHandle != nint.Zero ? MaaNativeInterop.MaaTaskerGetResource(_taskerHandle) : nint.Zero;

    public static bool TryNormalizeToBgr24Pooled(MaaBgrFrame frame, out PooledBufferLease bgrLease)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var width = frame.Width;
        var height = frame.Height;
        var src = frame.Data.AsSpan();
        var stride = frame.Stride;

        if (frame.Channels == 3)
        {
            bgrLease = PackContiguousPixelsPooled(frame);
            return true;
        }

        if (frame.Channels == 1)
        {
            var totalBytes = checked(width * height * 3);
            var lease = PooledBufferLease.Rent(totalBytes);
            var dst = lease.Span;
            var dstIdx = 0;
            for (var y = 0; y < height; y++)
            {
                var rowStart = y * stride;
                for (var x = 0; x < width; x++)
                {
                    var g = src[rowStart + x];
                    dst[dstIdx++] = g;
                    dst[dstIdx++] = g;
                    dst[dstIdx++] = g;
                }
            }
            bgrLease = lease;
            return true;
        }

        if (frame.Channels == 4)
        {
            var totalBytes = checked(width * height * 3);
            var lease = PooledBufferLease.Rent(totalBytes);
            var dst = lease.Span;
            var dstIdx = 0;
            for (var y = 0; y < height; y++)
            {
                var rowStart = y * stride;
                for (var x = 0; x < width; x++)
                {
                    var srcIdx = rowStart + x * 4;
                    dst[dstIdx++] = src[srcIdx];
                    dst[dstIdx++] = src[srcIdx + 1];
                    dst[dstIdx++] = src[srcIdx + 2];
                }
            }
            bgrLease = lease;
            return true;
        }

        bgrLease = default;
        return false;
    }

    public static PooledBufferLease PackContiguousPixelsPooled(MaaBgrFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var rowBytes = checked(frame.Width * frame.Channels);
        var totalBytes = checked(rowBytes * frame.Height);
        if (frame.Stride == rowBytes && frame.Data.Length >= totalBytes)
            return PooledBufferLease.Wrap(frame.Data, totalBytes);

        var lease = PooledBufferLease.Rent(totalBytes);
        var src = frame.Data.AsSpan();
        var dst = lease.Span;
        for (var y = 0; y < frame.Height; y++)
        {
            src.Slice(y * frame.Stride, rowBytes).CopyTo(dst.Slice(y * rowBytes, rowBytes));
        }
        return lease;
    }

    public static bool TryNormalizeToBgr24(MaaBgrFrame frame, out byte[] bgrPixels)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var width = frame.Width;
        var height = frame.Height;
        var src = frame.Data;
        var stride = frame.Stride;

        if (frame.Channels == 3)
        {
            bgrPixels = PackContiguousPixels(frame);
            return true;
        }

        if (frame.Channels == 1)
        {
            var dst = new byte[checked(width * height * 3)];
            var dstIdx = 0;
            for (var y = 0; y < height; y++)
            {
                var rowStart = y * stride;
                for (var x = 0; x < width; x++)
                {
                    var g = src[rowStart + x];
                    dst[dstIdx++] = g;
                    dst[dstIdx++] = g;
                    dst[dstIdx++] = g;
                }
            }
            bgrPixels = dst;
            return true;
        }

        if (frame.Channels == 4)
        {
            var dst = new byte[checked(width * height * 3)];
            var dstIdx = 0;
            for (var y = 0; y < height; y++)
            {
                var rowStart = y * stride;
                for (var x = 0; x < width; x++)
                {
                    var srcIdx = rowStart + x * 4;
                    dst[dstIdx++] = src[srcIdx];
                    dst[dstIdx++] = src[srcIdx + 1];
                    dst[dstIdx++] = src[srcIdx + 2];
                }
            }
            bgrPixels = dst;
            return true;
        }

        bgrPixels = [];
        return false;
    }

    public static byte[] PackContiguousPixels(MaaBgrFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var rowBytes = checked(frame.Width * frame.Channels);
        if (frame.Stride == rowBytes && frame.Data.Length == checked(rowBytes * frame.Height))
            return frame.Data;

        var packed = new byte[checked(rowBytes * frame.Height)];
        for (var y = 0; y < frame.Height; y++)
        {
            Buffer.BlockCopy(frame.Data, y * frame.Stride, packed, y * rowBytes, rowBytes);
        }
        return packed;
    }

    private static void ParseResultArray(JsonArray? arr, List<MaaOcrItem> target)
    {
        if (arr is null)
            return;

        foreach (var node in arr)
        {
            if (node is not JsonObject item)
                continue;

            var text = item["text"]?.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? item["text"]!.GetValue<string>()
                : "";
            var score = 0.0;
            if (item["score"] is JsonValue sv && sv.TryGetValue<double>(out var s))
                score = s;

            var rect = default(MaaRect);
            if (item["box"] is JsonArray boxArr && boxArr.Count >= 4)
            {
                rect = new MaaRect(
                    ReadInt(boxArr[0]),
                    ReadInt(boxArr[1]),
                    ReadInt(boxArr[2]),
                    ReadInt(boxArr[3]));
            }

            target.Add(new MaaOcrItem(text, rect, score));
        }
    }

    private static int ReadInt(JsonNode? node)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var i)) return i;
            if (jv.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        }
        return 0;
    }
}

internal sealed class NativeMaaControllerContext(Func<nint> getControllerHandle) : IMaaControllerContext
{
    public bool Click(int x, int y, int contact = 0, int pressure = 1)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostClickV2(ctrl, x, y, contact, pressure);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool TouchDown(int contact, int x, int y, int pressure = 1)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostTouchDown(ctrl, contact, x, y, pressure);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool TouchMove(int contact, int x, int y, int pressure = 1)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostTouchMove(ctrl, contact, x, y, pressure);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool TouchUp(int contact)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostTouchUp(ctrl, contact);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool Swipe(int x1, int y1, int x2, int y2, int durationMs)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostSwipe(ctrl, x1, y1, x2, y2, Math.Max(0, durationMs));
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool ClickKey(int keycode)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostClickKey(ctrl, keycode);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool KeyDown(int keycode)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostKeyDown(ctrl, keycode);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool KeyUp(int keycode)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostKeyUp(ctrl, keycode);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool InputText(string text)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostInputText(ctrl, text ?? "");
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool StartApp(string intent)
    {
        if (string.IsNullOrWhiteSpace(intent))
            return false;
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostStartApp(ctrl, intent);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool StopApp(string intent)
    {
        if (string.IsNullOrWhiteSpace(intent))
            return false;
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostStopApp(ctrl, intent);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    internal static long NormalizeShellTimeoutMs(long timeoutMs)
        => timeoutMs == -1 ? -1 : Math.Max(0, timeoutMs);

    public string? Shell(string command, long timeoutMs = 20000)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return null;

        var id = MaaNativeInterop.MaaControllerPostShell(ctrl, command, NormalizeShellTimeoutMs(timeoutMs));
        if (id == 0 || MaaNativeInterop.MaaControllerWait(ctrl, id) != MaaStatus.Succeeded)
            return null;

        var outBuf = MaaNativeInterop.MaaStringBufferCreate();
        if (outBuf == nint.Zero)
            return null;

        try
        {
            if (MaaNativeInterop.MaaControllerGetShellOutput(ctrl, outBuf) == 0)
                return null;
            return MaaNativeInterop.ReadStringBuffer(outBuf);
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(outBuf);
        }
    }

    public bool Scroll(int dx, int dy)
    {
        var ctrl = getControllerHandle();
        if (ctrl == nint.Zero)
            return false;
        var id = MaaNativeInterop.MaaControllerPostScroll(ctrl, dx, dy);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }
}

internal sealed class NativeMaaResourceContext(Func<nint> getResourceHandle) : IMaaResourceContext
{
    public bool OverridePipeline(string pipelineOverrideJson)
    {
        var res = getResourceHandle();
        if (res == nint.Zero)
            return false;
        var overrideText = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
        return MaaNativeInterop.MaaResourceOverridePipeline(res, overrideText) != 0;
    }

    public bool OverrideNext(string nodeName, IReadOnlyList<string> nextList)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
            return false;
        ArgumentNullException.ThrowIfNull(nextList);

        var res = getResourceHandle();
        if (res == nint.Zero)
            return false;

        var listBuf = MaaNativeInterop.MaaStringListBufferCreate();
        if (listBuf == nint.Zero)
            return false;

        try
        {
            if (!MaaNativeInterop.PopulateStringListBuffer(listBuf, nextList))
                return false;
            return MaaNativeInterop.MaaResourceOverrideNext(res, nodeName, listBuf) != 0;
        }
        finally
        {
            MaaNativeInterop.MaaStringListBufferDestroy(listBuf);
        }
    }

    public bool OverrideImage(string imageName, MaaBgrFrame image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (string.IsNullOrWhiteSpace(imageName) || !NativeMaaActionContext.TryNormalizeToBgr24Pooled(image, out var bgrLease))
            return false;

        using (bgrLease)
        {
            var res = getResourceHandle();
            if (res == nint.Zero)
                return false;

            var imgBuf = MaaNativeInterop.MaaImageBufferCreate();
            if (imgBuf == nint.Zero)
                return false;

            try
            {
                unsafe
                {
                    fixed (byte* ptr = bgrLease.ReadOnlySpan)
                    {
                        if (MaaNativeInterop.MaaImageBufferSetRawData(imgBuf, (nint)ptr, image.Width, image.Height, NativeMaaActionContext.Cv8UC3) == 0)
                            return false;
                    }
                }
                return MaaNativeInterop.MaaResourceOverrideImage(res, imageName, imgBuf) != 0;
            }
            finally
            {
                MaaNativeInterop.MaaImageBufferDestroy(imgBuf);
            }
        }
    }

    public IReadOnlyList<string> GetNodeList()
    {
        var res = getResourceHandle();
        if (res == nint.Zero)
            return [];

        var listBuf = MaaNativeInterop.MaaStringListBufferCreate();
        if (listBuf == nint.Zero)
            return [];

        try
        {
            if (MaaNativeInterop.MaaResourceGetNodeList(res, listBuf) == 0)
                return [];
            return MaaNativeInterop.ReadStringListBuffer(listBuf);
        }
        finally
        {
            MaaNativeInterop.MaaStringListBufferDestroy(listBuf);
        }
    }

    public string? GetNodeDataJson(string nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
            return null;
        var res = getResourceHandle();
        if (res == nint.Zero)
            return null;

        var strBuf = MaaNativeInterop.MaaStringBufferCreate();
        if (strBuf == nint.Zero)
            return null;

        try
        {
            if (MaaNativeInterop.MaaResourceGetNodeData(res, nodeName, strBuf) == 0)
                return null;
            return MaaNativeInterop.ReadStringBuffer(strBuf);
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(strBuf);
        }
    }

    public string? GetHash()
    {
        var res = getResourceHandle();
        if (res == nint.Zero)
            return null;

        var strBuf = MaaNativeInterop.MaaStringBufferCreate();
        if (strBuf == nint.Zero)
            return null;

        try
        {
            if (MaaNativeInterop.MaaResourceGetHash(res, strBuf) == 0)
                return null;
            var hash = MaaNativeInterop.ReadStringBuffer(strBuf);
            return string.IsNullOrWhiteSpace(hash) ? null : hash.Trim();
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(strBuf);
        }
    }
}
