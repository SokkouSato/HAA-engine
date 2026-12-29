using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Haa.Engine.Maa;

public sealed record EmulatorLaunchResult(
    bool Started,
    EmulatorKind Kind,
    int InstanceIndex,
    string? LauncherPath,
    string Message);

public interface IEmulatorLauncher
{
    Task<EmulatorLaunchResult> LaunchAsync(
        EmulatorKind kind,
        int instanceIndex,
        string? emulatorPath = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Allowlisted emulator launcher that starts only LDPlayer (dnconsole.exe) or MuMu 12 (MuMuManager.exe)
/// using fixed argument templates and UseShellExecute = false (zero shell execution, zero arbitrary paths).
/// </summary>
public sealed class DefaultEmulatorLauncher : IEmulatorLauncher
{
    private static readonly TimeSpan DefaultLaunchCommandTimeout = TimeSpan.FromSeconds(10);
    private const int MaxCapturedStdErrChars = 16 * 1024;
    private readonly IAdbEnvironment _adbEnv;
    private readonly Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<(bool Started, int? ExitCode, string StdErr)>> _processStarter;

    public DefaultEmulatorLauncher(
        IAdbEnvironment? adbEnv = null,
        Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<(bool Started, int? ExitCode, string StdErr)>>? processStarter = null)
    {
        _adbEnv = adbEnv ?? new DefaultAdbEnvironment();
        _processStarter = processStarter ?? StartAllowlistedProcessAsync;
    }

    public static IReadOnlyList<string> BuildLaunchArguments(EmulatorKind kind, int instanceIndex)
    {
        if (instanceIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(instanceIndex), "Emulator instance index must be non-negative.");

        var idx = instanceIndex.ToString(CultureInfo.InvariantCulture);
        return kind switch
        {
            EmulatorKind.LDPlayer => ["launch", "--index", idx],
            EmulatorKind.MuMu12 => ["api", "-v", idx, "launch_player"],
            _ => throw new ArgumentException($"Unsupported emulator kind '{kind}' for auto-launch.", nameof(kind))
        };
    }

    public static string ExpectedLauncherFileName(EmulatorKind kind)
        => kind switch
        {
            EmulatorKind.LDPlayer => "dnconsole.exe",
            EmulatorKind.MuMu12 => "MuMuManager.exe",
            _ => throw new ArgumentException($"Unsupported emulator kind '{kind}'.", nameof(kind))
        };

    public async Task<EmulatorLaunchResult> LaunchAsync(
        EmulatorKind kind,
        int instanceIndex,
        string? emulatorPath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (kind is not (EmulatorKind.LDPlayer or EmulatorKind.MuMu12))
        {
            return new EmulatorLaunchResult(
                Started: false,
                Kind: kind,
                InstanceIndex: instanceIndex,
                LauncherPath: null,
                Message: "Auto-launch requires an allowlisted emulator kind (LDPlayer or MuMu12).");
        }

        if (instanceIndex < 0)
        {
            return new EmulatorLaunchResult(
                Started: false,
                Kind: kind,
                InstanceIndex: instanceIndex,
                LauncherPath: null,
                Message: $"Emulator instance index must be non-negative (got {instanceIndex}).");
        }

        var launcherPath = ResolveAllowlistedLauncherPath(kind, emulatorPath);
        if (string.IsNullOrWhiteSpace(launcherPath))
        {
            var expected = ExpectedLauncherFileName(kind);
            return new EmulatorLaunchResult(
                Started: false,
                Kind: kind,
                InstanceIndex: instanceIndex,
                LauncherPath: null,
                Message: $"Allowlisted launcher '{expected}' for {kind} was not found.");
        }

        // Defense-in-depth: strictly verify filename matches allowlisted launcher binary.
        var fileName = Path.GetFileName(launcherPath);
        if (!string.Equals(fileName, ExpectedLauncherFileName(kind), StringComparison.OrdinalIgnoreCase))
        {
            return new EmulatorLaunchResult(
                Started: false,
                Kind: kind,
                InstanceIndex: instanceIndex,
                LauncherPath: null,
                Message: $"Refused to launch non-allowlisted binary '{fileName}'.");
        }

        var args = BuildLaunchArguments(kind, instanceIndex);
        var psi = new ProcessStartInfo
        {
            FileName = launcherPath,
            WorkingDirectory = Path.GetDirectoryName(launcherPath) ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        try
        {
            var (started, exitCode, stderr) = await _processStarter(psi, DefaultLaunchCommandTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (!started)
            {
                return new EmulatorLaunchResult(
                    Started: false,
                    Kind: kind,
                    InstanceIndex: instanceIndex,
                    LauncherPath: launcherPath,
                    Message: $"Failed to start {kind} launcher '{launcherPath}'.");
            }

            if (exitCode is { } code && code != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? "" : $": {stderr.Trim()}";
                return new EmulatorLaunchResult(
                    Started: false,
                    Kind: kind,
                    InstanceIndex: instanceIndex,
                    LauncherPath: launcherPath,
                    Message: $"{kind} launcher exited with code {code}{detail}");
            }

            return new EmulatorLaunchResult(
                Started: true,
                Kind: kind,
                InstanceIndex: instanceIndex,
                LauncherPath: launcherPath,
                Message: $"Issued {kind} launch for instance {instanceIndex} via '{fileName}'.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new EmulatorLaunchResult(
                Started: false,
                Kind: kind,
                InstanceIndex: instanceIndex,
                LauncherPath: launcherPath,
                Message: $"Failed to launch {kind} instance {instanceIndex}: {ex.Message}");
        }
    }

    private string? ResolveAllowlistedLauncherPath(EmulatorKind kind, string? emulatorPath)
    {
        if (!string.IsNullOrWhiteSpace(emulatorPath))
        {
            var trimmed = emulatorPath.Trim();
            // Only resolve allowlisted binary inside the supplied emulator root directory.
            var resolved = DefaultAdbEnvironment.ResolveLauncherPath(kind, trimmed, _adbEnv.FileExists);
            if (!string.IsNullOrWhiteSpace(resolved))
                return resolved;

            // Also allow if the caller passed the exact path to the allowlisted binary itself.
            if (string.Equals(Path.GetFileName(trimmed), ExpectedLauncherFileName(kind), StringComparison.OrdinalIgnoreCase) &&
                _adbEnv.FileExists(trimmed))
            {
                return Path.GetFullPath(trimmed);
            }

            return null;
        }

        var discovered = _adbEnv.DiscoverEmulators();
        foreach (var emu in discovered)
        {
            if (emu.Kind != kind)
                continue;
            if (!string.IsNullOrWhiteSpace(emu.LauncherPath) && _adbEnv.FileExists(emu.LauncherPath))
                return emu.LauncherPath;
            var resolved = DefaultAdbEnvironment.ResolveLauncherPath(kind, emu.RootDirectory, _adbEnv.FileExists);
            if (!string.IsNullOrWhiteSpace(resolved))
                return resolved;
        }

        return null;
    }

    private static Task<(bool Started, int? ExitCode, string StdErr)> StartAllowlistedProcessAsync(
        ProcessStartInfo psi,
        TimeSpan waitTimeout,
        CancellationToken ct)
        => StartAllowlistedProcessAsync(psi, waitTimeout, ct, onProcessStarted: null);

    internal static async Task<(bool Started, int? ExitCode, string StdErr)> StartAllowlistedProcessAsync(
        ProcessStartInfo psi,
        TimeSpan waitTimeout,
        CancellationToken ct,
        Action<int>? onProcessStarted)
    {
        using var proc = Process.Start(psi);
        if (proc is null)
            return (false, null, "");

        onProcessStarted?.Invoke(proc.Id);

        var stdoutDrainTask = psi.RedirectStandardOutput
            ? DrainReaderSafeAsync(proc.StandardOutput)
            : Task.CompletedTask;
        var stderrTask = psi.RedirectStandardError
            ? ReadBoundedSafeAsync(proc.StandardError, MaxCapturedStdErrChars)
            : Task.FromResult("");

        using var timeoutCts = new CancellationTokenSource(waitTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            try { await stdoutDrainTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            var stderr = "";
            try { stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            return (true, proc.ExitCode, stderr);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Launcher CLI may stay open while emulator starts; treat as started without killing emulator.
            return (true, null, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Kill only the launcher CLI process (no Job Object KILL_ON_JOB_CLOSE) so detached emulator VMs are spared.
            TryKillLauncherProcess(proc);
            throw;
        }
    }

    private static async Task DrainReaderSafeAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        try
        {
            while (await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) > 0)
            {
            }
        }
        catch
        {
            // Ignore stream closure / disposal when launcher outlives waitTimeout or is cancelled.
        }
    }

    private static async Task<string> ReadBoundedSafeAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder(Math.Min(maxChars, 1024));
        var buffer = new char[1024];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                var remaining = maxChars - sb.Length;
                if (remaining > 0)
                    sb.Append(buffer, 0, Math.Min(read, remaining));
            }
        }
        catch
        {
            // Ignore stream closure / disposal when launcher outlives waitTimeout or is cancelled.
        }

        return sb.ToString();
    }

    private static void TryKillLauncherProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: false);
        }
        catch
        {
            // Ignore race if process already exited.
        }
    }
}

