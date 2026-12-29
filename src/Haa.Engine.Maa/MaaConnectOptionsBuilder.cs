using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Haa.Engine.Maa;

public sealed record MaaConnectOptions(
    ulong ScreencapMethods = MaaAdbScreencapMethods.Default,
    ulong InputMethods = MaaAdbInputMethods.Default,
    string ControllerConfigJson = "{}",
    bool EmulatorExtrasActive = false,
    EmulatorKind EmulatorKind = EmulatorKind.Unknown,
    string? EmulatorPath = null,
    int? EmulatorIndex = null,
    int? EmulatorPid = null);

public sealed record MaaConnectOptionsRequest(
    string? ScreencapMethods = null,
    string? InputMethods = null,
    string? EmulatorType = null,
    string? EmulatorPath = null,
    int? EmulatorIndex = null,
    string? ControllerConfig = null,
    bool NoEmulatorExtras = false,
    string? DeviceAddress = null,
    string? AdbPath = null,
    IReadOnlyList<DiscoveredEmulatorInfo>? DiscoveredEmulators = null,
    Func<string, int, int?>? LdPlayerPidResolver = null);

/// <summary>
/// Builds NativeAOT-safe MaaAdbControllerCreate connection options from CLI/backend overrides
/// and discovered MuMu 12 / LDPlayer metadata using Utf8JsonWriter with zero reflection.
/// </summary>
public static class MaaConnectOptionsBuilder
{
    public static MaaConnectOptions Build(MaaConnectOptionsRequest? request)
    {
        request ??= new MaaConnectOptionsRequest();

        if (request.EmulatorIndex is < 0)
            throw new ArgumentOutOfRangeException(nameof(request), "Emulator index must be non-negative.");

        var screencapExplicit = !string.IsNullOrWhiteSpace(request.ScreencapMethods);
        var inputExplicit = !string.IsNullOrWhiteSpace(request.InputMethods);

        var screencapMethods = screencapExplicit
            ? ParseScreencapMethods(request.ScreencapMethods)
            : MaaAdbScreencapMethods.Default;

        // Safety guardrail: MaaAdbInputMethods.Default excludes EmulatorExtras unless explicitly requested.
        var inputMethods = inputExplicit
            ? ParseInputMethods(request.InputMethods)
            : MaaAdbInputMethods.Default;

        var explicitKind = ParseEmulatorKind(request.EmulatorType);

        // 1. Explicit raw --controller-config (inline JSON or @file) bypasses generated extras.
        if (!string.IsNullOrWhiteSpace(request.ControllerConfig))
        {
            var rawJson = LoadAndValidateControllerConfigJson(request.ControllerConfig);
            var hasExtras = HasNonEmptyExtrasObject(rawJson);
            return new MaaConnectOptions(
                ScreencapMethods: screencapMethods,
                InputMethods: inputMethods,
                ControllerConfigJson: rawJson,
                EmulatorExtrasActive: hasExtras,
                EmulatorKind: explicitKind,
                EmulatorPath: NormalizeOptionalPath(request.EmulatorPath),
                EmulatorIndex: request.EmulatorIndex);
        }

        // 2. Explicit --no-emulator-extras opt-out.
        if (request.NoEmulatorExtras)
        {
            if (!screencapExplicit)
                screencapMethods &= ~MaaAdbScreencapMethods.EmulatorExtras;

            return new MaaConnectOptions(
                ScreencapMethods: screencapMethods,
                InputMethods: inputMethods,
                ControllerConfigJson: "{}",
                EmulatorExtrasActive: false,
                EmulatorKind: explicitKind,
                EmulatorPath: NormalizeOptionalPath(request.EmulatorPath),
                EmulatorIndex: request.EmulatorIndex);
        }

        // 3. Resolve emulator kind, install path, and instance index from explicit overrides + discovered metadata.
        var (resolvedKind, resolvedPath) = ResolveEmulatorIdentity(
            explicitKind,
            request.EmulatorPath,
            request.DeviceAddress,
            request.AdbPath,
            request.DiscoveredEmulators);

        if (resolvedKind == EmulatorKind.Unknown || string.IsNullOrWhiteSpace(resolvedPath))
        {
            return new MaaConnectOptions(
                ScreencapMethods: screencapMethods,
                InputMethods: inputMethods,
                ControllerConfigJson: "{}",
                EmulatorExtrasActive: false,
                EmulatorKind: resolvedKind,
                EmulatorPath: resolvedPath,
                EmulatorIndex: request.EmulatorIndex);
        }

        var resolvedIndex = request.EmulatorIndex ?? InferEmulatorIndex(resolvedKind, request.DeviceAddress) ?? 0;
        int? resolvedPid = null;
        if (resolvedKind == EmulatorKind.LDPlayer)
        {
            var pidResolver = request.LdPlayerPidResolver ?? TryResolveLiveLdPlayerPid;
            resolvedPid = pidResolver(resolvedPath, resolvedIndex);
            if (resolvedPid is not > 0)
            {
                return new MaaConnectOptions(
                    ScreencapMethods: screencapMethods,
                    InputMethods: inputMethods,
                    ControllerConfigJson: "{}",
                    EmulatorExtrasActive: false,
                    EmulatorKind: resolvedKind,
                    EmulatorPath: resolvedPath,
                    EmulatorIndex: resolvedIndex,
                    EmulatorPid: null);
            }
        }

        var configJson = BuildEmulatorExtrasJson(resolvedKind, resolvedPath, resolvedIndex, resolvedPid);

        return new MaaConnectOptions(
            ScreencapMethods: screencapMethods,
            InputMethods: inputMethods,
            ControllerConfigJson: configJson,
            EmulatorExtrasActive: !string.Equals(configJson, "{}", StringComparison.Ordinal),
            EmulatorKind: resolvedKind,
            EmulatorPath: resolvedPath,
            EmulatorIndex: resolvedIndex,
            EmulatorPid: resolvedPid);
    }

