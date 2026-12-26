using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Haa.Engine.Maa;

/// <summary>
/// Tracks live native registrations and GCHandle pins for custom handlers bound to a MaaResource.
/// Supports two-phase teardown: UnregisterHandlers() before MaaResourceDestroy, then ReleasePins()
/// only after MaaTaskerDestroy and MaaResourceDestroy complete.
/// </summary>
public sealed class MaaNativeCustomHandlerBinding : IDisposable
{
    private readonly object _lock = new();
    private readonly nint _resourceHandle;
    private readonly List<(string Name, GCHandle Pin)> _actionPins;
    private readonly List<(string Name, GCHandle Pin)> _recognitionPins;
    private readonly Func<nint, string, bool> _unregisterAction;
    private readonly Func<nint, string, bool> _unregisterRecognition;
    private bool _handlersUnregistered;
    private bool _pinsReleased;
    private bool _disposed;

    internal MaaNativeCustomHandlerBinding(
        nint resourceHandle,
        List<(string Name, GCHandle Pin)> actionPins,
        List<(string Name, GCHandle Pin)> recognitionPins,
        Func<nint, string, bool> unregisterAction,
        Func<nint, string, bool> unregisterRecognition)
    {
        _resourceHandle = resourceHandle;
        _actionPins = actionPins;
        _recognitionPins = recognitionPins;
        _unregisterAction = unregisterAction;
        _unregisterRecognition = unregisterRecognition;
    }

    public int RegisteredActionCount
    {
        get
        {
            lock (_lock)
                return (_disposed || _handlersUnregistered) ? 0 : _actionPins.Count;
        }
    }

    public int RegisteredRecognitionCount
    {
        get
        {
            lock (_lock)
                return (_disposed || _handlersUnregistered) ? 0 : _recognitionPins.Count;
        }
    }

    public int ActivePinCount
    {
        get
        {
            lock (_lock)
            {
                var count = 0;
                foreach (var (_, pin) in _actionPins)
                    if (pin.IsAllocated) count++;
                foreach (var (_, pin) in _recognitionPins)
                    if (pin.IsAllocated) count++;
                return count;
            }
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_lock)
                return _disposed;
        }
    }

    /// <summary>
    /// Phase 1 of safe teardown: unregisters all custom actions and recognizers from MaaResource
    /// without freeing GCHandle pins yet. Safe to call multiple times.
    /// </summary>
    public void UnregisterHandlers()
    {
        List<string> actionNames;
        List<string> recognitionNames;
        lock (_lock)
        {
            if (_handlersUnregistered)
                return;
            _handlersUnregistered = true;
            actionNames = new List<string>(_actionPins.Count);
            foreach (var (name, _) in _actionPins)
                actionNames.Add(name);
            recognitionNames = new List<string>(_recognitionPins.Count);
            foreach (var (name, _) in _recognitionPins)
                recognitionNames.Add(name);
        }

        if (_resourceHandle == nint.Zero)
            return;

        foreach (var name in actionNames)
        {
            try { _unregisterAction(_resourceHandle, name); } catch { }
        }

        foreach (var name in recognitionNames)
        {
            try { _unregisterRecognition(_resourceHandle, name); } catch { }
        }
    }

    /// <summary>
    /// Phase 2 of safe teardown: frees all allocated GCHandle pins after native tasker and resource
    /// handles have been destroyed. Safe to call multiple times.
    /// </summary>
    public void ReleasePins()
    {
        List<(string Name, GCHandle Pin)> actions;
        List<(string Name, GCHandle Pin)> recognitions;
        lock (_lock)
        {
            if (_pinsReleased)
                return;
            _pinsReleased = true;
            _disposed = true;
            actions = [.. _actionPins];
            recognitions = [.. _recognitionPins];
            _actionPins.Clear();
            _recognitionPins.Clear();
        }

        foreach (var (_, pin) in actions)
        {
            if (pin.IsAllocated)
                pin.Free();
        }

        foreach (var (_, pin) in recognitions)
        {
            if (pin.IsAllocated)
                pin.Free();
        }
    }

    public void Dispose()
    {
        UnregisterHandlers();
        ReleasePins();
    }
}

