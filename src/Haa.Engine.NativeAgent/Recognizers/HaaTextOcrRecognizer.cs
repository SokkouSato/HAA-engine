using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Rules;

namespace Haa.Engine.NativeAgent.Recognizers;

/// <summary>
/// Wave 4 NativeAOT-safe custom recognizer exposing HAA32-multi (5-head single-pass OCR)
/// for pipeline custom recognition nodes while preserving fast fail-closed UtilsOCR fallback
/// for unavailable native runtime.
/// </summary>
public sealed class HaaTextOcrRecognizer : IMaaCustomRecognizer
{
    public const string HandlerName = "HaaTextOcr";
    public string Name => HandlerName;

    public const int MaxSingleLineHeight = 240;

    /// <summary>
    /// ROIs at or below this height are read directly as a single HAA32-multi line without
    /// paying for a detector pass. Taller ROIs use the two-stage detector-assisted path.
    /// </summary>
    public const int DirectSingleLineMaxHeight = 130;

    /// <summary>
    /// Minimum ROI height that is worth retrying through the detector path after a failed
    /// direct single-line read (two stacked lines need at least this much vertical room).
    /// </summary>
    private const int TwoStageRetryMinHeight = 64;

    private const int DetectorPadX = 5;
    private const int DetectorPadY = 4;

    private readonly NativeSessionStore _sessions;
    private readonly Func<ITinyOcrEngine?> _tinyOcrProvider;

