using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Haa.Engine.Maa;

public sealed record AdbTextCommandResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut);

public sealed record AdbBinaryCommandResult(
    int ExitCode,
    byte[] StdOutBytes,
    string StdErr,
    bool TimedOut);

public interface IAdbCommandRunner
{
    Task<AdbTextCommandResult> RunTextAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    Task<AdbBinaryCommandResult> RunBinaryAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public enum EmulatorKind
{
    Unknown = 0,
    LDPlayer = 1,
    MuMu12 = 2
}

public sealed record DiscoveredEmulatorInfo(
    EmulatorKind Kind,
    string RootDirectory,
    string AdbPath,
    string? LauncherPath = null);

public interface IAdbEnvironment
{
    bool FileExists(string path);
    IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath);
    IReadOnlyList<DiscoveredEmulatorInfo> DiscoverEmulators(string? configuredAdbPath = null) => [];
}

public sealed partial class DefaultAdbEnvironment : IAdbEnvironment
{
    private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
    private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    private const uint RrfRtRegSz = 0x00000002;
    private const uint RrfRtRegExpandSz = 0x00000004;

    private static readonly (string ProcessName, EmulatorKind Kind, string[] RelativeAdbPaths)[] EmulatorProcessRules =
    [
        ("dnplayer", EmulatorKind.LDPlayer, ["adb.exe"]),
        ("adb", EmulatorKind.Unknown, ["adb.exe"]),
        ("MuMuPlayer", EmulatorKind.MuMu12, ["adb.exe", @"..\shell\adb.exe", @"..\..\shell\adb.exe", @"nx_main\adb.exe"]),
        ("MuMuNxDevice", EmulatorKind.MuMu12, ["adb.exe", @"..\nx_main\adb.exe", @"..\shell\adb.exe"]),
        ("MuMuVMMHeadless", EmulatorKind.MuMu12, ["adb.exe", @"..\shell\adb.exe", @"..\..\shell\adb.exe"]),
        ("HD-Player", EmulatorKind.Unknown, ["HD-Adb.exe", "adb.exe"]),
        ("Nox", EmulatorKind.Unknown, ["nox_adb.exe", "adb.exe"]),
        ("MEmu", EmulatorKind.Unknown, ["adb.exe"])
    ];

    private static readonly (EmulatorKind Kind, string AdbPath)[] KnownWindowsAdbPaths =
    [
        (EmulatorKind.LDPlayer, @"C:\LDPlayer\LDPlayer9\adb.exe"),
        (EmulatorKind.LDPlayer, @"D:\LDPlayer\LDPlayer9\adb.exe"),
        (EmulatorKind.LDPlayer, @"E:\LDPlayer\LDPlayer9\adb.exe"),
        (EmulatorKind.LDPlayer, @"C:\leidian\LDPlayer9\adb.exe"),
        (EmulatorKind.LDPlayer, @"D:\leidian\LDPlayer9\adb.exe"),
        (EmulatorKind.LDPlayer, @"E:\leidian\LDPlayer9\adb.exe"),
        (EmulatorKind.LDPlayer, @"C:\雷电模拟器\LDPlayer9\adb.exe"),
        (EmulatorKind.LDPlayer, @"D:\雷电模拟器\LDPlayer9\adb.exe"),
        (EmulatorKind.LDPlayer, @"E:\雷电模拟器\LDPlayer9\adb.exe"),
        (EmulatorKind.MuMu12, @"C:\Program Files\Netease\MuMuPlayer-12.0\shell\adb.exe"),
        (EmulatorKind.MuMu12, @"C:\Program Files\Netease\MuMuPlayer-12.0\nx_main\adb.exe"),
        (EmulatorKind.MuMu12, @"D:\Program Files\Netease\MuMuPlayer-12.0\shell\adb.exe"),
        (EmulatorKind.MuMu12, @"D:\Program Files\Netease\MuMuPlayer-12.0\nx_main\adb.exe"),
        (EmulatorKind.MuMu12, @"C:\Program Files\Netease\MuMuPlayerGlobal-12.0\shell\adb.exe"),
        (EmulatorKind.Unknown, @"C:\Program Files\BlueStacks_nxt\HD-Adb.exe"),
        (EmulatorKind.Unknown, @"C:\Program Files\BlueStacks_nxt_cn\HD-Adb.exe")
    ];