    public static ulong ParseScreencapMethods(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return MaaAdbScreencapMethods.Default;

        var tokens = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            throw new ArgumentException("Screencap methods value cannot be empty.", nameof(raw));

        ulong mask = 0;
        foreach (var token in tokens)
        {
            if (TryParseUInt64(token, out var numeric))
            {
                mask |= numeric;
                continue;
            }

            mask |= NormalizeToken(token) switch
            {
                "default" => MaaAdbScreencapMethods.Default,
                "all" => MaaAdbScreencapMethods.All,
                "null" or "none" => MaaAdbScreencapMethods.Null,
                "encodetofileandpull" => MaaAdbScreencapMethods.EncodeToFileAndPull,
                "encode" => MaaAdbScreencapMethods.Encode,
                "rawwithgzip" => MaaAdbScreencapMethods.RawWithGzip,
                "rawbynetcat" => MaaAdbScreencapMethods.RawByNetcat,
                "minicapdirect" => MaaAdbScreencapMethods.MinicapDirect,
                "minicapstream" => MaaAdbScreencapMethods.MinicapStream,
                "emulatorextras" => MaaAdbScreencapMethods.EmulatorExtras,
                _ => throw new ArgumentException(
                    $"Unknown screencap method '{token}'. Expected numeric mask or comma-separated names from: Default, All, None, EncodeToFileAndPull, Encode, RawWithGzip, RawByNetcat, MinicapDirect, MinicapStream, EmulatorExtras.",
                    nameof(raw))
            };
        }

        return mask;
    }