/// <summary>
/// NativeAOT-safe structured diagnostic payload for managed exceptions caught at [UnmanagedCallersOnly] C-ABI boundaries.
/// </summary>
public sealed record MaaNativeCallbackException(
    string CallbackKind,
    string HandlerName,
    string NodeName,
    long TaskId,
    string? SessionKey,
    string ExceptionType,
    string Message,
    Exception Exception);

/// <summary>
/// In-process NativeAOT-safe registry for MaaFramework custom actions and custom recognizers.
/// Supports:
/// - [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] registration onto MaaResource
/// - Safe GCHandle pin lifetime tracking and teardown cleanup (zero leaks)
/// - HAA_AGENT_SKIP_HANDLERS generation for dual-track Strangler-Fig coexistence with Python AgentServer
/// - Owned IDisposable resource tracking and deterministic teardown
/// </summary>
public sealed class MaaCustomHandlerRegistry : IDisposable
{
    internal sealed class ActionSlot(
        IMaaCustomAction action,
        string? sessionKey = null,
        Func<MaaNativeCallbackException, bool>? onException = null,
        Func<nint, string?, IMaaActionContext>? contextFactory = null)
    {
        public IMaaCustomAction Action { get; } = action;
        public string? SessionKey { get; } = sessionKey;
        public Func<MaaNativeCallbackException, bool>? OnException { get; } = onException;
        public Func<nint, string?, IMaaActionContext>? ContextFactory { get; } = contextFactory;
    }

    internal sealed class RecognitionSlot(
        IMaaCustomRecognizer recognizer,
        string? sessionKey = null,
        Func<MaaNativeCallbackException, bool>? onException = null,
        Func<nint, string?, IMaaActionContext>? contextFactory = null,
        Func<nint, MaaBgrFrame?>? imageCopyFunc = null)
    {
        public IMaaCustomRecognizer Recognizer { get; } = recognizer;
        public string? SessionKey { get; } = sessionKey;
        public Func<MaaNativeCallbackException, bool>? OnException { get; } = onException;
        public Func<nint, string?, IMaaActionContext>? ContextFactory { get; } = contextFactory;
        public Func<nint, MaaBgrFrame?>? ImageCopyFunc { get; } = imageCopyFunc;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, IMaaCustomAction> _actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IMaaCustomRecognizer> _recognizers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MaaHandlerDependencyMetadata> _actionDependencies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MaaHandlerDependencyMetadata> _recognitionDependencies = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _ownedResources = [];
    private bool _disposed;

    public event Action<MaaNativeCallbackException>? CallbackException;

    public int OwnedResourceCount
    {
        get
        {
            lock (_lock)
                return _ownedResources.Count;
        }
    }

    public void RegisterOwnedResource(IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (_lock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(MaaCustomHandlerRegistry));

            foreach (var existing in _ownedResources)
            {
                if (ReferenceEquals(existing, resource))
                    return;
            }
            _ownedResources.Add(resource);
        }
    }

    public void Dispose()
    {
        List<IDisposable> resources;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            resources = [.. _ownedResources];
            _ownedResources.Clear();
        }

