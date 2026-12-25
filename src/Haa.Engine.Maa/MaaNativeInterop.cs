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

public static class MaaAdbScreencapMethods
{
    public const ulong All = ~0UL;
    public const ulong RawByNetcat = 1UL << 3;
    public const ulong MinicapDirect = 1UL << 4;
    public const ulong MinicapStream = 1UL << 5;
    public const ulong Default = All & ~RawByNetcat & ~MinicapDirect & ~MinicapStream;
}

public static class MaaAdbInputMethods
{
    public const ulong All = ~0UL;
    public const ulong EmulatorExtras = 1UL << 3;
    public const ulong Default = All & ~EmulatorExtras;
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void MaaEventCallback(
    nint handle,
    nint messageUtf8,
    nint detailsJsonUtf8,
    nint transArg);

public sealed record MaaRuntimeProbeResult(
    bool Found,
    string? RuntimeDirectory,
    string? FrameworkLibraryPath,
    string? AgentClientLibraryPath,
    IReadOnlyList<string> SearchedDirectories);

/// <summary>
/// Locates native MaaFramework.dll and MaaAgentClient.dll without throwing unhandled DllNotFoundException.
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
        AddDir(Environment.GetEnvironmentVariable("MAAFW_BINARY_PATH"));
        AddDir(Environment.GetEnvironmentVariable("HAA_MAA_RUNTIME_DIR"));
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            AddDir(workspaceRoot);
            AddDir(Path.Combine(workspaceRoot, "bin"));
            AddDir(Path.Combine(workspaceRoot, "runtimes", "win-x64", "native"));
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
}

/// <summary>
/// Thin NativeAOT-compatible P/Invoke bindings to MaaFramework.dll and MaaAgentClient.dll.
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

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaVersion();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaGlobalSetOption(MaaGlobalOption key, nint value, ulong valSize);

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
    public static partial byte MaaControllerConnected(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaControllerStatus(nint ctrl, long id);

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
    public static partial MaaStatus MaaResourceStatus(nint res, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceLoaded(nint res);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceClear(nint res);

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

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerPostTask(nint tasker, string entry, string pipelineOverrideJson);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaTaskerStatus(nint tasker, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerPostStop(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerAddSink(nint tasker, nint callbackPtr, nint transArg);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaTaskerRemoveSink(nint tasker, long sinkId);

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
    public static partial byte MaaAgentClientSetTimeout(nint client, long milliseconds);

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

    public static bool SetControllerIntOption(nint ctrl, MaaCtrlOption option, int value)
    {
        unsafe
        {
            return MaaControllerSetOption(ctrl, option, (nint)(&value), sizeof(int)) != 0;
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
}
