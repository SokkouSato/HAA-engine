using System.Diagnostics;

namespace Haa.Engine.Maa;

public sealed record MaaLiveProbeTimings(
    double RuntimeProbeMs,
    double ResourceLoadMs,
    double ControllerConnectMs,
    double ScreencapMs,
    double TeardownMs,
    double TotalMs);

public sealed record MaaLiveProbeResult(
    bool Ok,
    string? ErrorCode,
    string Message,
    int InputsSent,
    string? MaaVersion,
    string? RuntimeDirectory,
    string? AdbPath,
    string? DeviceId,
    string? DeviceUuid,
    string? FocusedScreenTag,
    bool ResourceLoaded,
    string? ResourceName,
    IReadOnlyList<string> LoadedBundles,
    bool ControllerConnected,
    string? ControllerResolution,
    bool TaskerInited,
    bool ScreencapSucceeded,
    int FrameWidth,
    int FrameHeight,
    int FrameChannels,
    int FrameByteCount,
    bool AgentClientPrepared,
    string? AgentClientIdentifier,
    bool HandlesDestroyedCleanly,
    MaaLiveProbeTimings TimingsMs,
    ulong? EffectiveScreencapMethods = null,
    ulong? EffectiveInputMethods = null,
    bool EmulatorExtrasActive = false,
    string? EmulatorKind = null);

public sealed record MaaLiveProbeOptions(
    string WorkspaceRoot,
    string? MaaRuntimeDirectory = null,
    string? AssetsDirectory = null,
    string? AdbPath = null,
    string? DeviceId = null,
    string? LanguageCode = null,
    string? ResourceName = null,
    int DisplayShortSide = 720,
    bool ProbeAgentClient = false,
    TimeSpan? ConnectTimeout = null,
    TimeSpan? ScreencapTimeout = null,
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
    TimeSpan? BootTimeout = null);

/// <summary>
/// Strictly read-only live MaaFramework probe.
/// Verifies native MaaFramework.dll load + MaaVersion(), MaaResourcePostBundle,
/// MaaAdbControllerCreate -> PostConnection -> PostScreencap -> CachedImage,
/// optional MaaAgentClient handle preparation, and full handle teardown in finally.
/// Guarantees InputsSent == 0: NEVER calls MaaTaskerPostTask and NEVER sends any touch/key input.
/// </summary>
public sealed class MaaLiveProbeService
{
    private readonly IMaaNativeSessionFactory _sessionFactory;
    private readonly IAdbCommandRunner _adbRunner;
    private readonly IAdbEnvironment _adbEnv;
    private readonly IEmulatorLauncher _emulatorLauncher;
    private readonly TimeSpan? _bootPollInterval;
    private readonly Func<string, int, int?>? _ldPlayerPidResolver;

    public MaaLiveProbeService(
        IMaaNativeSessionFactory? sessionFactory = null,
        IAdbCommandRunner? adbRunner = null,
        IAdbEnvironment? adbEnv = null,
        IEmulatorLauncher? emulatorLauncher = null,
        TimeSpan? bootPollInterval = null,
        Func<string, int, int?>? ldPlayerPidResolver = null)
    {
        _sessionFactory = sessionFactory ?? new NativeMaaSessionFactory();
        _adbRunner = adbRunner ?? new DefaultAdbCommandRunner();
        _adbEnv = adbEnv ?? new DefaultAdbEnvironment();
        _emulatorLauncher = emulatorLauncher ?? new DefaultEmulatorLauncher(_adbEnv);
        _bootPollInterval = bootPollInterval;
        _ldPlayerPidResolver = ldPlayerPidResolver;
    }

