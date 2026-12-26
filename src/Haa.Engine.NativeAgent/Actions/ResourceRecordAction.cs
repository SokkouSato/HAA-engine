using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 1 native parity for Python ResourceRecord (src/agent/custom/action/resource_record.py).
/// Attempts single-batch direct haa_ocr_tiny.dll read across homepage ROIs (Stone, RF, Coin, AP),
/// falls back seamlessly to pipeline OCR RecognitionDetail results, and persists atomically to data/state.json.
/// </summary>
public sealed partial class ResourceRecordAction : IMaaCustomAction
{
    public const string HandlerName = "ResourceRecord";
    public const int HomepageBatchWidth = 160;
    public const float HomepageMinConfidence = 0.70f;

    public static readonly (string Field, MaaRect Roi)[] HomepageTinyRois =
    [
        ("Stone", new MaaRect(140, 592, 100, 28)),
        ("RF", new MaaRect(260, 594, 69, 24)),
        ("Coin", new MaaRect(355, 592, 110, 28)),
        ("AP", new MaaRect(320, 626, 76, 30))
    ];

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex PureIntRegex();

    [GeneratedRegex(@"^(\d+)\s*/\s*(\d+)$")]
    private static partial Regex ApPairRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex AnyDigitsRegex();

    public string Name => HandlerName;

    private readonly AtomicStateStore _stateStore;
    private readonly Func<ITinyOcrEngine?>? _tinyOcrProvider;
    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Func<DateTimeOffset> _clock;
    private readonly NativeSessionStore? _sessions;

    public ResourceRecordAction(
        AtomicStateStore stateStore,
        ITinyOcrEngine? tinyOcr = null,
        NativeTimeoutGuard? timeoutGuard = null,
        Func<DateTimeOffset>? clock = null,
        NativeSessionStore? sessions = null,
        Func<ITinyOcrEngine?>? tinyOcrProvider = null)
    {
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _tinyOcrProvider = tinyOcrProvider ?? (tinyOcr is not null ? () => tinyOcr : null);
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _sessions = sessions;
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        if (_timeoutGuard.CheckTimeout(param.NodeName))
        {
            _timeoutGuard.StopMonitoring(param.NodeName);
            return false;
        }

        var metric = ResolveMetric(param);
            var now = _clock();

            int? stone = null;
            int? rf = null;
            int? coin = null;
            int? apVal = null;
            int? apUpper = null;
            int? dpVal = null;

            var tinyHits = new HashSet<string>(StringComparer.Ordinal);

            if (metric is "Stone" or "RF" or "AP" or "Coin" or "Batch" or "All")
            {
                if (context.TryGetCachedImagePooled(out var cachedLease))
                {
                    using (cachedLease)
                    {
                        var cachedFrame = cachedLease.Frame;
                        if (cachedFrame is not null && cachedFrame.IsStandard720pBgr)
                        {
                            var tinyOcr = _tinyOcrProvider?.Invoke();
                            if (tinyOcr is { IsAvailable: true })
                            {
                                var parsed = ReadHomepageWithTinyOcr(cachedFrame, tinyOcr, HomepageMinConfidence);
                                if (parsed.Stone.HasValue) { stone = parsed.Stone; tinyHits.Add("Stone"); }
                                if (parsed.Rf.HasValue) { rf = parsed.Rf; tinyHits.Add("RF"); }
                                if (parsed.Coin.HasValue) { coin = parsed.Coin; tinyHits.Add("Coin"); }
                                if (parsed.ApValue.HasValue && parsed.ApUpperLimit.HasValue)
                                {
                                    apVal = parsed.ApValue;
                                    apUpper = parsed.ApUpperLimit;
                                    tinyHits.Add("AP");
                                }
                            }
                        }
                    }
                }
            }

            // Fallback to pipeline RecognitionDetail if metric wasn't filled by TinyOCR.
            if (metric is not ("Batch" or "All") && !tinyHits.Contains(metric))
            {
                var filtered = param.RecognitionDetail?.FilteredResults ?? [];
                switch (metric)
                {
                    case "DP":
                        if (filtered.Count > 0)
                            dpVal = filtered.Count;
                        break;
                    case "AP":
                        if (filtered.Count > 0)
                        {
                            var matches = AnyDigitsRegex().Matches(filtered[0].Text ?? "");
                            if (matches.Count >= 2 &&
                                int.TryParse(matches[0].Value, out var v) &&
                                int.TryParse(matches[1].Value, out var u))
                            {
                                apVal = v;
                                apUpper = u;
                            }
                        }
                        break;
                    case "Stone":
                        if (filtered.Count > 0)
                        {
                            var cleaned = (filtered[0].Text ?? "").Replace(",", "").Trim();
                            var m = AnyDigitsRegex().Match(cleaned);
                            if (m.Success && int.TryParse(m.Value, out var v))
                                stone = v;
                        }
                        break;
                    case "RF":
                        if (filtered.Count > 0)
                        {
                            var cleaned = (filtered[0].Text ?? "").Replace(",", "").Trim();
                            var m = AnyDigitsRegex().Match(cleaned);
                            if (m.Success && int.TryParse(m.Value, out var v))
                                rf = v;
                        }
                        break;
                    case "Coin":
                        if (filtered.Count > 0)
                        {
                            var cleaned = (filtered[0].Text ?? "").Replace(",", "").Trim();
                            var m = AnyDigitsRegex().Match(cleaned);
                            if (m.Success && int.TryParse(m.Value, out var v))
                                coin = v;
                        }
                        break;
                }
            }

            var update = new HomepageResourceUpdate(stone, rf, coin, apVal, apUpper, dpVal);
            _stateStore.UpdateResources(update, now);
            if (apVal.HasValue && apUpper.HasValue && _sessions is not null)
            {
                _sessions.Update(context.SessionKey, session =>
                {
                    session.RemainingAp = apVal.Value;
                    session.ApUpperLimit = apUpper.Value;
                });
            }
            _timeoutGuard.StopMonitoring(param.NodeName);
            return true;
    }

