using System.Buffers.Binary;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Maa;

public sealed record AdbDeviceProviderOptions(
    string? ConfiguredAdbPath = null,
    TimeSpan? CommandTimeout = null,
    TimeSpan? ScreencapTimeout = null,
    bool QueryResolutionOnDiscover = true);

public sealed record ParsedAdbDeviceLine(
    string Serial,
    string State,
    string? Model,
    string? Product,
    string? Device);

/// <summary>
/// Real ADB device discovery and single-frame PNG screen capture provider.
/// Enforces strict command timeouts and blocks account/auth/transfer/login screens
/// using both reason checks and live focused window/activity inspection.
/// </summary>
public sealed class AdbDeviceProvider : IDeviceProvider
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly string[] BlockedScreenTokens =
    [
        "auth",
        "authkey",
        "account",
        "transfer",
        "login",
        "signin",
        "sign_in",
        "password",
        "passwd",
        "credential",
        "oauth",
        "bindaccount",
        "key_transfer",
        "inherit",
        "引き継ぎ",
        "引继",
        "继承"
    ];

    private readonly AdbDeviceProviderOptions _options;
    private readonly IAdbCommandRunner _runner;
    private readonly IAdbEnvironment _env;
    private readonly TimeSpan _commandTimeout;
    private readonly TimeSpan _screencapTimeout;

    public AdbDeviceProvider(
        AdbDeviceProviderOptions? options = null,
        IAdbCommandRunner? runner = null,
        IAdbEnvironment? env = null)
    {
        _options = options ?? new AdbDeviceProviderOptions();
        _runner = runner ?? new DefaultAdbCommandRunner();
        _env = env ?? new DefaultAdbEnvironment();
        _commandTimeout = _options.CommandTimeout ?? TimeSpan.FromSeconds(8);
        _screencapTimeout = _options.ScreencapTimeout ?? TimeSpan.FromSeconds(10);
    }

    public string? ResolvePrimaryAdbPath()
    {
        var paths = _env.DiscoverCandidateAdbPaths(_options.ConfiguredAdbPath);
        return paths.Count > 0 ? paths[0] : null;
    }

    public async Task<DeviceDiscoverResult> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        var adbPaths = _env.DiscoverCandidateAdbPaths(_options.ConfiguredAdbPath);
        if (adbPaths.Count == 0)
            return new DeviceDiscoverResult([], now);

        var discovered = new Dictionary<string, DeviceInfo>(StringComparer.OrdinalIgnoreCase);

        await DiscoverPassAsync(adbPaths, discovered, cancellationToken).ConfigureAwait(false);

        if (!discovered.Values.Any(d => d.Online) && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            await DiscoverPassAsync(adbPaths, discovered, cancellationToken).ConfigureAwait(false);
        }

        var ordered = discovered.Values
            .OrderByDescending(d => d.Online)
            .ThenBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DeviceDiscoverResult(ordered, now);
    }

    private async Task DiscoverPassAsync(
        IReadOnlyList<string> adbPaths,
        Dictionary<string, DeviceInfo> discovered,
        CancellationToken cancellationToken)
    {
        foreach (var adbPath in adbPaths)
        {
            var res = await _runner.RunTextAsync(adbPath, ["devices", "-l"], _commandTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (res.TimedOut || res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
                continue;

            var foundOnlineForPath = false;
            var parsed = ParseAdbDevicesOutput(res.StdOut);
            foreach (var entry in parsed)
            {
                var online = string.Equals(entry.State, "device", StringComparison.OrdinalIgnoreCase);
                if (online)
                    foundOnlineForPath = true;

                if (discovered.TryGetValue(entry.Serial, out var existing) && existing.Online && !online)
                    continue;

                var resolution = "unknown";
                if (online && _options.QueryResolutionOnDiscover)
                {
                    var wm = await _runner.RunTextAsync(
                            adbPath,
                            ["-s", entry.Serial, "shell", "wm", "size"],
                            TimeSpan.FromSeconds(2),
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!wm.TimedOut && wm.ExitCode == 0)
                        resolution = ParseWmSizeOutput(wm.StdOut) ?? "unknown";
                }

                var displayName = !string.IsNullOrWhiteSpace(entry.Model)
                    ? $"{entry.Model} ({entry.Serial})"
                    : entry.Serial;

                discovered[entry.Serial] = new DeviceInfo(
                    DeviceId: entry.Serial,
                    Name: displayName,
                    Kind: "adb",
                    Online: online,
                    Resolution: resolution,
                    CurrentScreenTag: null);
            }

            if (foundOnlineForPath)
                break;
        }
    }

    public async Task<ScreenCaptureResult> CaptureScreenAsync(
        string deviceId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return FailCapture("INVALID_DEVICE_ID", "deviceId is required.", null, null, now);
        }

        var serial = deviceId.Trim();
        if (IsBlockedScreen(reason))
        {
            return FailCapture(
                "AUTH_SCREEN_BLOCKED",
                "Screen capture is blocked for account, login, transfer, or AuthKey inspection.",
                serial,
                reason,
                now);
        }

        var adbPaths = _env.DiscoverCandidateAdbPaths(_options.ConfiguredAdbPath);
        if (adbPaths.Count == 0)
        {
            return FailCapture(
                "ADB_NOT_FOUND",
                "No ADB executable was found. Configure --adb / --adb-path or install Android platform-tools / emulator ADB.",
                serial,
                null,
                now);
        }

        string? adbPath = null;
        ParsedAdbDeviceLine? target = null;
        var anyTimedOut = false;
        AdbTextCommandResult? lastFailedRes = null;

        foreach (var candidateAdb in adbPaths)
        {
            var devicesRes = await _runner.RunTextAsync(candidateAdb, ["devices", "-l"], _commandTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (devicesRes.TimedOut)
            {
                anyTimedOut = true;
                continue;
            }
            if (devicesRes.ExitCode != 0)
            {
                lastFailedRes = devicesRes;
                continue;
            }

            adbPath ??= candidateAdb;
            var match = ParseAdbDevicesOutput(devicesRes.StdOut)
                .FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                adbPath = candidateAdb;
                target = match;
                if (string.Equals(match.State, "device", StringComparison.OrdinalIgnoreCase))
                    break;
            }
        }

        if (adbPath is null)
        {
            if (anyTimedOut)
                return FailCapture("ADB_TIMEOUT", "ADB device query timed out.", serial, null, now);
            if (lastFailedRes is not null)
            {
                return FailCapture(
                    "ADB_COMMAND_FAILED",
                    $"ADB devices query failed (exit={lastFailedRes.ExitCode}): {lastFailedRes.StdErr.Trim()}",
                    serial,
                    null,
                    now);
            }
            return FailCapture("DEVICE_NOT_FOUND", $"ADB device '{serial}' was not found.", serial, null, now);
        }

        if (target is null)
        {
            return FailCapture("DEVICE_NOT_FOUND", $"ADB device '{serial}' was not found.", serial, null, now);
        }

        if (!string.Equals(target.State, "device", StringComparison.OrdinalIgnoreCase))
        {
            return FailCapture(
                "DEVICE_OFFLINE",
                $"ADB device '{serial}' is not online (state='{target.State}').",
                serial,
                null,
                now);
        }

        // Inspect focused window/activity before capturing any pixels.
        var screenTag = await InspectCurrentScreenTagAsync(adbPath, serial, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(screenTag))
        {
            return FailCapture(
                "AUTH_SCREEN_BLOCKED",
                "Screen capture blocked because focused window/activity could not be verified via dumpsys (fail-closed auth guard).",
                serial,
                screenTag,
                now);
        }
        if (IsBlockedScreen(screenTag))
        {
            return FailCapture(
                "AUTH_SCREEN_BLOCKED",
                $"Screen capture blocked because focused window/activity '{screenTag}' matches an auth/account/transfer screen.",
                serial,
                screenTag,
                now);
        }

        // Capture raw PNG via `adb -s <serial> exec-out screencap -p`.
        var cap = await _runner.RunBinaryAsync(
                adbPath,
                ["-s", serial, "exec-out", "screencap", "-p"],
                _screencapTimeout,
                cancellationToken)
            .ConfigureAwait(false);

        if (cap.TimedOut)
        {
            return FailCapture("SCREENCAP_TIMEOUT", $"ADB screencap timed out after {_screencapTimeout.TotalSeconds:0.#}s.", serial, screenTag, now);
        }

        if (cap.ExitCode != 0 || cap.StdOutBytes.Length == 0)
        {
            return FailCapture(
                "SCREENCAP_FAILED",
                $"ADB screencap failed (exit={cap.ExitCode}): {cap.StdErr.Trim()}",
                serial,
                screenTag,
                now);
        }

        if (!TryParsePngDimensions(cap.StdOutBytes, out var width, out var height))
        {
            return FailCapture(
                "INVALID_PNG_OUTPUT",
                "ADB exec-out screencap -p did not return a valid PNG image.",
                serial,
                screenTag,
                now);
        }

        return new ScreenCaptureResult(
            Ok: true,
            ErrorCode: null,
            Message: "Captured single PNG frame via ADB.",
            DeviceId: serial,
            ScreenTag: screenTag ?? "unknown",
            Width: width,
            Height: height,
            MimeType: "image/png",
            ImageBase64: Convert.ToBase64String(cap.StdOutBytes),
            CapturedAtUtc: now);
    }

    private async Task<string?> InspectCurrentScreenTagAsync(string adbPath, string serial, CancellationToken ct)
    {
        var winDisplaysRes = await _runner.RunTextAsync(
                adbPath,
                ["-s", serial, "shell", "dumpsys", "window", "displays"],
                _commandTimeout,
                ct)
            .ConfigureAwait(false);

        if (!winDisplaysRes.TimedOut && winDisplaysRes.ExitCode == 0)
        {
            var tag = ParseFocusedActivityTag(winDisplaysRes.StdOut);
            if (!string.IsNullOrWhiteSpace(tag))
                return tag;
        }

        var winWindowsRes = await _runner.RunTextAsync(
                adbPath,
                ["-s", serial, "shell", "dumpsys", "window", "windows"],
                _commandTimeout,
                ct)
            .ConfigureAwait(false);

        if (!winWindowsRes.TimedOut && winWindowsRes.ExitCode == 0)
        {
            var tag = ParseFocusedActivityTag(winWindowsRes.StdOut);
            if (!string.IsNullOrWhiteSpace(tag))
                return tag;
        }

        var actRes = await _runner.RunTextAsync(
                adbPath,
                ["-s", serial, "shell", "dumpsys", "activity", "activities"],
                _commandTimeout,
                ct)
            .ConfigureAwait(false);

        if (!actRes.TimedOut && actRes.ExitCode == 0)
        {
            return ParseFocusedActivityTag(actRes.StdOut);
        }

        return null;
    }

    public static IReadOnlyList<ParsedAdbDeviceLine> ParseAdbDevicesOutput(string stdout)
    {
        var list = new List<ParsedAdbDeviceLine>();
        if (string.IsNullOrWhiteSpace(stdout))
            return list;

        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) ||
                line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("*", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            var serial = parts[0].Trim();
            var state = parts[1].Trim();
            string? model = null;
            string? product = null;
            string? device = null;

            for (var i = 2; i < parts.Length; i++)
            {
                var token = parts[i];
                if (token.StartsWith("model:", StringComparison.OrdinalIgnoreCase))
                    model = token[6..];
                else if (token.StartsWith("product:", StringComparison.OrdinalIgnoreCase))
                    product = token[8..];
                else if (token.StartsWith("device:", StringComparison.OrdinalIgnoreCase))
                    device = token[7..];
            }

            list.Add(new ParsedAdbDeviceLine(serial, state, model, product, device));
        }

        return list;
    }

    public static string? ParseWmSizeOutput(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        // Prefer "Override size: WxH" if present, else "Physical size: WxH".
        string? physical = null;
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryExtractWxH(line, out var w, out var h))
                continue;
            var size = $"{w}x{h}";
            if (line.Contains("Override", StringComparison.OrdinalIgnoreCase))
                return size;
            physical ??= size;
        }
        return physical;
    }

    public static string? ParseFocusedActivityTag(string dumpsysOutput)
    {
        if (string.IsNullOrWhiteSpace(dumpsysOutput))
            return null;

        foreach (var rawLine in dumpsysOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.Contains("mCurrentFocus", StringComparison.Ordinal) &&
                !line.Contains("mFocusedApp", StringComparison.Ordinal) &&
                !line.Contains("topResumedActivity", StringComparison.Ordinal) &&
                !line.Contains("mResumedActivity", StringComparison.Ordinal))
            {
                continue;
            }

            var comp = ExtractComponentToken(line);
            if (comp is not null)
                return comp;

            if (line.Contains("Window{", StringComparison.Ordinal))
            {
                var braceStart = line.IndexOf('{');
                var braceEnd = line.IndexOf('}', braceStart + 1);
                if (braceStart >= 0 && braceEnd > braceStart)
                    return line[(braceStart + 1)..braceEnd].Trim();
            }
        }

        return null;
    }

    public static bool IsBlockedScreen(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        foreach (var token in BlockedScreenTokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool TryParsePngDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        // Minimum PNG header: 8-byte signature + 4-byte length + 4-byte "IHDR" + 4-byte width + 4-byte height = 24 bytes.
        if (bytes.Length < 24)
            return false;

        if (!bytes[..8].SequenceEqual(PngSignature))
            return false;

        if (bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
            return false;

        var w = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        var h = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue)
            return false;

        width = (int)w;
        height = (int)h;
        return true;
    }

    private static ScreenCaptureResult FailCapture(
        string errorCode,
        string message,
        string? deviceId,
        string? screenTag,
        DateTimeOffset now)
        => new(
            Ok: false,
            ErrorCode: errorCode,
            Message: message,
            DeviceId: deviceId,
            ScreenTag: screenTag,
            Width: 0,
            Height: 0,
            MimeType: null,
            ImageBase64: null,
            CapturedAtUtc: now);

    private static bool TryExtractWxH(ReadOnlySpan<char> line, out string width, out string height)
    {
        width = "";
        height = "";
        for (var i = 0; i < line.Length; i++)
        {
            if (!char.IsAsciiDigit(line[i]))
                continue;
            var wStart = i;
            while (i < line.Length && char.IsAsciiDigit(line[i])) i++;
            var wEnd = i;
            var j = i;
            while (j < line.Length && char.IsWhiteSpace(line[j])) j++;
            if (j >= line.Length || line[j] is not ('x' or 'X'))
                continue;
            j++;
            while (j < line.Length && char.IsWhiteSpace(line[j])) j++;
            if (j >= line.Length || !char.IsAsciiDigit(line[j]))
                continue;
            var hStart = j;
            while (j < line.Length && char.IsAsciiDigit(line[j])) j++;
            width = line[wStart..wEnd].ToString();
            height = line[hStart..j].ToString();
            return true;
        }
        return false;
    }

    private static string? ExtractComponentToken(ReadOnlySpan<char> line)
    {
        static bool IsLeftChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-';
        static bool IsRightChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '$' or '-';

        var search = 0;
        while (search < line.Length)
        {
            var slash = line[search..].IndexOf('/');
            if (slash < 0)
                break;
            slash += search;
            var left = slash;
            while (left > 0 && IsLeftChar(line[left - 1])) left--;
            var right = slash + 1;
            while (right < line.Length && IsRightChar(line[right])) right++;
            if (left < slash && right > slash + 1)
                return line[left..right].ToString();
            search = slash + 1;
        }
        return null;
    }
}