    public async Task<MaaLiveProbeResult> ProbeAsync(
        MaaLiveProbeOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var totalSw = Stopwatch.StartNew();

        double runtimeProbeMs = 0;
        double resourceLoadMs = 0;
        double controllerConnectMs = 0;
        double screencapMs = 0;
        double teardownMs = 0;

        string? maaVersion = null;
        string? runtimeDir = null;
        string? adbPath = null;
        string? deviceId = null;
        string? deviceUuid = null;
        string? focusedScreenTag = null;
        bool resourceLoaded = false;
        string? resourceName = null;
        IReadOnlyList<string> loadedBundles = [];
        bool controllerConnected = false;
        string? controllerResolution = null;
        bool taskerInited = false;
        bool screencapSucceeded = false;
        int frameWidth = 0;
        int frameHeight = 0;
        int frameChannels = 0;
        int frameByteCount = 0;
        bool agentClientPrepared = false;
        string? agentClientId = null;
        bool handlesDestroyed = false;
        ulong? effectiveScreencapMethods = null;
        ulong? effectiveInputMethods = null;
        bool emulatorExtrasActive = false;
        string? emulatorKindName = null;

        MaaLiveProbeResult BuildResult(bool ok, string? errorCode, string message)
        {
            totalSw.Stop();
            return new MaaLiveProbeResult(
                Ok: ok,
                ErrorCode: errorCode,
                Message: message,
                InputsSent: 0,
                MaaVersion: maaVersion,
                RuntimeDirectory: runtimeDir,
                AdbPath: adbPath,
                DeviceId: deviceId,
                DeviceUuid: deviceUuid,
                FocusedScreenTag: focusedScreenTag,
                ResourceLoaded: resourceLoaded,
                ResourceName: resourceName,
                LoadedBundles: loadedBundles,
                ControllerConnected: controllerConnected,
                ControllerResolution: controllerResolution,
                TaskerInited: taskerInited,
                ScreencapSucceeded: screencapSucceeded,
                FrameWidth: frameWidth,
                FrameHeight: frameHeight,
                FrameChannels: frameChannels,
                FrameByteCount: frameByteCount,
                AgentClientPrepared: agentClientPrepared,
                AgentClientIdentifier: agentClientId,
                HandlesDestroyedCleanly: handlesDestroyed,
                TimingsMs: new MaaLiveProbeTimings(
                    RuntimeProbeMs: Math.Round(runtimeProbeMs, 2),
                    ResourceLoadMs: Math.Round(resourceLoadMs, 2),
                    ControllerConnectMs: Math.Round(controllerConnectMs, 2),
                    ScreencapMs: Math.Round(screencapMs, 2),
                    TeardownMs: Math.Round(teardownMs, 2),
                    TotalMs: Math.Round(totalSw.Elapsed.TotalMilliseconds, 2)),
                EffectiveScreencapMethods: effectiveScreencapMethods,
                EffectiveInputMethods: effectiveInputMethods,
                EmulatorExtrasActive: emulatorExtrasActive,
                EmulatorKind: emulatorKindName);
        }

        // 1. Probe native MaaFramework runtime + ADB + online devices.
        var rtSw = Stopwatch.StartNew();
        var fileProbe = _sessionFactory.ProbeRuntime(options.MaaRuntimeDirectory, options.WorkspaceRoot);
        var adbProbe = await MaaRuntimeLocator.ProbeRuntimeAsync(
            maaRoot: options.MaaRuntimeDirectory,
            adbPath: options.AdbPath,
            workspaceRoot: options.WorkspaceRoot,
            adbRunner: _adbRunner,
            adbEnv: _adbEnv,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        rtSw.Stop();
        runtimeProbeMs = rtSw.Elapsed.TotalMilliseconds;

        runtimeDir = fileProbe.RuntimeDirectory ?? adbProbe.RuntimeDirectory;
        maaVersion = adbProbe.MaaVersion;
        adbPath = adbProbe.AdbPath;

        if (!fileProbe.Found || string.IsNullOrWhiteSpace(runtimeDir))
        {
            return BuildResult(
                ok: false,
                errorCode: "MAA_RUNTIME_NOT_FOUND",
                message: $"MaaFramework native runtime ({MaaRuntimeLocator.FrameworkFileName}) was not found.");
        }

        if (!adbProbe.AdbFound || string.IsNullOrWhiteSpace(adbPath))
        {
            return BuildResult(
                ok: false,
                errorCode: "ADB_NOT_FOUND",
                message: adbProbe.AdbError ?? "ADB executable not found.");
        }

        var discoveredEmulators = _adbEnv.DiscoverEmulators(options.AdbPath ?? adbPath);
        var onlineDevices = adbProbe.OnlineDeviceIds ?? [];
        var requestedDeviceId = string.IsNullOrWhiteSpace(options.DeviceId) ? null : options.DeviceId.Trim();
        if (!string.IsNullOrWhiteSpace(requestedDeviceId))
        {
            deviceId = onlineDevices.FirstOrDefault(d => string.Equals(d, requestedDeviceId, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            deviceId = onlineDevices.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(deviceId) && !options.AutoLaunchEmulator && !options.WaitForDevice)
        {
            var offlineMsg = !string.IsNullOrWhiteSpace(requestedDeviceId)
                ? $"Requested device '{requestedDeviceId}' is not online via ADB."
                : "No online ADB device was detected.";
            return BuildResult(
                ok: false,
                errorCode: "DEVICE_OFFLINE",
                message: offlineMsg);
        }

        if (string.IsNullOrWhiteSpace(deviceId) || options.WaitForDevice)
        {
            EmulatorKind resolvedKind;
            try
            {
                resolvedKind = MaaConnectOptionsBuilder.ParseEmulatorKind(options.EmulatorType);
            }
            catch (ArgumentException ex)
            {
                return BuildResult(false, "INVALID_CONNECT_OPTIONS", ex.Message);
            }

            if (resolvedKind == EmulatorKind.Unknown)
            {
                resolvedKind = discoveredEmulators.FirstOrDefault(e => e.Kind != EmulatorKind.Unknown)?.Kind
                    ?? MaaConnectOptionsBuilder.InferEmulatorKindFromSerial(requestedDeviceId ?? options.AdbConnectTarget);
            }

            var emulatorIndex = options.EmulatorIndex
                ?? MaaConnectOptionsBuilder.InferEmulatorIndex(resolvedKind, requestedDeviceId ?? options.AdbConnectTarget)
                ?? 0;

            try
            {
                if (string.IsNullOrWhiteSpace(deviceId) && options.AutoLaunchEmulator)
                {
                    var launchResult = await _emulatorLauncher.LaunchAsync(
                        resolvedKind,
                        emulatorIndex,
                        options.EmulatorPath,
                        cancellationToken).ConfigureAwait(false);
                    if (!launchResult.Started)
                    {
                        return BuildResult(false, "EMULATOR_LAUNCH_FAILED", launchResult.Message);
                    }
                }

                var bootProbe = new AndroidBootReadinessProbe(_adbRunner);
                var bootResult = await bootProbe.WaitUntilReadyAsync(
                    new AndroidBootReadinessOptions(
                        AdbPath: adbPath,
                        RequestedDeviceId: !string.IsNullOrWhiteSpace(deviceId) ? deviceId : requestedDeviceId,
                        AdbConnectTarget: options.AdbConnectTarget,
                        EmulatorKind: resolvedKind,
                        EmulatorIndex: emulatorIndex,
                        Timeout: options.BootTimeout,
                        PollInterval: _bootPollInterval),
                    cancellationToken).ConfigureAwait(false);

                if (!bootResult.Ready || string.IsNullOrWhiteSpace(bootResult.DeviceId))
                {
                    return BuildResult(false, bootResult.FailureReasonCode ?? "ANDROID_BOOT_TIMEOUT", bootResult.Message);
                }

                deviceId = bootResult.DeviceId;
            }
            catch (OperationCanceledException)
            {
                return BuildResult(false, "CANCELLED", "Live Maa probe was cancelled.");
            }
        }

        MaaConnectOptions connectOptions;
        try
        {
            connectOptions = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ScreencapMethods: options.ScreencapMethods,
                InputMethods: options.InputMethods,
                EmulatorType: options.EmulatorType,
                EmulatorPath: options.EmulatorPath,
                EmulatorIndex: options.EmulatorIndex,
                ControllerConfig: options.ControllerConfig,
                NoEmulatorExtras: options.NoEmulatorExtras,
                DeviceAddress: deviceId,
                AdbPath: adbPath,
                DiscoveredEmulators: discoveredEmulators,
                LdPlayerPidResolver: _ldPlayerPidResolver));
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException)
        {
            return BuildResult(false, "INVALID_CONNECT_OPTIONS", ex.Message);
        }

        effectiveScreencapMethods = connectOptions.ScreencapMethods;
        effectiveInputMethods = connectOptions.InputMethods;
        emulatorExtrasActive = connectOptions.EmulatorExtrasActive;
        emulatorKindName = connectOptions.EmulatorKind == EmulatorKind.Unknown
            ? null
            : connectOptions.EmulatorKind.ToString();

        // 2. Inspect focused window/activity BEFORE touching MaaFramework screencap (AUTH_SCREEN_BLOCKED safety guard).
        focusedScreenTag = await InspectFocusedScreenTagAsync(adbPath, deviceId, cancellationToken).ConfigureAwait(false);
        if (AdbDeviceProvider.IsBlockedScreen(focusedScreenTag))
        {
            return BuildResult(
                ok: false,
                errorCode: "AUTH_SCREEN_BLOCKED",
                message: $"Refused live Maa screencap because focused window '{focusedScreenTag}' matches a protected auth/account screen.");
        }

        // 3. Resolve resource bundles if assets directory was provided.
        IReadOnlyList<string> bundlesToLoad = [];
        if (!string.IsNullOrWhiteSpace(options.AssetsDirectory))
        {
            var bundleRes = MaaExecutionBackend.ResolveResourceBundles(
                options.AssetsDirectory,
                options.LanguageCode,
                options.ResourceName);
            if (!string.IsNullOrWhiteSpace(bundleRes.ErrorMessage))
            {
                return BuildResult(
                    ok: false,
                    errorCode: "MAA_RESOURCE_NOT_FOUND",
                    message: bundleRes.ErrorMessage);
            }
            bundlesToLoad = bundleRes.BundlePaths;
            resourceName = bundleRes.ResourceName;
        }

        var agentBinaryDir = MaaExecutionBackend.ResolveAgentBinaryDirectory(
            options.WorkspaceRoot,
            runtimeDir);

        var probeOk = false;
        string? probeErrorCode = null;
        var probeMessage = "";

        IMaaNativeSession? session = null;
        try
        {
            session = _sessionFactory.CreateSession(runtimeDir);
            if (string.IsNullOrWhiteSpace(maaVersion))
                maaVersion = session.FrameworkVersion;

            var logDir = Path.Combine(Path.GetFullPath(options.WorkspaceRoot), "data", "execution", "maa-probe-logs");
            Directory.CreateDirectory(logDir);
            session.ConfigureGlobal(logDir);

            // 4. Load resource bundles (MaaResourcePostBundle + Wait).
            var canProceed = true;
            if (bundlesToLoad.Count > 0)
            {
                var resSw = Stopwatch.StartNew();
                resourceLoaded = await session.LoadResourcesAsync(bundlesToLoad, cancellationToken).ConfigureAwait(false);
                resSw.Stop();
                resourceLoadMs = resSw.Elapsed.TotalMilliseconds;
                if (!resourceLoaded)
                {
                    probeErrorCode = "MAA_RESOURCE_LOAD_FAILED";
                    probeMessage = $"Failed to load MaaFramework resource bundles ({string.Join(", ", bundlesToLoad)}).";
                    canProceed = false;
                }
                else
                {
                    loadedBundles = bundlesToLoad;
                }
            }

            // 5. Connect real MaaAdbController (MaaAdbControllerCreate -> PostConnection -> Wait -> BindController).
            if (canProceed)
            {
                var connSw = Stopwatch.StartNew();
                var connectTimeout = options.ConnectTimeout ?? TimeSpan.FromSeconds(15);
                controllerConnected = await session.ConnectControllerAsync(
                    adbPath,
                    deviceId,
                    options.DisplayShortSide,
                    connectTimeout,
                    cancellationToken,
                    agentBinaryDir,
                    connectOptions).ConfigureAwait(false);
                connSw.Stop();
                controllerConnectMs = connSw.Elapsed.TotalMilliseconds;

                if (!controllerConnected)
                {
                    probeErrorCode = "MAA_CONTROLLER_CONNECT_FAILED";
                    probeMessage = $"Failed to connect MaaAdbController to '{deviceId}'.";
                }
                else
                {
                    deviceUuid = session.GetDeviceUuid();
                    taskerInited = session.IsTaskerInited;

                    // 6. Execute real read-only MaaControllerPostScreencap -> CachedImage (ZERO taps/inputs).
                    var capSw = Stopwatch.StartNew();
                    var capTimeout = options.ScreencapTimeout ?? TimeSpan.FromSeconds(10);
                    var frame = await session.CaptureScreenAsync(capTimeout, cancellationToken).ConfigureAwait(false);
                    capSw.Stop();
                    screencapMs = capSw.Elapsed.TotalMilliseconds;

                    // MaaControllerGetResolution populates after first screencap on some controllers.
                    var resTuple = session.GetResolution();
                    if (resTuple is { Width: > 0, Height: > 0 })
                        controllerResolution = $"{resTuple.Value.Width}x{resTuple.Value.Height}";

                    if (frame is null || frame.Width <= 0 || frame.Height <= 0 || frame.ByteCount <= 0)
                    {
                        probeErrorCode = "MAA_SCREENCAP_FAILED";
                        probeMessage = $"MaaControllerPostScreencap returned no valid frame for '{deviceId}'.";
                    }
                    else
                    {
                        screencapSucceeded = true;
                        frameWidth = frame.Width;
                        frameHeight = frame.Height;
                        frameChannels = frame.Channels;
                        frameByteCount = frame.ByteCount;

                        // 7. Optionally verify MaaAgentClient handle preparation (without spawning subprocess or sending tasks).
                        if (options.ProbeAgentClient)
                        {
                            agentClientId = session.PrepareAgentClient(timeoutMs: 5000, useTcp: true);
                            agentClientPrepared = !string.IsNullOrWhiteSpace(agentClientId);
                            session.DisconnectAgent();
                        }

                        probeOk = true;
                        probeMessage = $"Verified real MaaFramework ({maaVersion}) read-only controller connection, screencap ({frameWidth}x{frameHeight}x{frameChannels}), and resource bundle load on '{deviceId}' with 0 inputs sent.";
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            probeOk = false;
            probeErrorCode = "CANCELLED";
            probeMessage = "Live Maa probe was cancelled.";
        }
        catch (Exception ex)
        {
            probeOk = false;
            probeErrorCode = "MAA_PROBE_ERROR";
            probeMessage = ex.Message;
        }
        finally
        {
            var tdSw = Stopwatch.StartNew();
            if (session is not null)
            {
                try { session.DisconnectAgent(); } catch { }
                try
                {
                    session.Dispose();
                    handlesDestroyed = true;
                }
                catch
                {
                    handlesDestroyed = false;
                }
            }
            tdSw.Stop();
            teardownMs = tdSw.Elapsed.TotalMilliseconds;
        }

        return BuildResult(probeOk, probeErrorCode, probeMessage);
    }

    private async Task<string?> InspectFocusedScreenTagAsync(string adbPath, string serial, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(3);
        string[][] queries =
        [
            ["-s", serial, "shell", "dumpsys", "window", "displays"],
            ["-s", serial, "shell", "dumpsys", "window", "windows"],
            ["-s", serial, "shell", "dumpsys", "activity", "activities"]
        ];

        foreach (var args in queries)
        {
            var res = await _adbRunner.RunTextAsync(adbPath, args, timeout, ct).ConfigureAwait(false);
            if (!res.TimedOut && res.ExitCode == 0)
            {
                var tag = AdbDeviceProvider.ParseFocusedActivityTag(res.StdOut);
                if (!string.IsNullOrWhiteSpace(tag))
                    return tag;
            }
        }

        return null;
    }
}