public sealed record AndroidBootReadinessOptions(
    string AdbPath,
    string? RequestedDeviceId = null,
    string? AdbConnectTarget = null,
    EmulatorKind EmulatorKind = EmulatorKind.Unknown,
    int EmulatorIndex = 0,
    TimeSpan? Timeout = null,
    TimeSpan? PollInterval = null,
    TimeSpan? CommandTimeout = null,
    Action<string, string, string>? OnProgress = null);

public sealed record AndroidBootReadinessResult(
    bool Ready,
    string? DeviceId,
    string? FailureReasonCode,
    string Message,
    int ConnectAttempts,
    int PollAttempts);

/// <summary>
/// Retries `adb connect` for configured/default emulator TCP targets, polls `adb devices -l` until the
/// target serial is online, and polls Android boot completion (`sys.boot_completed=1`,
/// `init.svc.bootanim=stopped`, and `pm path android`) within a bounded timeout while honoring cancellation.
/// </summary>
public sealed class AndroidBootReadinessProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(1000);
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(5);

    private readonly IAdbCommandRunner _adbRunner;

    public AndroidBootReadinessProbe(IAdbCommandRunner? adbRunner = null)
    {
        _adbRunner = adbRunner ?? new DefaultAdbCommandRunner();
    }

    public static string? ResolveDefaultConnectTarget(EmulatorKind kind, int emulatorIndex)
    {
        if (emulatorIndex < 0)
            return null;

        return kind switch
        {
            EmulatorKind.MuMu12 => $"127.0.0.1:{16384 + emulatorIndex * 32}",
            EmulatorKind.LDPlayer => $"127.0.0.1:{5555 + emulatorIndex * 2}",
            _ => null
        };
    }

    public async Task<AndroidBootReadinessResult> WaitUntilReadyAsync(
        AndroidBootReadinessOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.AdbPath))
            throw new ArgumentException("AdbPath is required.", nameof(options));

        var timeout = options.Timeout ?? DefaultTimeout;
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Boot readiness timeout must be positive.");

        var pollInterval = options.PollInterval ?? DefaultPollInterval;
        if (pollInterval < TimeSpan.Zero)
            pollInterval = DefaultPollInterval;

        var cmdTimeout = options.CommandTimeout ?? DefaultCommandTimeout;
        var requestedId = string.IsNullOrWhiteSpace(options.RequestedDeviceId) ? null : options.RequestedDeviceId.Trim();
        var connectTarget = ResolveConnectTarget(options.AdbConnectTarget, requestedId, options.EmulatorKind, options.EmulatorIndex);

        var sw = Stopwatch.StartNew();
        string? onlineDeviceId = null;
        string? lastSeenDeviceId = null;
        var connectAttempts = 0;
        var pollAttempts = 0;
        var lastBootDetail = "waiting for ADB device";

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ComputeRemainingCommandTimeout(sw, timeout, cmdTimeout) is null)
                break;

            if (string.IsNullOrWhiteSpace(onlineDeviceId))
            {
                if (!string.IsNullOrWhiteSpace(connectTarget))
                {
                    var connectCmdTimeout = ComputeRemainingCommandTimeout(sw, timeout, cmdTimeout);
                    if (connectCmdTimeout is null)
                        break;

                    connectAttempts++;
                    options.OnProgress?.Invoke(
                        "maa.adb_connect_retry",
                        "ADB_CONNECT_RETRY",
                        $"Attempting adb connect {connectTarget} (attempt {connectAttempts}).");

                    await _adbRunner.RunTextAsync(
                        options.AdbPath,
                        ["connect", connectTarget],
                        connectCmdTimeout.Value,
                        cancellationToken).ConfigureAwait(false);
                }

                var devicesCmdTimeout = ComputeRemainingCommandTimeout(sw, timeout, cmdTimeout);
                if (devicesCmdTimeout is null)
                    break;

                var devRes = await _adbRunner.RunTextAsync(
                    options.AdbPath,
                    ["devices", "-l"],
                    devicesCmdTimeout.Value,
                    cancellationToken).ConfigureAwait(false);

                if (!devRes.TimedOut && devRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(devRes.StdOut))
                {
                    var parsed = AdbDeviceProvider.ParseAdbDevicesOutput(devRes.StdOut);
                    onlineDeviceId = SelectOnlineDevice(parsed, requestedId, connectTarget);
                    if (!string.IsNullOrWhiteSpace(onlineDeviceId))
                        lastSeenDeviceId = onlineDeviceId;
                }
            }

            if (!string.IsNullOrWhiteSpace(onlineDeviceId))
            {
                if (ComputeRemainingCommandTimeout(sw, timeout, cmdTimeout) is null)
                    break;

                pollAttempts++;
                options.OnProgress?.Invoke(
                    "maa.boot_poll",
                    "ANDROID_BOOT_POLLING",
                    $"Checking Android boot readiness on '{onlineDeviceId}' (poll {pollAttempts}).");

                var (ready, deviceLost, detail) = await CheckBootPropertiesAsync(
                    options.AdbPath,
                    onlineDeviceId,
                    sw,
                    timeout,
                    cmdTimeout,
                    cancellationToken).ConfigureAwait(false);

                lastBootDetail = detail;

                if (ready)
                {
                    options.OnProgress?.Invoke(
                        "maa.boot_ready",
                        "ANDROID_BOOT_READY",
                        $"Android device '{onlineDeviceId}' reported boot readiness (polls={pollAttempts}, connectAttempts={connectAttempts}).");

                    return new AndroidBootReadinessResult(
                        Ready: true,
                        DeviceId: onlineDeviceId,
                        FailureReasonCode: null,
                        Message: $"Android device '{onlineDeviceId}' is online and boot-ready.",
                        ConnectAttempts: connectAttempts,
                        PollAttempts: pollAttempts);
                }

                if (deviceLost)
                    onlineDeviceId = null;
            }

            var remaining = timeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
                break;

            var delay = pollInterval < remaining ? pollInterval : remaining;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        var timeoutMsg = $"Timed out after {timeout.TotalSeconds:0.#}s waiting for Android boot readiness ({lastBootDetail}).";
        options.OnProgress?.Invoke("maa.boot_timeout", "ANDROID_BOOT_TIMEOUT", timeoutMsg);

        return new AndroidBootReadinessResult(
            Ready: false,
            DeviceId: lastSeenDeviceId,
            FailureReasonCode: "ANDROID_BOOT_TIMEOUT",
            Message: timeoutMsg,
            ConnectAttempts: connectAttempts,
            PollAttempts: pollAttempts);
    }

    private static TimeSpan? ComputeRemainingCommandTimeout(
        Stopwatch sw,
        TimeSpan totalTimeout,
        TimeSpan maxCommandTimeout)
    {
        var remaining = totalTimeout - sw.Elapsed;
        if (remaining <= TimeSpan.Zero)
            return null;
        return remaining < maxCommandTimeout ? remaining : maxCommandTimeout;
    }

    private async Task<(bool Ready, bool DeviceLost, string Detail)> CheckBootPropertiesAsync(
        string adbPath,
        string deviceId,
        Stopwatch sw,
        TimeSpan totalTimeout,
        TimeSpan maxCommandTimeout,
        CancellationToken ct)
    {
        var bootCompletedTimeout = ComputeRemainingCommandTimeout(sw, totalTimeout, maxCommandTimeout);
        if (bootCompletedTimeout is null)
            return (false, false, "boot readiness timeout budget exhausted before sys.boot_completed");

        var bootCompleted = await _adbRunner.RunTextAsync(
            adbPath,
            ["-s", deviceId, "shell", "getprop", "sys.boot_completed"],
            bootCompletedTimeout.Value,
            ct).ConfigureAwait(false);

        if (IsDeviceLost(bootCompleted))
            return (false, true, $"device '{deviceId}' offline during sys.boot_completed check");
        if (bootCompleted.TimedOut || bootCompleted.ExitCode != 0 ||
            !string.Equals(bootCompleted.StdOut.Trim(), "1", StringComparison.Ordinal))
        {
            return (false, false, $"sys.boot_completed='{bootCompleted.StdOut.Trim()}'");
        }

        var bootAnimTimeout = ComputeRemainingCommandTimeout(sw, totalTimeout, maxCommandTimeout);
        if (bootAnimTimeout is null)
            return (false, false, "boot readiness timeout budget exhausted before init.svc.bootanim");

        var bootAnim = await _adbRunner.RunTextAsync(
            adbPath,
            ["-s", deviceId, "shell", "getprop", "init.svc.bootanim"],
            bootAnimTimeout.Value,
            ct).ConfigureAwait(false);

        if (IsDeviceLost(bootAnim))
            return (false, true, $"device '{deviceId}' offline during init.svc.bootanim check");
        if (bootAnim.TimedOut || bootAnim.ExitCode != 0 ||
            !string.Equals(bootAnim.StdOut.Trim(), "stopped", StringComparison.OrdinalIgnoreCase))
        {
            return (false, false, $"init.svc.bootanim='{bootAnim.StdOut.Trim()}'");
        }

        var pmPathTimeout = ComputeRemainingCommandTimeout(sw, totalTimeout, maxCommandTimeout);
        if (pmPathTimeout is null)
            return (false, false, "boot readiness timeout budget exhausted before pm path android");

        var pmPath = await _adbRunner.RunTextAsync(
            adbPath,
            ["-s", deviceId, "shell", "pm", "path", "android"],
            pmPathTimeout.Value,
            ct).ConfigureAwait(false);

        if (IsDeviceLost(pmPath))
            return (false, true, $"device '{deviceId}' offline during pm path android check");
        var pmOut = pmPath.StdOut.Trim();
        if (pmPath.TimedOut || pmPath.ExitCode != 0 ||
            !pmOut.StartsWith("package:", StringComparison.OrdinalIgnoreCase) ||
            pmOut.Length <= "package:".Length)
        {
            return (false, false, $"pm path android='{pmOut}'");
        }

        return (true, false, "boot ready");
    }

    private static bool IsDeviceLost(AdbTextCommandResult res)
    {
        if (res.ExitCode == 0 && !res.TimedOut)
            return false;

        return res.StdErr.Contains("offline", StringComparison.OrdinalIgnoreCase) ||
               res.StdErr.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               res.StdErr.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
               res.StdErr.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveConnectTarget(
        string? explicitTarget,
        string? requestedDeviceId,
        EmulatorKind kind,
        int index)
    {
        if (!string.IsNullOrWhiteSpace(explicitTarget))
            return explicitTarget.Trim();

        if (!string.IsNullOrWhiteSpace(requestedDeviceId) && requestedDeviceId.Contains(':', StringComparison.Ordinal))
            return requestedDeviceId;

        return ResolveDefaultConnectTarget(kind, index);
    }

    private static string? SelectOnlineDevice(
        IReadOnlyList<ParsedAdbDeviceLine> devices,
        string? requestedDeviceId,
        string? connectTarget)
    {
        if (!string.IsNullOrWhiteSpace(requestedDeviceId))
        {
            var exact = devices.FirstOrDefault(d =>
                string.Equals(d.Serial, requestedDeviceId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase));
            return exact?.Serial;
        }

        if (!string.IsNullOrWhiteSpace(connectTarget))
        {
            var byTarget = devices.FirstOrDefault(d =>
                string.Equals(d.Serial, connectTarget, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase));
            if (byTarget is not null)
                return byTarget.Serial;
        }

        return devices.FirstOrDefault(d => string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase))?.Serial;
    }
}