    public static HomepageResourceUpdate ReadHomepageWithTinyOcr(
        MaaBgrFrame frame,
        ITinyOcrEngine engine,
        float minConfidence = HomepageMinConfidence)
    {
        if (!frame.IsStandard720pBgr || !engine.IsAvailable)
            return new HomepageResourceUpdate();

        try
        {
            var crops = new TinyOcrCrop[HomepageTinyRois.Length];
            for (var i = 0; i < HomepageTinyRois.Length; i++)
                crops[i] = TinyOcrBridge.SliceFrameRoi(frame, HomepageTinyRois[i].Roi);

            var batch = engine.RecognizeBatchBgr(crops, targetWidth: HomepageBatchWidth, digitOnly: false);
            return ParseHomepageBatchResults(batch, minConfidence);
        }
        catch
        {
            return new HomepageResourceUpdate();
        }
    }

    public static HomepageResourceUpdate ParseHomepageBatchResults(
        IReadOnlyList<TinyOcrItemResult> batchResults,
        float minConfidence = HomepageMinConfidence)
    {
        if (batchResults.Count != HomepageTinyRois.Length)
            return new HomepageResourceUpdate();

        int? stone = null;
        int? rf = null;
        int? coin = null;
        int? apVal = null;
        int? apUpper = null;

        for (var i = 0; i < HomepageTinyRois.Length; i++)
        {
            var item = batchResults[i];
            if (item.Confidence < minConfidence)
                continue;

            var cleaned = (item.Text ?? "").Replace(",", "").Trim();
            if (string.IsNullOrEmpty(cleaned))
                continue;

            var field = HomepageTinyRois[i].Field;
            if (field == "AP")
            {
                var m = ApPairRegex().Match(cleaned);
                if (m.Success &&
                    int.TryParse(m.Groups[1].Value, out var v) &&
                    int.TryParse(m.Groups[2].Value, out var u) &&
                    u > 0)
                {
                    apVal = v;
                    apUpper = u;
                }
            }
            else if (PureIntRegex().IsMatch(cleaned) && int.TryParse(cleaned, out var num))
            {
                switch (field)
                {
                    case "Stone": stone = num; break;
                    case "RF": rf = num; break;
                    case "Coin": coin = num; break;
                }
            }
        }

        return new HomepageResourceUpdate(stone, rf, coin, apVal, apUpper);
    }

    public static string ResolveMetric(MaaActionParam param)
    {
        if (!string.IsNullOrWhiteSpace(param.CustomActionParam))
        {
            try
            {
                if (JsonNode.Parse(param.CustomActionParam) is JsonObject obj &&
                    obj["metric"] is JsonValue mv &&
                    mv.GetValueKind() == JsonValueKind.String)
                {
                    var m = mv.GetValue<string>().Trim();
                    if (!string.IsNullOrEmpty(m))
                        return m;
                }
            }
            catch
            {
                // Fallback to node name.
            }
        }

        var node = param.NodeName ?? "";
        const string prefix = "ResourceRecord.";
        if (node.StartsWith(prefix, StringComparison.Ordinal))
            return node[prefix.Length..];

        return "";
    }
}