    public HaaTextOcrRecognizer(
        NativeSessionStore sessions,
        Func<ITinyOcrEngine?> tinyOcrProvider)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _tinyOcrProvider = tinyOcrProvider ?? throw new ArgumentNullException(nameof(tinyOcrProvider));
    }

    public MaaRecognitionResult Analyze(IMaaActionContext context, MaaRecognitionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        var paramObj = ParseParamObject(param.CustomRecognitionParam);
        var roi = ResolveRoi(paramObj, param.Roi, param.Frame);
        var expected = ReadExpectedList(paramObj?["expected"]);
        var mode = ParseMode(ReadString(paramObj?["mode"]));
        var language = ResolveLanguage(ReadString(paramObj?["lang"]), context.SessionKey);
        var minConf = ReadFloat(paramObj?["min_conf"] ?? paramObj?["threshold"], defaultValue: 0f);
        var allowFallback = ReadBool(paramObj?["fallback"], defaultValue: true);
        var fallbackOnUncertain = ReadBool(paramObj?["fallback_on_uncertain"], defaultValue: false);
        var forceRegex = ReadBool(paramObj?["regex"], defaultValue: false);
        var forceLiteral = ReadBool(paramObj?["literal"], defaultValue: false);

        var engine = _tinyOcrProvider();
        var multi = engine as IHaaTextOcrEngine;
        var frame = param.Frame;
        if (multi is not { IsAvailable: true, IsMultiHead: true } ||
            frame is null ||
            frame.Channels != 3 ||
            roi.Width < HaaTextOcrBridge.MinWidth ||
            roi.Height < HaaTextOcrBridge.MinHeight ||
            !IsInsideFrame(frame, roi))
        {
            return allowFallback
                ? RunUtilsOcrFallback(context, frame, roi, expected)
                : NoMatch();
        }

        if (roi.Height <= DirectSingleLineMaxHeight)
        {
            var single = TryReadSingleLine(multi, frame, roi, expected, language, mode, minConf, forceRegex, forceLiteral);
            if (single.Matched is not null)
                return single.Matched;

            if (roi.Height >= TwoStageRetryMinHeight)
            {
                var stacked = TryReadDetectedLines(
                    context, multi, frame, roi, expected, language, mode, minConf, forceRegex, forceLiteral);
                if (stacked.Matched is not null)
                    return stacked.Matched;

                if (allowFallback && (stacked.OutOfVocab || single.OutOfVocab || fallbackOnUncertain))
                    return RunUtilsOcrFallback(context, frame, roi, expected);
            }

            if (allowFallback && (single.OutOfVocab || fallbackOnUncertain))
                return RunUtilsOcrFallback(context, frame, roi, expected);

            if (single.LastRead.HasValue)
                return new MaaRecognitionResult(false, roi, BuildDetailJson(single.LastRead.Value, fallbackUsed: false));

            return NoMatch();
        }

        var lines = TryReadDetectedLines(
            context, multi, frame, roi, expected, language, mode, minConf, forceRegex, forceLiteral);
        if (lines.Matched is not null)
            return lines.Matched;

        return allowFallback
            ? RunUtilsOcrFallback(context, frame, roi, expected)
            : NoMatch();
    }

    private HaaTextLanguage ResolveLanguage(string? rawLang, string sessionKey)
    {
        if (string.IsNullOrWhiteSpace(rawLang) || string.Equals(rawLang.Trim(), "session", StringComparison.OrdinalIgnoreCase))
        {
            var sessionLang = _sessions.Read(sessionKey, s => Wave2ActionHelpers.NormalizeLanguageCode(s.CurrentLang));
            return HaaTextOcrBridge.MapLanguage(sessionLang);
        }
        return HaaTextOcrBridge.MapLanguage(rawLang);
    }

    private sealed record SingleLineOutcome(
        MaaRecognitionResult? Matched,
        HaaTextReadResult? LastRead,
        bool OutOfVocab)
    {
        public static SingleLineOutcome Empty { get; } = new(null, null, false);
    }

    private sealed record DetectedOutcome(MaaRecognitionResult? Matched, bool OutOfVocab)
    {
        public static DetectedOutcome Empty { get; } = new(null, false);
    }

    /// <summary>
    /// Zero-ONNX direct read of the ROI as one HAA32-multi line, including literal and
    /// safe-regex expected handling.
    /// </summary>
    private static SingleLineOutcome TryReadSingleLine(
        IHaaTextOcrEngine multi,
        MaaBgrFrame frame,
        MaaRect roi,
        IReadOnlyList<string> expected,
        HaaTextLanguage language,
        HaaTextMode mode,
        float minConf,
        bool forceRegex,
        bool forceLiteral)
    {
        TinyOcrCrop crop;
        try
        {
            crop = TinyOcrBridge.SliceFrameRoi(frame, roi);
        }
        catch
        {
            return SingleLineOutcome.Empty;
        }

        if (expected.Count == 0)
        {
            var read = multi.ReadLineBgr(in crop, language, mode, expectedLiteral: null);
            if (read.Accepted && read.Confidence >= minConf)
                return new SingleLineOutcome(BuildMatchResult(roi, read, fallbackUsed: false), read, false);
            return new SingleLineOutcome(null, read, (read.Reasons & HaaTextReasons.OutOfVocab) != 0);
        }

        HaaTextReadResult? lastRead = null;
        var outOfVocab = false;
        var regexMode = mode == HaaTextMode.Auto ? HaaTextMode.Wide : mode;

        foreach (var cand in expected)
        {
            if (string.IsNullOrEmpty(cand))
                continue;

            var isRegex = !forceLiteral && (forceRegex || LooksLikeRegexPattern(cand));
            if (!isRegex)
            {
                var read = multi.ReadLineBgr(in crop, language, mode, cand);
                lastRead = read;
                if ((read.Reasons & HaaTextReasons.OutOfVocab) != 0)
                    outOfVocab = true;
                if (read.Accepted && read.Confidence >= minConf)
                    return new SingleLineOutcome(BuildMatchResult(roi, read, fallbackUsed: false), read, outOfVocab);
                continue;
            }

            // Regex expected patterns are compiled via SupportRuleVm.CompileSafeRegex and evaluated in C#
            var rawRead = multi.ReadLineBgr(in crop, language, regexMode, expectedLiteral: null);
            lastRead = rawRead;
            if (!rawRead.Accepted || rawRead.Confidence < minConf)
                continue;

            try
            {
                var rx = SupportRuleVm.CompileSafeRegex(cand);
                if (rx.IsMatch(rawRead.Text))
                    return new SingleLineOutcome(BuildMatchResult(roi, rawRead, fallbackUsed: false), rawRead, outOfVocab);
            }
            catch
            {
                // Invalid or timed-out regex: fail closed and allow UtilsOCR fallback below.
                outOfVocab = true;
            }
        }

        if (outOfVocab && expected.Count > 0 &&
            TryMatchOpenTextRead(
                multi, in crop, language, expected, minConf, forceRegex, forceLiteral, out var openRead))
        {
            return new SingleLineOutcome(
                BuildMatchResult(roi, openRead, fallbackUsed: false), openRead, outOfVocab);
        }

        return new SingleLineOutcome(null, lastRead, outOfVocab);
    }

    /// <summary>
    /// Out-of-vocabulary escape hatch: re-reads the same crop with the open-text head and matches it
    /// against the expected list, so strings the UI vocabulary lacks still resolve without a
    /// MaaFramework detector round trip.
    /// </summary>
    private static bool TryMatchOpenTextRead(
        IHaaTextOcrEngine multi,
        in TinyOcrCrop crop,
        HaaTextLanguage language,
        IReadOnlyList<string> expected,
        float minConf,
        bool forceRegex,
        bool forceLiteral,
        out HaaTextReadResult read)
    {
        read = multi.ReadLineBgr(in crop, language, HaaTextMode.OpenText, expectedLiteral: null);
        if (!read.Accepted || read.Confidence < minConf || string.IsNullOrEmpty(read.Text))
            return false;

        foreach (var cand in expected)
        {
            if (string.IsNullOrEmpty(cand))
                continue;

            var isRegex = !forceLiteral && (forceRegex || LooksLikeRegexPattern(cand));
            if (!isRegex)
            {
                if (string.Equals(read.Text, cand, StringComparison.Ordinal) ||
                    string.Equals(read.Text.Trim(), cand.Trim(), StringComparison.Ordinal))
                    return true;
                continue;
            }

            try
            {
                if (SupportRuleVm.CompileSafeRegex(cand).IsMatch(read.Text))
                    return true;
            }
            catch
            {
                // Invalid or timed-out regex: keep scanning the remaining candidates.
            }
        }

        return false;
    }

    /// <summary>
    /// Detector-assisted HAA32-multi path: UtilsOCR supplies candidate line boxes inside the ROI,
    /// each padded box is cropped and read with the post-trained multi-head model.
    /// </summary>
    private static DetectedOutcome TryReadDetectedLines(
        IMaaActionContext context,
        IHaaTextOcrEngine multi,
        MaaBgrFrame frame,
        MaaRect roi,
        IReadOnlyList<string> expected,
        HaaTextLanguage language,
        HaaTextMode mode,
        float minConf,
        bool forceRegex,
        bool forceLiteral)
    {
        var detector = context.RunRecognition(
            "UtilsOCR",
            frame,
            Wave2ActionHelpers.BuildUtilsOcrOverride(roi, [""]));
        if (detector is null)
            return DetectedOutcome.Empty;

        var detected = detector.AllResults.Count > 0 ? detector.AllResults : detector.FilteredResults;
        if (detected.Count == 0)
            return DetectedOutcome.Empty;

        var regexMode = mode == HaaTextMode.Auto ? HaaTextMode.Wide : mode;
        var outOfVocab = false;
        MaaRecognitionResult? bestLine = null;
        var bestScore = double.NegativeInfinity;

        foreach (var item in detected)
        {
            var line = ExpandDetectedBox(frame, item.Box);
            if (line.Width < HaaTextOcrBridge.MinWidth ||
                line.Height < HaaTextOcrBridge.MinHeight ||
                line.Height > MaxSingleLineHeight)
                continue;

            TinyOcrCrop crop;
            try
            {
                crop = TinyOcrBridge.SliceFrameRoi(frame, line);
            }
            catch
            {
                continue;
            }

            if (expected.Count == 0)
            {
                var read = multi.ReadLineBgr(in crop, language, mode, expectedLiteral: null);
                if ((read.Reasons & HaaTextReasons.OutOfVocab) != 0)
                    outOfVocab = true;
                if (read.Accepted && read.Confidence >= minConf && read.Confidence > bestScore)
                {
                    bestScore = read.Confidence;
                    bestLine = BuildMatchResult(item.Box, read, fallbackUsed: false);
                }
                continue;
            }

            var boxOutOfVocab = false;
            foreach (var cand in expected)
            {
                if (string.IsNullOrEmpty(cand))
                    continue;

                var isRegex = !forceLiteral && (forceRegex || LooksLikeRegexPattern(cand));
                if (!isRegex)
                {
                    var read = multi.ReadLineBgr(in crop, language, mode, cand);
                    if ((read.Reasons & HaaTextReasons.OutOfVocab) != 0)
                    {
                        outOfVocab = true;
                        boxOutOfVocab = true;
                    }
                    if (read.Accepted && read.Confidence >= minConf)
                        return new DetectedOutcome(BuildMatchResult(item.Box, read, fallbackUsed: false), outOfVocab);
                    continue;
                }

                var rawRead = multi.ReadLineBgr(in crop, language, regexMode, expectedLiteral: null);
                if (!rawRead.Accepted || rawRead.Confidence < minConf)
                    continue;

                try
                {
                    if (SupportRuleVm.CompileSafeRegex(cand).IsMatch(rawRead.Text))
                        return new DetectedOutcome(BuildMatchResult(item.Box, rawRead, fallbackUsed: false), outOfVocab);
                }
                catch
                {
                    outOfVocab = true;
                }
            }

            if (boxOutOfVocab &&
                TryMatchOpenTextRead(
                    multi, in crop, language, expected, minConf, forceRegex, forceLiteral, out var openRead))
            {
                return new DetectedOutcome(
                    BuildMatchResult(item.Box, openRead, fallbackUsed: false), outOfVocab);
            }
        }

        if (bestLine is not null)
            return new DetectedOutcome(bestLine, outOfVocab);

        if (TryMatchDetectedText(detected, expected, forceRegex, forceLiteral, minConf) is { } textHit)
            return new DetectedOutcome(textHit, outOfVocab);

        return new DetectedOutcome(null, outOfVocab);
    }

    private static MaaRect ExpandDetectedBox(MaaBgrFrame frame, MaaRect box)
    {
        var x0 = Math.Max(0, box.X - DetectorPadX);
        var y0 = Math.Max(0, box.Y - DetectorPadY);
        var x1 = Math.Min(frame.Width, box.X + box.Width + DetectorPadX);
        var y1 = Math.Min(frame.Height, box.Y + box.Height + DetectorPadY);
        if (x1 <= x0 || y1 <= y0)
            return default;
        return new MaaRect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// Reuses the already-fetched detector texts so out-of-vocabulary strings still match
    /// without running the ONNX recognizer a second time.
    /// </summary>
    private static MaaRecognitionResult? TryMatchDetectedText(
        IReadOnlyList<MaaOcrItem> detected,
        IReadOnlyList<string> expected,
        bool forceRegex,
        bool forceLiteral,
        float minConf)
    {
        if (expected.Count == 0)
            return null;

        foreach (var item in detected)
        {
            if (string.IsNullOrEmpty(item.Text) || item.Score < minConf)
                continue;

            foreach (var cand in expected)
            {
                if (string.IsNullOrEmpty(cand))
                    continue;

                var isRegex = !forceLiteral && (forceRegex || LooksLikeRegexPattern(cand));
                if (!isRegex)
                {
                    if (string.Equals(item.Text, cand, StringComparison.Ordinal) ||
                        string.Equals(item.Text.Trim(), cand.Trim(), StringComparison.Ordinal))
                        return BuildDetectedTextResult(item);
                    continue;
                }

                try
                {
                    if (SupportRuleVm.CompileSafeRegex(cand).IsMatch(item.Text))
                        return BuildDetectedTextResult(item);
                }
                catch
                {
                    // Invalid or timed-out regex: keep scanning the remaining candidates.
                }
            }
        }

        return null;
    }

    private static MaaRecognitionResult BuildDetectedTextResult(MaaOcrItem item)
    {
        var detail = new JsonObject
        {
            ["fallback"] = "UtilsOCR",
            ["text"] = item.Text,
            ["confidence"] = item.Score
        };
        return new MaaRecognitionResult(true, item.Box, detail.ToJsonString());
    }

    private static MaaRecognitionResult RunUtilsOcrFallback(
        IMaaActionContext context,
        MaaBgrFrame? frame,
        MaaRect roi,
        IReadOnlyList<string> expected)
    {
        if (frame is null)
            return NoMatch();

        var fallbackDetail = context.RunRecognition(
            "UtilsOCR",
            frame,
            Wave2ActionHelpers.BuildUtilsOcrOverride(roi, expected.Count > 0 ? expected : null));
        if (fallbackDetail is null || (!fallbackDetail.Hit && fallbackDetail.FilteredResults.Count == 0))
            return NoMatch();

        var best = Wave2ActionHelpers.GetBestResult(fallbackDetail);
        var box = fallbackDetail.Box ?? (best?.Box ?? roi);
        var detail = new JsonObject
        {
            ["fallback"] = "UtilsOCR",
            ["text"] = best?.Text ?? "",
            ["confidence"] = best?.Score ?? 0.0
        };
        return new MaaRecognitionResult(true, box, detail.ToJsonString());
    }

    private static MaaRecognitionResult BuildMatchResult(MaaRect roi, HaaTextReadResult read, bool fallbackUsed)
        => new(true, roi, BuildDetailJson(read, fallbackUsed));

    private static string BuildDetailJson(HaaTextReadResult read, bool fallbackUsed)
    {
        var obj = new JsonObject
        {
            ["text"] = read.Text,
            ["confidence"] = read.Confidence,
            ["minimum"] = read.MinimumConfidence,
            ["head"] = read.Head.ToString(),
            ["status"] = read.Status.ToString(),
            ["reasons"] = (uint)read.Reasons,
            ["feature_passes"] = read.FeaturePasses,
            ["fallback"] = fallbackUsed ? "UtilsOCR" : "none"
        };
        return obj.ToJsonString();
    }

    private static MaaRecognitionResult NoMatch() => new(false, default, "{}");

    internal static bool LooksLikeRegexPattern(string pattern)
    {
        foreach (var ch in pattern)
        {
            if (ch is '^' or '$' or '\\' or '[' or ']' or '*' or '+' or '?' or '|' or '{' or '}')
                return true;
        }
        return false;
    }

    private static HaaTextMode ParseMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return HaaTextMode.Auto;
        return raw.Trim().ToLowerInvariant() switch
        {
            "auto" => HaaTextMode.Auto,
            "ui" => HaaTextMode.Ui,
            "general" => HaaTextMode.General,
            "jp" or "japanese" => HaaTextMode.Japanese,
            "digit" or "digits" or "num" or "numeric" => HaaTextMode.Digits,
            "wide" => HaaTextMode.Wide,
            "open" or "open_text" or "opentext" => HaaTextMode.OpenText,
            _ => HaaTextMode.Auto
        };
    }

    private static MaaRect ResolveRoi(JsonObject? paramObj, MaaRect paramRoi, MaaBgrFrame? frame)
    {
        if (paramObj?["roi"] is JsonArray arr && arr.Count >= 4)
        {
            var x = arr[0]?.GetValue<int>() ?? 0;
            var y = arr[1]?.GetValue<int>() ?? 0;
            var w = arr[2]?.GetValue<int>() ?? 0;
            var h = arr[3]?.GetValue<int>() ?? 0;
            if (w > 0 && h > 0)
                return new MaaRect(x, y, w, h);
        }

        if (paramRoi.Width > 0 && paramRoi.Height > 0)
            return paramRoi;

        return frame is not null ? new MaaRect(0, 0, frame.Width, frame.Height) : default;
    }

    private static bool IsInsideFrame(MaaBgrFrame frame, MaaRect roi)
        => roi.X >= 0 &&
           roi.Y >= 0 &&
           roi.Width > 0 &&
           roi.Height > 0 &&
           (long)roi.X + roi.Width <= frame.Width &&
           (long)roi.Y + roi.Height <= frame.Height;

    private static JsonObject? ParseParamObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            return JsonNode.Parse(raw) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ReadExpectedList(JsonNode? node)
    {
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
        {
            var s = jv.GetValue<string>();
            return string.IsNullOrEmpty(s) ? [] : [s];
        }
        if (node is JsonArray arr)
        {
            var items = new List<string>(arr.Count);
            foreach (var item in arr)
            {
                if (item is JsonValue sv && sv.GetValueKind() == JsonValueKind.String)
                {
                    var s = sv.GetValue<string>();
                    if (!string.IsNullOrEmpty(s))
                        items.Add(s);
                }
            }
            return items;
        }
        return [];
    }

    private static string? ReadString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>() : null;

    private static float ReadFloat(JsonNode? node, float defaultValue)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<float>(out var fv))
                return fv;
            if (jv.TryGetValue<double>(out var dv))
                return (float)dv;
        }
        return defaultValue;
    }

    private static bool ReadBool(JsonNode? node, bool defaultValue)
    {
        if (node is JsonValue jv && jv.TryGetValue<bool>(out var b))
            return b;
        return defaultValue;
    }
}

/// <summary>
/// Wave 4 optional opt-in module registering HaaTextOcr without altering default "auto" (17-handler) count.
/// </summary>
public sealed class Wave4TextOcrModule : INativeHandlerModule
{
    public const string Id = "wave4";
    public string ModuleId => Id;
    public string Wave => Id;
    public bool IncludeInAuto => false;

    public IReadOnlyList<NativeHandlerDescriptor> Handlers { get; } =
    [
        new(HaaTextOcrRecognizer.HandlerName, NativeHandlerKind.Recognizer, Id)
    ];

    public bool TryRegister(
        string handlerName,
        MaaCustomHandlerRegistry registry,
        NativeHandlerRegistrationContext context)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(context);

        if (!string.Equals(handlerName, HaaTextOcrRecognizer.HandlerName, StringComparison.Ordinal))
            return false;

        registry.RegisterRecognition(new HaaTextOcrRecognizer(context.SessionStore, context.GetTinyOcrEngine));
        return true;
    }
}
