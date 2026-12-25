using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Haa.Engine.Maa;

public enum MaaStatus : int
{
    Invalid = 0,
    Pending = 1000,
    Running = 2000,
    Succeeded = 3000,
    Failed = 4000,
    Cancelled = 6000
}

public enum MaaGlobalOption : int
{
    Invalid = 0,
    LogDir = 1,
    SaveDraw = 2,
    StdoutLevel = 4,
    ShowHitDraw = 5,
    DebugMode = 6,
    SaveOnError = 7,
    DrawQuality = 8
}

public enum MaaCtrlOption : int
{
    Invalid = 0,
    ScreenshotTargetLongSide = 1,
    ScreenshotTargetShortSide = 2,
    ScreenshotUseRawSize = 3
}

public enum MaaResOption : int
{
    Invalid = 0,
    InferenceDevice = 1,
    InferenceExecutionProvider = 2
}

public enum MaaInferenceExecutionProvider : int
{
    Auto = 0,
    CPU = 1,
    DirectML = 2,
    WebGPU = 5
}

/// <summary>
/// Raw UInt64 bitmask constants matching MaaFramework v6.x ABI.
/// </summary>
public static class MaaAdbScreencapMethods
{
    public const ulong Null = 0;
    public const ulong EncodeToFileAndPull = 1UL << 0;
    public const ulong Encode = 1UL << 1;
    public const ulong RawWithGzip = 1UL << 2;
    public const ulong RawByNetcat = 1UL << 3;
    public const ulong MinicapDirect = 1UL << 4;
    public const ulong MinicapStream = 1UL << 5;
    public const ulong EmulatorExtras = 1UL << 6;

    public const ulong All = ~0UL;
    public const ulong Default = All & ~RawByNetcat & ~MinicapDirect & ~MinicapStream;
}

public static class MaaAdbInputMethods
{
    public const ulong Null = 0;
    public const ulong AdbShell = 1UL << 0;
    public const ulong MinitouchAndAdbKey = 1UL << 1;
    public const ulong Maatouch = 1UL << 2;
    public const ulong EmulatorExtras = 1UL << 3;

    public const ulong All = ~0UL;
    public const ulong Default = All & ~EmulatorExtras;
}

public sealed record MaaRuntimeProbeResult(
    bool Found,
    string? RuntimeDirectory,
    string? FrameworkLibraryPath,
    string? AgentClientLibraryPath,
    IReadOnlyList<string> SearchedDirectories,
    bool NativeLibraryLoaded = false,
    string? MaaVersion = null,
    string? NativeLoadError = null,
    string? AdbPath = null,
    bool AdbFound = false,
    int OnlineDeviceCount = 0,
    IReadOnlyList<string>? OnlineDeviceIds = null,
    string? AdbError = null);

/// <summary>
/// Locates and safely probes native MaaFramework.dll / MaaAgentClient.dll and ADB readiness
/// without throwing unhandled DllNotFoundException.
/// </summary>
public static class MaaRuntimeLocator
{
    public static string FrameworkFileName => OperatingSystem.IsWindows() ? "MaaFramework.dll" : "libMaaFramework.so";
    public static string AgentClientFileName => OperatingSystem.IsWindows() ? "MaaAgentClient.dll" : "libMaaAgentClient.so";

