using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Read-only HAA data/state.json reader with future-timestamp rejection and freshness reporting.
/// Supports HAA section with legacy MAH fallback and tolerant file sharing for concurrent writers.
/// </summary>
public sealed class AppStateReader : IStateStore
{
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan FutureSkewTolerance = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultInitialRetryDelay = TimeSpan.FromMilliseconds(10);
    public static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromMilliseconds(100);
    public const int DefaultMaxReadRetries = 6;

    private readonly int _maxReadRetries;
    private readonly TimeSpan _initialRetryDelay;
    private readonly TimeSpan _maxRetryDelay;

    public AppStateReader()
        : this(DefaultMaxReadRetries, DefaultInitialRetryDelay)
    {
    }

    public AppStateReader(int maxReadRetries, TimeSpan? initialRetryDelay = null)
    {
        if (maxReadRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxReadRetries), "Max read retries must be non-negative.");

        var delay = initialRetryDelay ?? DefaultInitialRetryDelay;
        if (delay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(initialRetryDelay), "Initial retry delay must be positive.");

        _maxReadRetries = maxReadRetries;
        _initialRetryDelay = delay;
        _maxRetryDelay = delay > DefaultMaxRetryDelay ? delay : DefaultMaxRetryDelay;
    }

    public AppStateSnapshot ReadAppState(
        string rootDirectory,
        TimeSpan? maxAge = null,
        DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var effectiveMaxAge = maxAge ?? DefaultMaxAge;
        var statePath = Path.Combine(Path.GetFullPath(rootDirectory), "data", "state.json");
        var warnings = new List<string>();

        JsonObject? root;
        try
        {
            var rawJson = ReadStateTextWithRetry(statePath);
            if (rawJson is null)
            {
                return new AppStateSnapshot(
                    Exists: false,
                    SourceSection: null,
                    ReadAtUtc: now,
                    Ap: null,
                    Dp: null,
                    Stone: null,
                    Rf: null,
                    Coin: null,
                    WeeklyMissionsJson: null,
                    Warnings: warnings);
            }

            root = JsonNode.Parse(rawJson) as JsonObject;
        }
        catch (Exception ex)
        {
            warnings.Add($"Failed to parse state.json: {ex.Message}");
            return new AppStateSnapshot(true, null, now, null, null, null, null, null, null, warnings);
        }

        if (root is null)
        {
            warnings.Add("state.json root is not a JSON object.");
            return new AppStateSnapshot(true, null, now, null, null, null, null, null, null, warnings);
        }

        string? sourceSection = null;
        JsonObject? section = null;
        if (root["HAA"] is JsonObject haaObj)
        {
            sourceSection = "HAA";
            section = haaObj;
        }
        else if (root["MAH"] is JsonObject mahObj)
        {
            sourceSection = "MAH";
            section = mahObj;
            warnings.Add("Read legacy 'MAH' section from state.json.");
        }

        if (section is null)
        {
            warnings.Add("Neither 'HAA' nor 'MAH' section found in state.json.");
            return new AppStateSnapshot(true, null, now, null, null, null, null, null, null, warnings);
        }

        ResourceMetricSnapshot? ap = null;
        ResourceMetricSnapshot? dp = null;
        long? stone = null;
        long? rf = null;
        long? coin = null;

        if (section["resources"] is JsonObject resources)
        {
            if (resources["AP"] is JsonObject apObj)
                ap = ParseMetric("AP", apObj, now, effectiveMaxAge, warnings);
            if (resources["DP"] is JsonObject dpObj)
                dp = ParseMetric("DP", dpObj, now, effectiveMaxAge, warnings);

            stone = TryReadInt64(resources["Stone"]);
            rf = TryReadInt64(resources["RF"]);
            coin = TryReadInt64(resources["Coin"]);
        }

        string? weeklyJson = null;
        if (section["weekly_missions"] is JsonNode weeklyNode)
            weeklyJson = weeklyNode.ToJsonString();

        return new AppStateSnapshot(
            Exists: true,
            SourceSection: sourceSection,
            ReadAtUtc: now,
            Ap: ap,
            Dp: dp,
            Stone: stone,
            Rf: rf,
            Coin: coin,
            WeeklyMissionsJson: weeklyJson,
            Warnings: warnings);
    }

    private string? ReadStateTextWithRetry(string statePath)
    {
        var stateDir = Path.GetDirectoryName(statePath);
        var lockPath = stateDir is null ? null : Path.Combine(stateDir, ".state.json.lock");
        var delayMs = _initialRetryDelay.TotalMilliseconds;
        var maxDelayMs = _maxRetryDelay.TotalMilliseconds;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                string text;
                using (var fs = new FileStream(
                    statePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    text = reader.ReadToEnd();
                }

                if (string.IsNullOrWhiteSpace(text) && attempt < _maxReadRetries)
                {
                    Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                    delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
                    continue;
                }

                return text;
            }
            catch (FileNotFoundException)
            {
                if (attempt < _maxReadRetries
                    && (File.Exists(statePath) || (lockPath is not null && File.Exists(lockPath))))
                {
                    Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                    delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
                    continue;
                }

                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < _maxReadRetries)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
        }
    }

    private static ResourceMetricSnapshot? ParseMetric(
        string name,
        JsonObject obj,
        DateTimeOffset nowUtc,
        TimeSpan maxAge,
        List<string> warnings)
    {
        var value = TryReadInt32(obj["value"]);
        if (!value.HasValue)
            return null;

        var upper = TryReadInt32(obj["upper_limit"]);
        var updatedAtUtc = TryParseTimestamp(obj["last_updated"]);

        if (!updatedAtUtc.HasValue)
        {
            warnings.Add($"Metric '{name}' has missing or invalid last_updated timestamp; treated as stale.");
            return new ResourceMetricSnapshot(
                Value: value.Value,
                UpperLimit: upper,
                UpdatedAtUtc: null,
                AgeSeconds: null,
                IsFresh: false,
                IsFutureTimestamp: false);
        }

        var delta = nowUtc - updatedAtUtc.Value;
        if (delta < -FutureSkewTolerance)
        {
            warnings.Add($"Metric '{name}' has a future timestamp ({updatedAtUtc.Value:O}) exceeding skew tolerance; rejected as untrusted.");
            return new ResourceMetricSnapshot(
                Value: value.Value,
                UpperLimit: upper,
                UpdatedAtUtc: updatedAtUtc.Value,
                AgeSeconds: Math.Round(delta.TotalSeconds, 3),
                IsFresh: false,
                IsFutureTimestamp: true);
        }

        var clampedAge = Math.Max(0.0, delta.TotalSeconds);
        var isFresh = clampedAge <= maxAge.TotalSeconds;
        if (!isFresh)
        {
            warnings.Add($"Metric '{name}' is stale (age {Math.Round(clampedAge, 1)}s > max {maxAge.TotalSeconds}s).");
        }

        return new ResourceMetricSnapshot(
            Value: value.Value,
            UpperLimit: upper,
            UpdatedAtUtc: updatedAtUtc.Value,
            AgeSeconds: Math.Round(clampedAge, 3),
            IsFresh: isFresh,
            IsFutureTimestamp: false);
    }

    private static DateTimeOffset? TryParseTimestamp(JsonNode? node)
    {
        if (node is not JsonValue jv)
            return null;

        if (jv.TryGetValue<double>(out var unixSeconds))
        {
            if (unixSeconds <= 0 || double.IsNaN(unixSeconds) || double.IsInfinity(unixSeconds))
                return null;
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unixSeconds * 1000.0));
            }
            catch
            {
                return null;
            }
        }

        if (jv.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, out var parsed))
            return parsed.ToUniversalTime();

        return null;
    }

    private static int? TryReadInt32(JsonNode? node)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var i)) return i;
            if (jv.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
            if (jv.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
        }
        return null;
    }

    private static long? TryReadInt64(JsonNode? node)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<long>(out var l)) return l;
            if (jv.TryGetValue<int>(out var i)) return i;
            if (jv.TryGetValue<string>(out var s) && long.TryParse(s, out var parsed)) return parsed;
        }
        return null;
    }
}