    public static ulong ParseInputMethods(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return MaaAdbInputMethods.Default;

        var tokens = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            throw new ArgumentException("Input methods value cannot be empty.", nameof(raw));

        ulong mask = 0;
        foreach (var token in tokens)
        {
            if (TryParseUInt64(token, out var numeric))
            {
                mask |= numeric;
                continue;
            }

            mask |= NormalizeToken(token) switch
            {
                "default" => MaaAdbInputMethods.Default,
                "all" => MaaAdbInputMethods.All,
                "null" or "none" => MaaAdbInputMethods.Null,
                "adbshell" => MaaAdbInputMethods.AdbShell,
                "minitouchandadbkey" => MaaAdbInputMethods.MinitouchAndAdbKey,
                "maatouch" => MaaAdbInputMethods.Maatouch,
                "emulatorextras" => MaaAdbInputMethods.EmulatorExtras,
                _ => throw new ArgumentException(
                    $"Unknown input method '{token}'. Expected numeric mask or comma-separated names from: Default, All, None, AdbShell, MinitouchAndAdbKey, Maatouch, EmulatorExtras.",
                    nameof(raw))
            };
        }

        return mask;
    }

    public static EmulatorKind ParseEmulatorKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return EmulatorKind.Unknown;

        return NormalizeToken(raw) switch
        {
            "auto" or "unknown" or "none" => EmulatorKind.Unknown,
            "ldplayer" or "ldplayer9" or "ldplayer14" or "ld" => EmulatorKind.LDPlayer,
            "mumu" or "mumu12" or "mumuplayer" or "mumuplayer12" => EmulatorKind.MuMu12,
            _ => throw new ArgumentException(
                $"Unsupported emulator type '{raw}'. Expected 'mumu12', 'ldplayer', or 'auto'.",
                nameof(raw))
        };
    }

    public static int? InferEmulatorIndex(EmulatorKind kind, string? deviceAddress)
    {
        if (string.IsNullOrWhiteSpace(deviceAddress))
            return null;

        var serial = deviceAddress.Trim();

        if (kind == EmulatorKind.MuMu12)
        {
            if (TryExtractPort(serial, out var port) && port >= 16384 && (port - 16384) % 32 == 0)
                return (port - 16384) / 32;
            return null;
        }

        if (kind == EmulatorKind.LDPlayer)
        {
            if (serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(serial[9..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var emuPort) &&
                emuPort >= 5554 && (emuPort - 5554) % 2 == 0)
            {
                return (emuPort - 5554) / 2;
            }

            if (TryExtractPort(serial, out var tcpPort) && tcpPort >= 5555 && (tcpPort - 5555) % 2 == 0)
                return (tcpPort - 5555) / 2;
        }

        return null;
    }

    public static EmulatorKind InferEmulatorKindFromSerial(string? deviceAddress)
    {
        if (string.IsNullOrWhiteSpace(deviceAddress))
            return EmulatorKind.Unknown;

        var serial = deviceAddress.Trim();
        if (TryExtractPort(serial, out var port) && port >= 16384 && (port - 16384) % 32 == 0)
            return EmulatorKind.MuMu12;

        if (serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(serial[9..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var emuPort) &&
            emuPort >= 5554 && (emuPort - 5554) % 2 == 0)
        {
            return EmulatorKind.LDPlayer;
        }

        return EmulatorKind.Unknown;
    }

    public static string BuildEmulatorExtrasJson(EmulatorKind kind, string emulatorPath, int index, int? pid = null)
    {
        if (kind == EmulatorKind.Unknown || string.IsNullOrWhiteSpace(emulatorPath))
            return "{}";

        if (kind == EmulatorKind.LDPlayer && pid is not > 0)
            return "{}";

        var sectionName = kind switch
        {
            EmulatorKind.MuMu12 => "mumu",
            EmulatorKind.LDPlayer => "ld",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported emulator kind.")
        };

        var buffer = new ArrayBufferWriter<byte>(224);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("extras");
            writer.WriteStartObject(sectionName);
            writer.WriteBoolean("enable", true);
            writer.WriteNumber("index", index);
            writer.WriteString("path", emulatorPath);
            if (kind == EmulatorKind.LDPlayer)
                writer.WriteNumber("pid", pid!.Value);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static int? ParseLdConsoleList2Pid(string? output, int targetIndex)
    {
        if (string.IsNullOrWhiteSpace(output) || targetIndex < 0)
            return null;

        // Format per line: index,title,topHwnd,bindHwnd,inAndroid,pid,vboxPid,...
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = rawLine.Split(',');
            if (cols.Length < 6)
                continue;
            if (!int.TryParse(cols[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
                continue;
            if (!int.TryParse(cols[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var inAndroid) || inAndroid == 0)
                continue;
            if (!int.TryParse(cols[5].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                continue;

            if (idx == targetIndex)
                return pid;
        }

        return null;
    }

    public static int? TryResolveLiveLdPlayerPid(string? emulatorRootPath, int targetIndex)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(emulatorRootPath) || targetIndex < 0)
            return null;

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(emulatorRootPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }

        foreach (var consoleName in new[] { "ldconsole.exe", "dnconsole.exe" })
        {
            var consolePath = Path.Combine(fullRoot, consoleName);
            if (!File.Exists(consolePath))
                continue;

            var list2Output = TryRunConsoleList2(consolePath, fullRoot, timeoutMs: 2000);
            if (!string.IsNullOrWhiteSpace(list2Output))
            {
                var parsedPid = ParseLdConsoleList2Pid(list2Output, targetIndex);
                if (parsedPid is > 0)
                    return parsedPid;
            }
        }

        // Fallback: unique running dnplayer.exe under this LDPlayer root directory.
        var rootWithSep = fullRoot + Path.DirectorySeparatorChar;
        Process[] procs;
        try
        {
            procs = Process.GetProcessesByName("dnplayer");
        }
        catch
        {
            return null;
        }

        var matchingPids = new List<int>();
        foreach (var proc in procs)
        {
            try
            {
                var exePath = proc.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    var fullExe = Path.GetFullPath(exePath);
                    if (fullExe.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                        matchingPids.Add(proc.Id);
                }
            }
            catch
            {
                // Ignore inaccessible or already-exited processes.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return matchingPids.Count == 1 ? matchingPids[0] : null;
    }

    private static string? TryRunConsoleList2(string consolePath, string workingDir, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = consolePath,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("list2");

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;

            var stdoutTask = ReadAllSafeAsync(proc.StandardOutput);
            var stderrTask = ReadAllSafeAsync(proc.StandardError);

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: false); } catch { }
                return null;
            }

            if (proc.ExitCode != 0)
                return null;

            _ = stderrTask.Wait(250);
            return stdoutTask.Wait(500) ? stdoutTask.Result : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ReadAllSafeAsync(StreamReader reader)
    {
        try
        {
            return await reader.ReadToEndAsync().ConfigureAwait(false);
        }
        catch
        {
            return "";
        }
    }

    private static (EmulatorKind Kind, string? RootPath) ResolveEmulatorIdentity(
        EmulatorKind explicitKind,
        string? explicitPath,
        string? deviceAddress,
        string? adbPath,
        IReadOnlyList<DiscoveredEmulatorInfo>? discovered)
    {
        var normalizedPath = NormalizeOptionalPath(explicitPath);
        var kind = explicitKind;

        if (kind == EmulatorKind.Unknown && !string.IsNullOrWhiteSpace(normalizedPath))
            kind = InferKindFromDirectory(normalizedPath);

        if (kind != EmulatorKind.Unknown && !string.IsNullOrWhiteSpace(normalizedPath))
            return (kind, normalizedPath);

        var candidates = new List<DiscoveredEmulatorInfo>();
        if (discovered is { Count: > 0 })
            candidates.AddRange(discovered);

        if (!string.IsNullOrWhiteSpace(adbPath))
        {
            var fromAdb = DefaultAdbEnvironment.TryInferEmulatorFromAdbPath(adbPath);
            if (fromAdb is not null &&
                !candidates.Any(c => c.Kind == fromAdb.Kind &&
                                     string.Equals(c.RootDirectory, fromAdb.RootDirectory, StringComparison.OrdinalIgnoreCase)))
            {
                candidates.Add(fromAdb);
            }
        }

        if (candidates.Count == 0)
            return (kind, normalizedPath);

        DiscoveredEmulatorInfo? matched = null;

        // Priority 1: explicit kind match (preferring ADB path match).
        if (kind != EmulatorKind.Unknown)
        {
            matched = candidates.FirstOrDefault(c =>
                          c.Kind == kind &&
                          !string.IsNullOrWhiteSpace(adbPath) &&
                          string.Equals(c.AdbPath, adbPath, StringComparison.OrdinalIgnoreCase))
                      ?? candidates.FirstOrDefault(c => c.Kind == kind);
        }
        else
        {
            // Priority 2: exact ADB path match.
            if (!string.IsNullOrWhiteSpace(adbPath))
            {
                matched = candidates.FirstOrDefault(c =>
                    string.Equals(c.AdbPath, adbPath, StringComparison.OrdinalIgnoreCase));
            }

            // Priority 3: serial port hint match (e.g. 127.0.0.1:16384 -> MuMu12, emulator-5554 -> LDPlayer).
            if (matched is null)
            {
                var serialKind = InferEmulatorKindFromSerial(deviceAddress);
                if (serialKind != EmulatorKind.Unknown)
                    matched = candidates.FirstOrDefault(c => c.Kind == serialKind);
            }

            // Priority 4: single unambiguous discovered emulator.
            if (matched is null && candidates.Count == 1)
                matched = candidates[0];
        }

        if (matched is null)
            return (kind, normalizedPath);

        return (
            kind != EmulatorKind.Unknown ? kind : matched.Kind,
            normalizedPath ?? matched.RootDirectory);
    }

    private static EmulatorKind InferKindFromDirectory(string dir)
    {
        if (DefaultAdbEnvironment.ResolveLauncherPath(EmulatorKind.MuMu12, dir) is not null ||
            dir.Contains("mumu", StringComparison.OrdinalIgnoreCase))
        {
            return EmulatorKind.MuMu12;
        }

        if (DefaultAdbEnvironment.ResolveLauncherPath(EmulatorKind.LDPlayer, dir) is not null ||
            File.Exists(Path.Combine(dir, "dnplayer.exe")) ||
            dir.Contains("ldplayer", StringComparison.OrdinalIgnoreCase) ||
            dir.Contains("leidian", StringComparison.OrdinalIgnoreCase) ||
            dir.Contains("雷电", StringComparison.OrdinalIgnoreCase))
        {
            return EmulatorKind.LDPlayer;
        }

        return EmulatorKind.Unknown;
    }

    private static string LoadAndValidateControllerConfigJson(string rawConfig)
    {
        var trimmed = rawConfig.Trim();
        string jsonText;

        if (trimmed.StartsWith('@'))
        {
            var filePath = trimmed[1..].Trim();
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Controller config file path after '@' cannot be empty.", nameof(rawConfig));
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"Controller config file not found: '{filePath}'.", filePath);
            jsonText = File.ReadAllText(filePath, Encoding.UTF8);
        }
        else
        {
            jsonText = trimmed;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Controller config JSON must be a JSON object.", nameof(rawConfig));
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid controller config JSON: {ex.Message}", nameof(rawConfig), ex);
        }

        return jsonText;
    }

    private static bool HasNonEmptyExtrasObject(string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        if (!doc.RootElement.TryGetProperty("extras", out var extras) ||
            extras.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        using var enumerator = extras.EnumerateObject();
        return enumerator.MoveNext();
    }

    private static string? NormalizeOptionalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        return path.Trim();
    }

    private static string NormalizeToken(string token)
        => token.Trim().Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    private static bool TryParseUInt64(string token, out ulong value)
    {
        var s = token.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        return ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryExtractPort(string serial, out int port)
    {
        port = 0;
        var colon = serial.LastIndexOf(':');
        if (colon < 0 || colon >= serial.Length - 1)
            return false;
        return int.TryParse(serial[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
    }
}