    public static MaaRuntimeProbeResult Probe(string? configuredRuntimeDir, string workspaceRoot)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            try
            {
                var full = Path.GetFullPath(dir.Trim());
                if (seen.Add(full))
                    candidates.Add(full);
            }
            catch
            {
                // Ignore invalid path strings.
            }
        }

        AddDir(configuredRuntimeDir);
        if (!string.IsNullOrWhiteSpace(configuredRuntimeDir))
        {
            AddDir(Path.Combine(configuredRuntimeDir, "bin"));
            AddDir(Path.Combine(configuredRuntimeDir, "runtimes", "win-x64", "native"));
        }
        AddDir(Environment.GetEnvironmentVariable("MAAFW_BINARY_PATH"));
        AddDir(Environment.GetEnvironmentVariable("HAA_MAA_RUNTIME_DIR"));
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            AddDir(workspaceRoot);
            AddDir(Path.Combine(workspaceRoot, "bin"));
            AddDir(Path.Combine(workspaceRoot, "runtimes", "win-x64", "native"));
            AddDir(Path.Combine(workspaceRoot, ".venv", "Lib", "site-packages", "maa", "bin"));
        }
        AddDir(AppContext.BaseDirectory);

        foreach (var dir in candidates)
        {
            var fw = Path.Combine(dir, FrameworkFileName);
            if (File.Exists(fw))
            {
                var agent = Path.Combine(dir, AgentClientFileName);
                return new MaaRuntimeProbeResult(
                    Found: true,
                    RuntimeDirectory: dir,
                    FrameworkLibraryPath: fw,
                    AgentClientLibraryPath: File.Exists(agent) ? agent : null,
                    SearchedDirectories: candidates);
            }
        }

        return new MaaRuntimeProbeResult(
            Found: false,
            RuntimeDirectory: null,
            FrameworkLibraryPath: null,
            AgentClientLibraryPath: null,
            SearchedDirectories: candidates);
    }

    /// <summary>
    /// Safely probes native MaaFramework.dll (loading via NativeLibrary.TryLoad and reading MaaVersion())
    /// plus ADB binary presence and online device list.
    /// </summary>
    public static MaaRuntimeProbeResult ProbeRuntime(string? maaRoot, string? adbPath)
        => ProbeRuntimeAsync(maaRoot, adbPath, workspaceRoot: null).GetAwaiter().GetResult();

    public static async Task<MaaRuntimeProbeResult> ProbeRuntimeAsync(
        string? maaRoot,
        string? adbPath,
        string? workspaceRoot = null,
        IAdbCommandRunner? adbRunner = null,
        IAdbEnvironment? adbEnv = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var fileProbe = Probe(maaRoot, workspaceRoot ?? "");
        var nativeLoaded = false;
        string? maaVersion = null;
        string? nativeLoadError = null;

        if (fileProbe.Found &&
            !string.IsNullOrWhiteSpace(fileProbe.RuntimeDirectory) &&
            !string.IsNullOrWhiteSpace(fileProbe.FrameworkLibraryPath))
        {
            (nativeLoaded, maaVersion, nativeLoadError) = TryLoadFrameworkAndReadVersion(
                fileProbe.RuntimeDirectory,
                fileProbe.FrameworkLibraryPath);
        }

        var env = adbEnv ?? new DefaultAdbEnvironment();
        var runner = adbRunner ?? new DefaultAdbCommandRunner();
        var adbCandidates = env.DiscoverCandidateAdbPaths(adbPath);
        var primaryAdb = adbCandidates.Count > 0 ? adbCandidates[0] : null;
        var adbFound = !string.IsNullOrWhiteSpace(primaryAdb);
        var onlineIds = new List<string>();
        string? adbError = null;

        if (adbFound)
        {
            var seenSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var anySuccess = false;
            string? lastErr = null;

            foreach (var candidateAdb in adbCandidates)
            {
                var res = await runner.RunTextAsync(
                        candidateAdb,
                        ["devices", "-l"],
                        TimeSpan.FromSeconds(3),
                        cancellationToken)
                    .ConfigureAwait(false);

                if (res.TimedOut)
                {
                    lastErr = $"ADB devices query timed out for '{candidateAdb}'.";
                    continue;
                }
                if (res.ExitCode != 0)
                {
                    lastErr = $"ADB exited with code {res.ExitCode}: {res.StdErr.Trim()}";
                    continue;
                }

                anySuccess = true;
                var parsed = AdbDeviceProvider.ParseAdbDevicesOutput(res.StdOut);
                foreach (var dev in parsed)
                {
                    if (string.Equals(dev.State, "device", StringComparison.OrdinalIgnoreCase) &&
                        seenSerials.Add(dev.Serial))
                    {
                        onlineIds.Add(dev.Serial);
                        primaryAdb = candidateAdb;
                    }
                }
            }

            if (!anySuccess && !string.IsNullOrWhiteSpace(lastErr))
                adbError = lastErr;
        }
        else
        {
            adbError = "No ADB executable found.";
        }

        return fileProbe with
        {
            NativeLibraryLoaded = nativeLoaded,
            MaaVersion = maaVersion,
            NativeLoadError = nativeLoadError,
            AdbPath = primaryAdb,
            AdbFound = adbFound,
            OnlineDeviceCount = onlineIds.Count,
            OnlineDeviceIds = onlineIds,
            AdbError = adbError
        };
    }

    internal static (bool Loaded, string? Version, string? Error) TryLoadFrameworkAndReadVersion(
        string runtimeDirectory,
        string frameworkLibraryPath)
    {
        try
        {
            MaaNativeInterop.RegisterNativeSearchPaths(runtimeDirectory);

            if (!NativeLibrary.TryLoad(frameworkLibraryPath, out var handle))
            {
                return (false, null, $"NativeLibrary.TryLoad failed for '{frameworkLibraryPath}'.");
            }

            if (!NativeLibrary.TryGetExport(handle, "MaaVersion", out var versionExport))
            {
                return (true, null, "Loaded library does not export MaaVersion.");
            }

            string? version;
            unsafe
            {
                var fn = (delegate* unmanaged[Cdecl]<nint>)versionExport;
                var ptr = fn();
                version = ptr == nint.Zero ? null : Marshal.PtrToStringUTF8(ptr);
            }

            return (true, string.IsNullOrWhiteSpace(version) ? null : version.Trim(), null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }
}

/// <summary>
/// Thin NativeAOT-compatible P/Invoke bindings to MaaFramework.dll and MaaAgentClient.dll,
/// ABI-aligned with MaaFramework v6.x C API.
/// </summary>
public static partial class MaaNativeInterop
{
    private const string FrameworkDll = "MaaFramework";
    private const string AgentClientDll = "MaaAgentClient";

    private static readonly object ResolverLock = new();
    private static bool _resolverInstalled;
    private static readonly List<string> SearchDirectories = [];

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint AddDllDirectory(string newDirectory);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDefaultDllDirectories(uint directoryFlags);

    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;

    public static void RegisterNativeSearchPaths(params string[] directories)
    {
        lock (ResolverLock)
        {
            foreach (var dir in directories)
            {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                var full = Path.GetFullPath(dir);
                if (!Directory.Exists(full))
                    continue;
                if (!SearchDirectories.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    SearchDirectories.Add(full);
                    if (OperatingSystem.IsWindows())
                    {
                        try
                        {
                            SetDefaultDllDirectories(LoadLibrarySearchDefaultDirs);
                            AddDllDirectory(full);
                        }
                        catch
                        {
                            // Ignore restricted loader policy.
                        }
                    }
                }
            }

            if (!_resolverInstalled)
            {
                _resolverInstalled = true;
                NativeLibrary.SetDllImportResolver(typeof(MaaNativeInterop).Assembly, ResolveNativeLibrary);
            }
        }
    }

    private static nint ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!libraryName.StartsWith("Maa", StringComparison.OrdinalIgnoreCase))
            return nint.Zero;

        var fileName = OperatingSystem.IsWindows()
            ? (libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? libraryName : libraryName + ".dll")
            : (libraryName.StartsWith("lib", StringComparison.Ordinal) ? libraryName : "lib" + libraryName + ".so");

        List<string> dirs;
        lock (ResolverLock)
            dirs = [.. SearchDirectories];

        if (!string.IsNullOrEmpty(AppContext.BaseDirectory) &&
            !dirs.Contains(AppContext.BaseDirectory, StringComparer.OrdinalIgnoreCase))
        {
            dirs.Insert(0, AppContext.BaseDirectory);
        }

        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }

        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var fallback) ? fallback : nint.Zero;
    }

    // ---- Global & Version ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaVersion();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaGlobalSetOption(MaaGlobalOption key, nint value, ulong valSize);

    // ---- StringBuffer ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaStringBufferCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaStringBufferDestroy(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaStringBufferGet(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nuint MaaStringBufferSize(nint handle);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaStringBufferSet(nint handle, string str);

    // ---- StringListBuffer ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaStringListBufferCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaStringListBufferDestroy(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaStringListBufferIsEmpty(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaStringListBufferClear(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nuint MaaStringListBufferSize(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaStringListBufferAt(nint handle, nuint index);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaStringListBufferAppend(nint handle, nint valueStringBuffer);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaStringListBufferRemove(nint handle, nuint index);

    // ---- ImageBuffer ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaImageBufferCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaImageBufferDestroy(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaImageBufferGetRawData(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaImageBufferWidth(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaImageBufferHeight(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaImageBufferChannels(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaImageBufferIsEmpty(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaImageBufferSetRawData(nint handle, nint data, int width, int height, int type);

    // ---- RectBuffer ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaRectCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaRectDestroy(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaRectGetX(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaRectGetY(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaRectGetW(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaRectGetH(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaRectSet(nint handle, int x, int y, int w, int h);

    // ---- Controller ----

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaAdbControllerCreate(
        string adbPath,
        string address,
        ulong screencapMethods,
        ulong inputMethods,
        string configJson,
        string agentPath);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaControllerDestroy(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerSetOption(nint ctrl, MaaCtrlOption key, nint value, ulong valSize);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostConnection(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostScreencap(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerCachedImage(nint ctrl, nint imageBuffer);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerConnected(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaControllerStatus(nint ctrl, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaControllerWait(nint ctrl, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerGetResolution(nint ctrl, out int width, out int height);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerGetUuid(nint ctrl, nint stringBuffer);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostClickV2(nint ctrl, int x, int y, int contact, int pressure);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostTouchDown(nint ctrl, int contact, int x, int y, int pressure);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostTouchMove(nint ctrl, int contact, int x, int y, int pressure);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostTouchUp(nint ctrl, int contact);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostSwipe(nint ctrl, int x1, int y1, int x2, int y2, int duration);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostClickKey(nint ctrl, int keycode);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostInputText(nint ctrl, string text);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostStartApp(nint ctrl, string intent);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostStopApp(nint ctrl, string intent);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostKeyDown(nint ctrl, int keycode);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostKeyUp(nint ctrl, int keycode);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostScroll(nint ctrl, int dx, int dy);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostShell(nint ctrl, string cmd, long timeout);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerGetShellOutput(nint ctrl, nint outStringBuffer);

    // ---- Resource ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaResourceCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaResourceDestroy(nint res);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaResourcePostBundle(nint res, string path);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceSetOption(nint res, MaaResOption key, nint value, ulong valSize);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaResourceStatus(nint res, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaResourceWait(nint res, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceLoaded(nint res);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceClear(nint res);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceRegisterCustomRecognition(
        nint res,
        string name,
        nint recognizerCallback,
        nint transArg);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceUnregisterCustomRecognition(nint res, string name);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceClearCustomRecognition(nint res);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceRegisterCustomAction(
        nint res,
        string name,
        nint actionCallback,
        nint transArg);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceUnregisterCustomAction(nint res, string name);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceClearCustomAction(nint res);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceOverridePipeline(nint res, string pipelineOverrideJson);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceOverrideNext(nint res, string nodeName, nint nextListBuffer);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceOverrideImage(nint res, string imageName, nint imageBuffer);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceGetNodeData(nint res, string nodeName, nint outStringBuffer);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceGetHash(nint res, nint outStringBuffer);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceGetNodeList(nint res, nint outStringListBuffer);

    // ---- Context ----

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaContextRunTask(nint context, string entry, string pipelineOverrideJson);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaContextRunRecognition(
        nint context,
        string entry,
        string pipelineOverrideJson,
        nint imageBuffer);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaContextRunAction(
        nint context,
        string entry,
        string pipelineOverrideJson,
        nint boxRectHandle,
        string recoDetail);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaContextGetNodeData(nint context, string name, nint outStringBuffer);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaContextGetTaskId(nint context);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaContextGetTasker(nint context);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaContextOverridePipeline(nint context, string pipelineOverrideJson);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaContextOverrideNext(nint context, string nodeName, nint nextListBuffer);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaContextOverrideImage(nint context, string imageName, nint imageBuffer);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaContextClone(nint context);

    // ---- Tasker ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaTaskerCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaTaskerDestroy(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerBindResource(nint tasker, nint res);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerBindController(nint tasker, nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerInited(nint tasker);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerPostTask(nint tasker, string entry, string pipelineOverrideJson);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaTaskerStatus(nint tasker, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaTaskerWait(nint tasker, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerPostStop(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerRunning(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerStopping(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerAddSink(nint tasker, nint callbackPtr, nint transArg);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaTaskerRemoveSink(nint tasker, long sinkId);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaTaskerGetResource(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaTaskerGetController(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerGetRecognitionDetail(
        nint tasker,
        long recoId,
        nint outName,
        nint outAlgorithm,
        out byte outHit,
        nint outBox,
        nint outDetailJson,
        nint outRawImage,
        nint outDrawImages);

    // ---- AgentClient ----

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaAgentClientCreateV2(nint identifierStringBuffer);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaAgentClientCreateTcp(ushort port);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaAgentClientDestroy(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientIdentifier(nint client, nint outStringBuffer);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientBindResource(nint client, nint res);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientRegisterResourceSink(nint client, nint res);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientRegisterControllerSink(nint client, nint ctrl);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientRegisterTaskerSink(nint client, nint tasker);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientConnect(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientDisconnect(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientConnected(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientAlive(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientSetTimeout(nint client, long milliseconds);

    // ---- Helper wrappers ----

    public static string GetVersionString()
    {
        var ptr = MaaVersion();
        return ptr == nint.Zero ? "" : Marshal.PtrToStringUTF8(ptr) ?? "";
    }

    public static bool SetGlobalLogDir(string dir)
    {
        Directory.CreateDirectory(dir);
        var bytes = System.Text.Encoding.UTF8.GetBytes(dir);
        unsafe
        {
            fixed (byte* p = bytes)
            {
                return MaaGlobalSetOption(MaaGlobalOption.LogDir, (nint)p, (ulong)bytes.Length) != 0;
            }
        }
    }

    public static bool SetGlobalBoolOption(MaaGlobalOption option, bool value)
    {
        byte b = value ? (byte)1 : (byte)0;
        unsafe
        {
            return MaaGlobalSetOption(option, (nint)(&b), sizeof(byte)) != 0;
        }
    }

    public static bool SetControllerIntOption(nint ctrl, MaaCtrlOption option, int value)
    {
        unsafe
        {
            return MaaControllerSetOption(ctrl, option, (nint)(&value), sizeof(int)) != 0;
        }
    }

    public static bool SetControllerBoolOption(nint ctrl, MaaCtrlOption option, bool value)
    {
        byte b = value ? (byte)1 : (byte)0;
        unsafe
        {
            return MaaControllerSetOption(ctrl, option, (nint)(&b), sizeof(byte)) != 0;
        }
    }

    public static bool SetResourceIntOption(nint res, MaaResOption option, int value)
    {
        unsafe
        {
            return MaaResourceSetOption(res, option, (nint)(&value), sizeof(int)) != 0;
        }
    }

    public static string ReadStringBuffer(nint stringBuffer)
    {
        var ptr = MaaStringBufferGet(stringBuffer);
        var size = (int)MaaStringBufferSize(stringBuffer);
        if (ptr == nint.Zero || size <= 0)
            return "";
        return Marshal.PtrToStringUTF8(ptr, size) ?? "";
    }

    public static MaaRect ReadRect(nint rectHandle)
    {
        if (rectHandle == nint.Zero)
            return default;
        return new MaaRect(
            MaaRectGetX(rectHandle),
            MaaRectGetY(rectHandle),
            MaaRectGetW(rectHandle),
            MaaRectGetH(rectHandle));
    }

    public static bool WriteRect(nint rectHandle, MaaRect rect)
        => rectHandle != nint.Zero && MaaRectSet(rectHandle, rect.X, rect.Y, rect.Width, rect.Height) != 0;

    public static IReadOnlyList<string> ReadStringListBuffer(nint listHandle)
    {
        if (listHandle == nint.Zero || MaaStringListBufferIsEmpty(listHandle) != 0)
            return [];

        var size = MaaStringListBufferSize(listHandle);
        if (size == 0)
            return [];

        var count = checked((int)size);
        var items = new List<string>(count);
        for (nuint i = 0; i < size; i++)
        {
            var strBuf = MaaStringListBufferAt(listHandle, i);
            if (strBuf != nint.Zero)
                items.Add(ReadStringBuffer(strBuf));
        }
        return items;
    }

    public static bool PopulateStringListBuffer(nint listHandle, IReadOnlyList<string> values)
    {
        if (listHandle == nint.Zero)
            return false;

        MaaStringListBufferClear(listHandle);
        if (values.Count == 0)
            return true;

        var itemBuf = MaaStringBufferCreate();
        if (itemBuf == nint.Zero)
            return false;

        try
        {
            foreach (var value in values)
            {
                if (MaaStringBufferSet(itemBuf, value ?? "") == 0)
                    return false;
                if (MaaStringListBufferAppend(listHandle, itemBuf) == 0)
                    return false;
            }
            return true;
        }
        finally
        {
            MaaStringBufferDestroy(itemBuf);
        }
    }
}