    public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath)
    {
        var (adbPaths, _) = DiscoverInternal(configuredAdbPath);
        return adbPaths;
    }

    public IReadOnlyList<DiscoveredEmulatorInfo> DiscoverEmulators(string? configuredAdbPath = null)
    {
        var (_, emulators) = DiscoverInternal(configuredAdbPath);
        return emulators;
    }

    public static string? ResolveLauncherPath(
        EmulatorKind kind,
        string? rootDirectory,
        Func<string, bool>? fileExists = null)
    {
        if (kind == EmulatorKind.Unknown || string.IsNullOrWhiteSpace(rootDirectory))
            return null;

        var exists = fileExists ?? File.Exists;
        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(rootDirectory.Trim());
        }
        catch
        {
            return null;
        }

        string[] candidates = kind switch
        {
            EmulatorKind.LDPlayer =>
            [
                Path.Combine(fullRoot, "dnconsole.exe")
            ],
            EmulatorKind.MuMu12 =>
            [
                Path.Combine(fullRoot, "shell", "MuMuManager.exe"),
                Path.Combine(fullRoot, "nx_main", "MuMuManager.exe"),
                Path.Combine(fullRoot, "MuMuManager.exe")
            ],
            _ => []
        };

        foreach (var candidate in candidates)
        {
            if (exists(candidate))
                return candidate;
        }

        return null;
    }

    public static DiscoveredEmulatorInfo? TryInferEmulatorFromAdbPath(
        string? adbPath,
        Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(adbPath))
            return null;

        var exists = fileExists ?? File.Exists;
        string fullAdb;
        try
        {
            fullAdb = Path.GetFullPath(adbPath.Trim());
        }
        catch
        {
            return null;
        }

        var adbDir = Path.GetDirectoryName(fullAdb);
        if (string.IsNullOrWhiteSpace(adbDir))
            return null;

        var parentDir = Path.GetDirectoryName(adbDir);
        var leafName = Path.GetFileName(adbDir);

        // Check MuMu 12 layout (<root>/shell/adb.exe, <root>/nx_main/adb.exe, or <root>/adb.exe)
        var mumuRoot = (string.Equals(leafName, "shell", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leafName, "nx_main", StringComparison.OrdinalIgnoreCase)) &&
                       !string.IsNullOrWhiteSpace(parentDir)
            ? parentDir
            : adbDir;

        var mumuLauncher = ResolveLauncherPath(EmulatorKind.MuMu12, mumuRoot, exists);
        if (mumuLauncher is not null ||
            mumuRoot.Contains("mumu", StringComparison.OrdinalIgnoreCase))
        {
            return new DiscoveredEmulatorInfo(EmulatorKind.MuMu12, mumuRoot, fullAdb, mumuLauncher);
        }

        // Check LDPlayer layout (<root>/adb.exe + <root>/dnconsole.exe or <root>/dnplayer.exe)
        var ldLauncher = ResolveLauncherPath(EmulatorKind.LDPlayer, adbDir, exists);
        if (ldLauncher is not null ||
            exists(Path.Combine(adbDir, "dnplayer.exe")) ||
            adbDir.Contains("ldplayer", StringComparison.OrdinalIgnoreCase) ||
            adbDir.Contains("leidian", StringComparison.OrdinalIgnoreCase) ||
            adbDir.Contains("雷电", StringComparison.OrdinalIgnoreCase))
        {
            return new DiscoveredEmulatorInfo(EmulatorKind.LDPlayer, adbDir, fullAdb, ldLauncher);
        }

        return null;
    }

    private (List<string> AdbPaths, List<DiscoveredEmulatorInfo> Emulators) DiscoverInternal(string? configuredAdbPath)
    {
        var results = new List<string>();
        var seenAdb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emulators = new List<DiscoveredEmulatorInfo>();
        var seenEmulators = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryRecordEmulator(EmulatorKind kind, string? rootDir, string fullAdbPath)
        {
            if (kind == EmulatorKind.Unknown)
                return;

            var resolvedRoot = ResolveEmulatorRoot(kind, rootDir, fullAdbPath);
            if (string.IsNullOrWhiteSpace(resolvedRoot))
                return;

            var key = $"{kind}|{resolvedRoot}";
            if (!seenEmulators.Add(key))
                return;

            var launcher = ResolveLauncherPath(kind, resolvedRoot);
            emulators.Add(new DiscoveredEmulatorInfo(kind, resolvedRoot, fullAdbPath, launcher));
        }

        string? TryAdd(string? path, EmulatorKind kind = EmulatorKind.Unknown, string? knownRootDir = null)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                var full = Path.GetFullPath(path.Trim());
                if (!File.Exists(full))
                    return null;

                if (seenAdb.Add(full))
                    results.Add(full);

                if (kind != EmulatorKind.Unknown)
                {
                    TryRecordEmulator(kind, knownRootDir, full);
                }
                else
                {
                    var inferred = TryInferEmulatorFromAdbPath(full);
                    if (inferred is not null)
                        TryRecordEmulator(inferred.Kind, inferred.RootDirectory, full);
                }

                return full;
            }
            catch
            {
                // Ignore malformed paths.
                return null;
            }
        }

        // 1. Explicit configured path and HAA_ADB_PATH environment variable take highest priority.
        TryAdd(configuredAdbPath);
        TryAdd(Environment.GetEnvironmentVariable("HAA_ADB_PATH"));

        // 2. Running emulator & adb processes (LDPlayer, MuMu 12, BlueStacks, Nox, MEmu).
        if (OperatingSystem.IsWindows())
        {
            foreach (var (procName, kind, relPaths) in EmulatorProcessRules)
            {
                Process[] procs;
                try
                {
                    procs = Process.GetProcessesByName(procName);
                }
                catch
                {
                    continue;
                }

                foreach (var p in procs)
                {
                    try
                    {
                        var exe = p.MainModule?.FileName;
                        var dir = string.IsNullOrWhiteSpace(exe) ? null : Path.GetDirectoryName(exe);
                        if (!string.IsNullOrWhiteSpace(dir))
                        {
                            foreach (var rel in relPaths)
                                TryAdd(Path.Combine(dir, rel), kind);
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible elevated processes.
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }

            // 3. Windows Registry installation paths (LDPlayer 14/9, MuMu 12, BlueStacks) via advapi32.dll.
            foreach (var subKey in new[] { @"Software\leidian\ldplayer14", @"Software\leidian\ldplayer9", @"Software\ChangZhi\dnplayer2" })
            {
                var installDir = TryReadRegistryString(HkeyCurrentUser, subKey, "InstallDir");
                if (!string.IsNullOrWhiteSpace(installDir))
                    TryAdd(Path.Combine(installDir, "adb.exe"), EmulatorKind.LDPlayer, installDir);
            }

            foreach (var (rootKey, subKey, valName) in new[]
            {
                (HkeyLocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayer-12.0", "InstallLocation"),
                (HkeyLocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayerGlobal-12.0", "InstallLocation"),
                (HkeyCurrentUser, @"SOFTWARE\Netease\MuMuPlayer-12.0", "InstallDir")
            })
            {
                var dir = TryReadRegistryString(rootKey, subKey, valName);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    TryAdd(Path.Combine(dir, "shell", "adb.exe"), EmulatorKind.MuMu12, dir);
                    TryAdd(Path.Combine(dir, "nx_main", "adb.exe"), EmulatorKind.MuMu12, dir);
                    TryAdd(Path.Combine(dir, "adb.exe"), EmulatorKind.MuMu12, dir);
                }
            }

            // 4. Known Windows LDPlayer / MuMu / BlueStacks installation paths.
            foreach (var (kind, path) in KnownWindowsAdbPaths)
                TryAdd(path, kind);
        }

        // 5. ANDROID_HOME / ANDROID_SDK_ROOT platform-tools.
        var adbFile = OperatingSystem.IsWindows() ? "adb.exe" : "adb";
        foreach (var envVar in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var sdk = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(sdk))
                TryAdd(Path.Combine(sdk, "platform-tools", adbFile));
        }

        // 6. PATH search.
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                TryAdd(Path.Combine(segment.Trim(), adbFile));
        }

        return (results, emulators);
    }

    private static string? ResolveEmulatorRoot(EmulatorKind kind, string? knownRootDir, string fullAdbPath)
    {
        if (!string.IsNullOrWhiteSpace(knownRootDir))
        {
            try
            {
                return Path.GetFullPath(knownRootDir.Trim());
            }
            catch
            {
                // Fall back to adbPath parent.
            }
        }

        var adbDir = Path.GetDirectoryName(fullAdbPath);
        if (string.IsNullOrWhiteSpace(adbDir))
            return null;

        if (kind == EmulatorKind.MuMu12)
        {
            var leaf = Path.GetFileName(adbDir);
            if (string.Equals(leaf, "shell", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(leaf, "nx_main", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(adbDir) ?? adbDir;
            }
        }

        return adbDir;
    }

    private static string? TryReadRegistryString(nint rootKey, string subKey, string valueName)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            uint sizeBytes = 0;
            var rc = RegGetValueW(
                rootKey,
                subKey,
                valueName,
                RrfRtRegSz | RrfRtRegExpandSz,
                out _,
                nint.Zero,
                ref sizeBytes);
            if (rc != 0 || sizeBytes < 2 || sizeBytes > 32768)
                return null;

            var charCount = (int)(sizeBytes / sizeof(char));
            var buffer = new char[charCount];
            unsafe
            {
                fixed (char* ptr = buffer)
                {
                    rc = RegGetValueW(
                        rootKey,
                        subKey,
                        valueName,
                        RrfRtRegSz | RrfRtRegExpandSz,
                        out _,
                        (nint)ptr,
                        ref sizeBytes);
                }
            }
            if (rc != 0)
                return null;

            return new string(buffer).TrimEnd('\0').Trim();
        }
        catch
        {
            return null;
        }
    }

    [LibraryImport("advapi32.dll", EntryPoint = "RegGetValueW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegGetValueW(
        nint hkey,
        string? lpSubKey,
        string? lpValue,
        uint dwFlags,
        out uint pdwType,
        nint pvData,
        ref uint pcbData);
}

public sealed class DefaultAdbCommandRunner : IAdbCommandRunner
{
    public async Task<AdbTextCommandResult> RunTextAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var psi = CreateStartInfo(executablePath, arguments, redirectText: true);
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start ADB process '{executablePath}'.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        var (exited, timedOut) = await WaitWithTimeoutAsync(proc, timeout, cancellationToken).ConfigureAwait(false);
        if (!exited)
            TryKillTree(proc);

        var stdout = await SafeReadAsync(stdoutTask, "").ConfigureAwait(false);
        var stderr = await SafeReadAsync(stderrTask, "").ConfigureAwait(false);
        var exitCode = timedOut ? -1 : SafeExitCode(proc);
        return new AdbTextCommandResult(exitCode, stdout, stderr, timedOut);
    }

    public async Task<AdbBinaryCommandResult> RunBinaryAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var psi = CreateStartInfo(executablePath, arguments, redirectText: false);
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start ADB process '{executablePath}'.");

        var stdoutTask = ReadAllBytesAsync(proc.StandardOutput.BaseStream);
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        var (exited, timedOut) = await WaitWithTimeoutAsync(proc, timeout, cancellationToken).ConfigureAwait(false);
        if (!exited)
            TryKillTree(proc);

        var bytes = await SafeReadAsync(stdoutTask, Array.Empty<byte>()).ConfigureAwait(false);
        var stderr = await SafeReadAsync(stderrTask, "").ConfigureAwait(false);
        var exitCode = timedOut ? -1 : SafeExitCode(proc);
        return new AdbBinaryCommandResult(exitCode, bytes, stderr, timedOut);
    }

    private static ProcessStartInfo CreateStartInfo(string executablePath, IReadOnlyList<string> arguments, bool redirectText)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (redirectText)
            psi.StandardOutputEncoding = Encoding.UTF8;

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        return psi;
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static async Task<(bool Exited, bool TimedOut)> WaitWithTimeoutAsync(
        Process proc,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            return (true, false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return (false, true);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            throw;
        }
    }

    private static async Task<T> SafeReadAsync<T>(Task<T> task, T fallback)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
            return fallback;
        }
    }

    private static int SafeExitCode(Process proc)
    {
        try { return proc.HasExited ? proc.ExitCode : -1; }
        catch { return -1; }
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore race on exit.
        }
    }
}
