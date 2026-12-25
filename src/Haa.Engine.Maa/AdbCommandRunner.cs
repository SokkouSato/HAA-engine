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

public interface IAdbEnvironment
{
    bool FileExists(string path);
    IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath);
}

public sealed partial class DefaultAdbEnvironment : IAdbEnvironment
{
    private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
    private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    private const uint RrfRtRegSz = 0x00000002;
    private const uint RrfRtRegExpandSz = 0x00000004;

    private static readonly (string ProcessName, string[] RelativeAdbPaths)[] EmulatorProcessRules =
    [
        ("dnplayer", ["adb.exe"]),
        ("adb", ["adb.exe"]),
        ("MuMuPlayer", ["adb.exe", @"..\shell\adb.exe", @"..\..\shell\adb.exe", @"nx_main\adb.exe"]),
        ("MuMuNxDevice", ["adb.exe", @"..\nx_main\adb.exe", @"..\shell\adb.exe"]),
        ("MuMuVMMHeadless", ["adb.exe", @"..\shell\adb.exe", @"..\..\shell\adb.exe"]),
        ("HD-Player", ["HD-Adb.exe", "adb.exe"]),
        ("Nox", ["nox_adb.exe", "adb.exe"]),
        ("MEmu", ["adb.exe"])
    ];

    private static readonly string[] KnownWindowsAdbPaths =
    [
        @"C:\LDPlayer\LDPlayer9\adb.exe",
        @"D:\LDPlayer\LDPlayer9\adb.exe",
        @"E:\LDPlayer\LDPlayer9\adb.exe",
        @"C:\leidian\LDPlayer9\adb.exe",
        @"D:\leidian\LDPlayer9\adb.exe",
        @"E:\leidian\LDPlayer9\adb.exe",
        @"C:\雷电模拟器\LDPlayer9\adb.exe",
        @"D:\雷电模拟器\LDPlayer9\adb.exe",
        @"E:\雷电模拟器\LDPlayer9\adb.exe",
        @"C:\Program Files\Netease\MuMuPlayer-12.0\shell\adb.exe",
        @"C:\Program Files\Netease\MuMuPlayer-12.0\nx_main\adb.exe",
        @"D:\Program Files\Netease\MuMuPlayer-12.0\shell\adb.exe",
        @"D:\Program Files\Netease\MuMuPlayer-12.0\nx_main\adb.exe",
        @"C:\Program Files\Netease\MuMuPlayerGlobal-12.0\shell\adb.exe",
        @"C:\Program Files\BlueStacks_nxt\HD-Adb.exe",
        @"C:\Program Files\BlueStacks_nxt_cn\HD-Adb.exe"
    ];

    public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                var full = Path.GetFullPath(path.Trim());
                if (File.Exists(full) && seen.Add(full))
                    results.Add(full);
            }
            catch
            {
                // Ignore malformed paths.
            }
        }

        // 1. Explicit configured path and HAA_ADB_PATH environment variable take highest priority.
        TryAdd(configuredAdbPath);
        TryAdd(Environment.GetEnvironmentVariable("HAA_ADB_PATH"));

        // 2. Running emulator & adb processes (LDPlayer, MuMu 12, BlueStacks, Nox, MEmu).
        if (OperatingSystem.IsWindows())
        {
            foreach (var (procName, relPaths) in EmulatorProcessRules)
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
                                TryAdd(Path.Combine(dir, rel));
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
                    TryAdd(Path.Combine(installDir, "adb.exe"));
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
                    TryAdd(Path.Combine(dir, "shell", "adb.exe"));
                    TryAdd(Path.Combine(dir, "nx_main", "adb.exe"));
                    TryAdd(Path.Combine(dir, "adb.exe"));
                }
            }

            // 4. Known Windows LDPlayer / MuMu / BlueStacks installation paths.
            foreach (var path in KnownWindowsAdbPaths)
                TryAdd(path);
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

        return results;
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