        for (var i = resources.Count - 1; i >= 0; i--)
        {
            try { resources[i].Dispose(); } catch { }
        }
    }

    private bool TryDispatchCallbackException(MaaNativeCallbackException info)
    {
        var handler = CallbackException;
        if (handler is null)
            return false;
        handler(info);
        return true;
    }

    internal static void ReportNativeCallbackException(
        Func<MaaNativeCallbackException, bool>? sink,
        MaaNativeCallbackException info)
    {
        try
        {
            if (sink is not null && sink(info))
                return;
        }
        catch
        {
            // Fall back to stderr if diagnostic sink throws; never escape unmanaged boundary.
        }

        try
        {
            Console.Error.WriteLine(
                $"[HAA][C-ABI][{info.CallbackKind}] handler='{info.HandlerName}' node='{info.NodeName}' taskId={info.TaskId} session='{info.SessionKey ?? ""}' {info.ExceptionType}: {info.Message}");
        }
        catch
        {
            // Never let managed exceptions cross unmanaged C-ABI boundary.
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
                return _actions.Count + _recognizers.Count;
        }
    }

    public IReadOnlyList<string> RegisteredActionNames
    {
        get
        {
            lock (_lock)
                return [.. _actions.Keys.OrderBy(k => k, StringComparer.Ordinal)];
        }
    }

    public IReadOnlyList<string> RegisteredRecognitionNames
    {
        get
        {
            lock (_lock)
                return [.. _recognizers.Keys.OrderBy(k => k, StringComparer.Ordinal)];
        }
    }

    public IReadOnlyList<string> AllRegisteredNames
    {
        get
        {
            lock (_lock)
            {
                var set = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var k in _actions.Keys) set.Add(k);
                foreach (var k in _recognizers.Keys) set.Add(k);
                return [.. set];
            }
        }
    }

    public void RegisterAction(IMaaCustomAction action, MaaHandlerDependencyMetadata? dependencies = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (string.IsNullOrWhiteSpace(action.Name))
            throw new ArgumentException("Custom action name must be non-empty.", nameof(action));
        var name = action.Name.Trim();
        var effectiveDeps = dependencies ?? (action is IMaaCustomHandlerDependencyProvider provider ? provider.Dependencies : null);
        lock (_lock)
        {
            _actions[name] = action;
            if (effectiveDeps is not null)
                _actionDependencies[name] = effectiveDeps;
            else
                _actionDependencies.Remove(name);
        }
    }

    public void RegisterRecognition(IMaaCustomRecognizer recognizer, MaaHandlerDependencyMetadata? dependencies = null)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        if (string.IsNullOrWhiteSpace(recognizer.Name))
            throw new ArgumentException("Custom recognizer name must be non-empty.", nameof(recognizer));
        var name = recognizer.Name.Trim();
        var effectiveDeps = dependencies ?? (recognizer is IMaaCustomHandlerDependencyProvider provider ? provider.Dependencies : null);
        lock (_lock)
        {
            _recognizers[name] = recognizer;
            if (effectiveDeps is not null)
                _recognitionDependencies[name] = effectiveDeps;
            else
                _recognitionDependencies.Remove(name);
        }
    }

    public void RegisterActionDependencies(string name, MaaHandlerDependencyMetadata dependencies)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Custom action name must be non-empty.", nameof(name));
        ArgumentNullException.ThrowIfNull(dependencies);
        lock (_lock)
            _actionDependencies[name.Trim()] = dependencies;
    }

    public void RegisterRecognitionDependencies(string name, MaaHandlerDependencyMetadata dependencies)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Custom recognizer name must be non-empty.", nameof(name));
        ArgumentNullException.ThrowIfNull(dependencies);
        lock (_lock)
            _recognitionDependencies[name.Trim()] = dependencies;
    }

    public bool TryGetAction(string name, out IMaaCustomAction? action)
    {
        lock (_lock)
            return _actions.TryGetValue(name, out action);
    }

    public bool TryGetRecognition(string name, out IMaaCustomRecognizer? recognizer)
    {
        lock (_lock)
            return _recognizers.TryGetValue(name, out recognizer);
    }

    public bool TryGetActionDependencies(string name, out MaaHandlerDependencyMetadata? dependencies)
    {
        lock (_lock)
            return _actionDependencies.TryGetValue(name, out dependencies);
    }

    public bool TryGetRecognitionDependencies(string name, out MaaHandlerDependencyMetadata? dependencies)
    {
        lock (_lock)
            return _recognitionDependencies.TryGetValue(name, out dependencies);
    }

    public bool UnregisterAction(string name)
    {
        lock (_lock)
        {
            _actionDependencies.Remove(name);
            return _actions.Remove(name);
        }
    }

    public bool UnregisterRecognition(string name)
    {
        lock (_lock)
        {
            _recognitionDependencies.Remove(name);
            return _recognizers.Remove(name);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _actions.Clear();
            _recognizers.Clear();
            _actionDependencies.Clear();
            _recognitionDependencies.Clear();
        }
    }

    /// <summary>
    /// Builds the comma-separated value for HAA_AGENT_SKIP_HANDLERS so the legacy Python AgentServer
    /// skips handlers already registered in-process by this registry.
    /// </summary>
    public string BuildSkipHandlersEnvValue()
    {
        var names = AllRegisteredNames;
        return names.Count == 0 ? "" : string.Join(",", names);
    }

    /// <summary>
    /// Attaches all currently registered actions and recognizers to a native MaaResource* handle.
    /// The returned binding owns all GCHandle pins and MUST release them only after MaaTaskerDestroy and MaaResourceDestroy.
    /// </summary>
    public MaaNativeCustomHandlerBinding AttachToResource(nint resourceHandle, string? sessionKey = null)
        => AttachToResource(
            resourceHandle,
            static (res, name, cb, arg) => MaaNativeInterop.MaaResourceRegisterCustomAction(res, name, cb, arg) != 0,
            static (res, name) => MaaNativeInterop.MaaResourceUnregisterCustomAction(res, name) != 0,
            static (res, name, cb, arg) => MaaNativeInterop.MaaResourceRegisterCustomRecognition(res, name, cb, arg) != 0,
            static (res, name) => MaaNativeInterop.MaaResourceUnregisterCustomRecognition(res, name) != 0,
            sessionKey);

    public MaaNativeCustomHandlerBinding AttachToResource(
        nint resourceHandle,
        Func<nint, string, nint, nint, bool> registerAction,
        Func<nint, string, bool> unregisterAction,
        Func<nint, string, nint, nint, bool> registerRecognition,
        Func<nint, string, bool> unregisterRecognition,
        string? sessionKey = null)
    {
        if (resourceHandle == nint.Zero)
            throw new ArgumentException("MaaResource handle must be non-zero.", nameof(resourceHandle));
        ArgumentNullException.ThrowIfNull(registerAction);
        ArgumentNullException.ThrowIfNull(unregisterAction);
        ArgumentNullException.ThrowIfNull(registerRecognition);
        ArgumentNullException.ThrowIfNull(unregisterRecognition);

        KeyValuePair<string, IMaaCustomAction>[] actionsSnapshot;
        KeyValuePair<string, IMaaCustomRecognizer>[] recognizersSnapshot;
        lock (_lock)
        {
            actionsSnapshot = [.. _actions];
            recognizersSnapshot = [.. _recognizers];
        }

        var actionPins = new List<(string Name, GCHandle Pin)>(actionsSnapshot.Length);
        var recognitionPins = new List<(string Name, GCHandle Pin)>(recognizersSnapshot.Length);

        try
        {
            var actionCbPtr = GetActionCallbackPointer();
            foreach (var (name, action) in actionsSnapshot)
            {
                var pin = GCHandle.Alloc(new ActionSlot(action, sessionKey, TryDispatchCallbackException), GCHandleType.Normal);
                var ok = false;
                try
                {
                    ok = registerAction(resourceHandle, name, actionCbPtr, GCHandle.ToIntPtr(pin));
                }
                finally
                {
                    if (!ok && pin.IsAllocated)
                        pin.Free();
                }

                if (!ok)
                    throw new InvalidOperationException($"MaaResourceRegisterCustomAction failed for '{name}'.");

                actionPins.Add((name, pin));
            }

            var recoCbPtr = GetRecognitionCallbackPointer();
            foreach (var (name, recognizer) in recognizersSnapshot)
            {
                var pin = GCHandle.Alloc(new RecognitionSlot(recognizer, sessionKey, TryDispatchCallbackException), GCHandleType.Normal);
                var ok = false;
                try
                {
                    ok = registerRecognition(resourceHandle, name, recoCbPtr, GCHandle.ToIntPtr(pin));
                }
                finally
                {
                    if (!ok && pin.IsAllocated)
                        pin.Free();
                }

                if (!ok)
                    throw new InvalidOperationException($"MaaResourceRegisterCustomRecognition failed for '{name}'.");

                recognitionPins.Add((name, pin));
            }

            return new MaaNativeCustomHandlerBinding(
                resourceHandle,
                actionPins,
                recognitionPins,
                unregisterAction,
                unregisterRecognition);
        }
        catch
        {
            foreach (var (name, pin) in actionPins)
            {
                try { unregisterAction(resourceHandle, name); } catch { }
                if (pin.IsAllocated) pin.Free();
            }
            foreach (var (name, pin) in recognitionPins)
            {
                try { unregisterRecognition(resourceHandle, name); } catch { }
                if (pin.IsAllocated) pin.Free();
            }
            throw;
        }
    }

    public static unsafe nint GetActionCallbackPointer()
    {
        delegate* unmanaged[Cdecl]<nint, long, nint, nint, nint, long, nint, nint, byte> ptr = &OnNativeCustomAction;
        return (nint)ptr;
    }

    public static unsafe nint GetRecognitionCallbackPointer()
    {
        delegate* unmanaged[Cdecl]<nint, long, nint, nint, nint, nint, nint, nint, nint, nint, byte> ptr = &OnNativeCustomRecognition;
        return (nint)ptr;
    }

    internal static unsafe byte InvokeCustomActionForTesting(
        nint contextHandle,
        long taskId,
        nint nodeNameUtf8,
        nint customActionNameUtf8,
        nint customActionParamUtf8,
        long recoId,
        nint boxRectHandle,
        nint transArg)
    {
        var fn = (delegate* unmanaged[Cdecl]<nint, long, nint, nint, nint, long, nint, nint, byte>)GetActionCallbackPointer();
        return fn(contextHandle, taskId, nodeNameUtf8, customActionNameUtf8, customActionParamUtf8, recoId, boxRectHandle, transArg);
    }

    internal static unsafe byte InvokeCustomRecognitionForTesting(
        nint contextHandle,
        long taskId,
        nint nodeNameUtf8,
        nint customRecoNameUtf8,
        nint customRecoParamUtf8,
        nint imageBufferHandle,
        nint roiRectHandle,
        nint transArg,
        nint outBoxRectHandle,
        nint outDetailStringBuffer)
    {
        var fn = (delegate* unmanaged[Cdecl]<nint, long, nint, nint, nint, nint, nint, nint, nint, nint, byte>)GetRecognitionCallbackPointer();
        return fn(
            contextHandle,
            taskId,
            nodeNameUtf8,
            customRecoNameUtf8,
            customRecoParamUtf8,
            imageBufferHandle,
            roiRectHandle,
            transArg,
            outBoxRectHandle,
            outDetailStringBuffer);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OnNativeCustomAction(
        nint contextHandle,
        long taskId,
        nint nodeNameUtf8,
        nint customActionNameUtf8,
        nint customActionParamUtf8,
        long recoId,
        nint boxRectHandle,
        nint transArg)
    {
        ActionSlot? slot = null;
        var nodeName = "";
        var actionName = "";
        string? sessionKey = null;
        IMaaActionContext? context = null;

        try
        {
            if (contextHandle == nint.Zero || transArg == nint.Zero)
                return 0;

            var pin = GCHandle.FromIntPtr(transArg);
            if (!pin.IsAllocated || pin.Target is not ActionSlot resolvedSlot)
                return 0;

            slot = resolvedSlot;
            sessionKey = slot.SessionKey;
            actionName = slot.Action.Name;
            nodeName = nodeNameUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(nodeNameUtf8) ?? "" : "";
            if (customActionNameUtf8 != nint.Zero)
            {
                var marshaledActionName = Marshal.PtrToStringUTF8(customActionNameUtf8);
                if (!string.IsNullOrEmpty(marshaledActionName))
                    actionName = marshaledActionName;
            }
            var actionParam = customActionParamUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(customActionParamUtf8) ?? "" : "";
            context = slot.ContextFactory is not null
                ? slot.ContextFactory(contextHandle, slot.SessionKey)
                : new NativeMaaActionContext(contextHandle, slot.SessionKey);
            sessionKey = context.SessionKey;
            var box = boxRectHandle != nint.Zero ? MaaNativeInterop.ReadRect(boxRectHandle) : default;
            var capturedContext = context;
            Func<MaaRecognitionDetail?>? recoDetailResolver = recoId != 0
                ? () => capturedContext.GetRecognitionDetail(recoId)
                : null;

            var param = MaaActionParam.CreateLazy(taskId, nodeName, actionName, actionParam, recoId, box, recoDetailResolver);
            using var _ = MaaActionContext.PushSessionScope(context.SessionKey);
            return slot.Action.Run(context, param) ? (byte)1 : (byte)0;
        }
        catch (Exception ex)
        {
            ReportNativeCallbackException(
                slot?.OnException,
                new MaaNativeCallbackException(
                    CallbackKind: "custom_action",
                    HandlerName: !string.IsNullOrEmpty(actionName) ? actionName : (slot?.Action.Name ?? ""),
                    NodeName: nodeName,
                    TaskId: taskId,
                    SessionKey: sessionKey,
                    ExceptionType: ex.GetType().FullName ?? ex.GetType().Name,
                    Message: ex.Message,
                    Exception: ex));
            // Never let managed exceptions cross unmanaged C-ABI boundary.
            return 0;
        }
        finally
        {
            if (context is IDisposable disposableContext)
            {
                try { disposableContext.Dispose(); } catch { }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OnNativeCustomRecognition(
        nint contextHandle,
        long taskId,
        nint nodeNameUtf8,
        nint customRecoNameUtf8,
        nint customRecoParamUtf8,
        nint imageBufferHandle,
        nint roiRectHandle,
        nint transArg,
        nint outBoxRectHandle,
        nint outDetailStringBuffer)
    {
        RecognitionSlot? slot = null;
        var nodeName = "";
        var recoName = "";
        string? sessionKey = null;
        PooledBufferLease frameLease = default;
        IMaaActionContext? context = null;

        try
        {
            if (contextHandle == nint.Zero || transArg == nint.Zero)
                return 0;

            var pin = GCHandle.FromIntPtr(transArg);
            if (!pin.IsAllocated || pin.Target is not RecognitionSlot resolvedSlot)
                return 0;

            slot = resolvedSlot;
            sessionKey = slot.SessionKey;
            recoName = slot.Recognizer.Name;
            nodeName = nodeNameUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(nodeNameUtf8) ?? "" : "";
            if (customRecoNameUtf8 != nint.Zero)
            {
                var marshaledRecoName = Marshal.PtrToStringUTF8(customRecoNameUtf8);
                if (!string.IsNullOrEmpty(marshaledRecoName))
                    recoName = marshaledRecoName;
            }
            var recoParam = customRecoParamUtf8 != nint.Zero ? Marshal.PtrToStringUTF8(customRecoParamUtf8) ?? "" : "";

            MaaBgrFrame? frame;
            if (slot.ImageCopyFunc is not null)
            {
                frame = slot.ImageCopyFunc(imageBufferHandle);
            }
            else if (!NativeMaaActionContext.TryCopyImageBufferPooled(imageBufferHandle, out frame, out frameLease))
            {
                frame = null;
            }
            if (frame is null)
                return 0;

            context = slot.ContextFactory is not null
                ? slot.ContextFactory(contextHandle, slot.SessionKey)
                : new NativeMaaActionContext(contextHandle, slot.SessionKey);
            sessionKey = context.SessionKey;
            var roi = roiRectHandle != nint.Zero ? MaaNativeInterop.ReadRect(roiRectHandle) : default;

            MaaRecognitionResult result;
            using (MaaActionContext.PushSessionScope(context.SessionKey))
            {
                result = slot.Recognizer.Analyze(
                    context,
                    new MaaRecognitionParam(taskId, nodeName, recoName, recoParam, frame, roi));
            }

            if (outDetailStringBuffer != nint.Zero && !string.IsNullOrEmpty(result.DetailJson))
                MaaNativeInterop.MaaStringBufferSet(outDetailStringBuffer, result.DetailJson);

            if (result.Matched && outBoxRectHandle != nint.Zero)
                MaaNativeInterop.WriteRect(outBoxRectHandle, result.Box);

            return result.Matched ? (byte)1 : (byte)0;
        }
        catch (Exception ex)
        {
            ReportNativeCallbackException(
                slot?.OnException,
                new MaaNativeCallbackException(
                    CallbackKind: "custom_recognition",
                    HandlerName: !string.IsNullOrEmpty(recoName) ? recoName : (slot?.Recognizer.Name ?? ""),
                    NodeName: nodeName,
                    TaskId: taskId,
                    SessionKey: sessionKey,
                    ExceptionType: ex.GetType().FullName ?? ex.GetType().Name,
                    Message: ex.Message,
                    Exception: ex));
            // Never let managed exceptions cross unmanaged C-ABI boundary.
            return 0;
        }
        finally
        {
            if (context is IDisposable disposableContext)
            {
                try { disposableContext.Dispose(); } catch { }
            }
            try { frameLease.Dispose(); } catch { }
        }
    }
}
