using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
        var (expected, hasInvalidEmptyExpected) = ReadExpectedList(paramObj?["expected"]);
        if (hasInvalidEmptyExpected)
            return NoMatch();

        var mode = ParseMode(ReadString(paramObj?["mode"]));
        var language = ResolveLanguage(ReadString(paramObj?["lang"]), context.SessionKey);
        var minConf = ReadFloat(paramObj?["min_conf"] ?? paramObj?["threshold"], defaultValue: 0f);
        // "detect" is the current name for "allow the MaaFramework line-box detector pass";
        // "fallback" is still accepted so existing pipelines keep working.
        var allowFallback = ReadBool(paramObj?["detect"] ?? paramObj?["fallback"], defaultValue: true);
        var fallbackOnUncertain = ReadBool(paramObj?["fallback_on_uncertain"], defaultValue: false);
        var forceRegex = ReadBool(paramObj?["regex"], defaultValue: false);
        var forceLiteral = ReadBool(paramObj?["literal"], defaultValue: false);

        // Recognition is exclusively HAA32-multi. MaaFramework is only used as a line-box detector
        // for multi-line ROIs; its own OCR text is never consumed and there is no rec fallback.
        var allowDetector = allowFallback;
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
            return NoMatch();
        }

        var compiledExpected = CompileExpectedCandidates(expected, forceRegex, forceLiteral);

        if (roi.Height <= DirectSingleLineMaxHeight)
        {
            var single = TryReadSingleLine(multi, frame, roi, compiledExpected, language, mode, minConf, forceLiteral);
            if (single.Matched is not null)
                return single.Matched;

            if (allowDetector && (roi.Height >= TwoStageRetryMinHeight || fallbackOnUncertain))
            {
                var stacked = TryReadDetectedLines(
                    context, multi, frame, roi, compiledExpected, language, mode, minConf, forceLiteral);
                if (stacked.Matched is not null)
                    return stacked.Matched;
            }

            if (single.LastRead.HasValue)
                return new MaaRecognitionResult(false, roi, BuildDetailJson(single.LastRead.Value, fallbackUsed: false));

            return NoMatch();
        }

        if (!allowDetector)
            return NoMatch();

        var lines = TryReadDetectedLines(
            context, multi, frame, roi, compiledExpected, language, mode, minConf, forceLiteral);
        if (lines.Matched is not null)
            return lines.Matched;

        if (lines.LastRead.HasValue)
            return new MaaRecognitionResult(false, roi, BuildDetailJson(lines.LastRead.Value, fallbackUsed: false));

        return NoMatch();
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

    private sealed record SingleLineOutcome(MaaRecognitionResult? Matched, HaaTextReadResult? LastRead)
    {
        public static SingleLineOutcome Empty { get; } = new(null, null);
    }

    private sealed record DetectedOutcome(MaaRecognitionResult? Matched, HaaTextReadResult? LastRead)
    {
        public static DetectedOutcome Empty { get; } = new(null, null);
    }

    private readonly record struct CropMatchOutcome(HaaTextReadResult? MatchedRead, HaaTextReadResult? LastRead);

    private readonly record struct ExpectedCandidate(
        string Raw,
        string Normalized,
        bool IsRegex,
        Regex? CompiledRegex);

    private static IReadOnlyList<ExpectedCandidate> CompileExpectedCandidates(
        IReadOnlyList<string> expected,
        bool forceRegex,
        bool forceLiteral)
    {
        if (expected.Count == 0)
            return [];

        var compiled = new List<ExpectedCandidate>(expected.Count);
        foreach (var cand in expected)
        {
            if (string.IsNullOrEmpty(cand))
                continue;

            if (!forceLiteral && (forceRegex || LooksLikeRegexPattern(cand)))
            {
                Regex? rx = null;
                try
                {
                    rx = SupportRuleVm.CompileSafeRegex(cand);
                }
                catch
                {
                    // Invalid regex: preserve non-empty candidate list with null regex so it fails closed.
                }
                compiled.Add(new ExpectedCandidate(cand, string.Empty, IsRegex: true, CompiledRegex: rx));
            }
            else
            {
                compiled.Add(new ExpectedCandidate(cand, NormalizeForExpectedMatch(cand), IsRegex: false, CompiledRegex: null));
            }
        }
        return compiled;
    }

    /// <summary>
    /// Zero-ONNX direct read of the ROI as one HAA32-multi line, including literal,
    /// normalized substring, and safe-regex expected handling.
    /// </summary>
    private static SingleLineOutcome TryReadSingleLine(
        IHaaTextOcrEngine multi,
        MaaBgrFrame frame,
        MaaRect roi,
        IReadOnlyList<ExpectedCandidate> expected,
        HaaTextLanguage language,
        HaaTextMode mode,
        float minConf,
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

        var outcome = TryMatchCrop(
            multi, in crop, language, mode, expected, minConf, forceLiteral);
        if (outcome.MatchedRead is { } matched)
            return new SingleLineOutcome(BuildMatchResult(roi, matched, fallbackUsed: false), matched);

        return new SingleLineOutcome(null, outcome.LastRead);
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
        IReadOnlyList<ExpectedCandidate> expected,
        HaaTextLanguage language,
        HaaTextMode mode,
        float minConf,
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

        HaaTextReadResult? lastRead = null;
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

            var outcome = TryMatchCrop(
                multi, in crop, language, mode, expected, minConf, forceLiteral);
            if (outcome.LastRead.HasValue)
                lastRead = outcome.LastRead;

            if (outcome.MatchedRead is not { } matched)
                continue;

            if (expected.Count == 0)
            {
                if (matched.Confidence > bestScore)
                {
                    bestScore = matched.Confidence;
                    bestLine = BuildMatchResult(item.Box, matched, fallbackUsed: false);
                }
                continue;
            }

            return new DetectedOutcome(BuildMatchResult(item.Box, matched, fallbackUsed: false), matched);
        }

        if (bestLine is not null)
            return new DetectedOutcome(bestLine, lastRead);

        return new DetectedOutcome(null, lastRead);
    }

    private static CropMatchOutcome TryMatchCrop(
        IHaaTextOcrEngine multi,
        in TinyOcrCrop crop,
        HaaTextLanguage language,
        HaaTextMode mode,
        IReadOnlyList<ExpectedCandidate> expected,
        float minConf,
        bool forceLiteral)
    {
        if (expected.Count == 0)
        {
            var read = multi.ReadLineBgr(in crop, language, mode, expectedLiteral: null);
            return IsAcceptedRead(read, minConf)
                ? new CropMatchOutcome(read, read)
                : new CropMatchOutcome(null, read);
        }

        if (forceLiteral)
            return TryMatchCropForceLiteral(multi, in crop, language, mode, expected, minConf);

        // Default MaaFramework OCR semantics: read once with expectedLiteral: null so HAA_AUTO
        // evaluates HAA_UI + open-head on a single backbone pass, then match regex or normalized
        // substring across all candidates.
        var initial = multi.ReadLineBgr(in crop, language, mode, expectedLiteral: null);
        if (initial.Status is HaaTextStatus.Invalid or HaaTextStatus.Failed)
            return new CropMatchOutcome(null, initial);

        var lastRead = initial;
        var hasAcceptedRead = IsAcceptedRead(initial, minConf);

        if (hasAcceptedRead && TryMatchAnyExpected(initial, expected))
            return new CropMatchOutcome(initial, initial);

        if (!hasAcceptedRead && mode == HaaTextMode.Auto && IsOutOfVocabOrNonText(initial))
        {
            var openRead = multi.ReadLineBgr(in crop, language, HaaTextMode.OpenText, expectedLiteral: null);
            if (openRead.Accepted || !lastRead.Accepted)
                lastRead = openRead;

            if (IsAcceptedRead(openRead, minConf))
            {
                hasAcceptedRead = true;
                if (TryMatchAnyExpected(openRead, expected))
                    return new CropMatchOutcome(openRead, openRead);
            }
        }

        // Final exact-literal rescue for non-regex candidates (e.g., borderline UI labels where
        // passing expectedLiteral lowers native HAA_UI acceptance thresholds).
        if (!hasAcceptedRead && mode is HaaTextMode.Auto or HaaTextMode.Ui)
        {
            foreach (var cand in expected)
            {
                if (cand.IsRegex)
                    continue;

                var rescue = multi.ReadLineBgr(in crop, language, mode, cand.Raw);
                if (rescue.Accepted || (!lastRead.Accepted && !string.IsNullOrEmpty(rescue.Text)))
                    lastRead = rescue;

                if (IsAcceptedRead(rescue, minConf) &&
                    MatchesNormalizedExpected(
                        NormalizeForExpectedMatch(rescue.Text),
                        rescue.MinimumConfidence,
                        cand.Normalized,
                        exactMatch: false))
                {
                    return new CropMatchOutcome(rescue, rescue);
                }
            }
        }

        return new CropMatchOutcome(null, lastRead);
    }

    private static CropMatchOutcome TryMatchCropForceLiteral(
        IHaaTextOcrEngine multi,
        in TinyOcrCrop crop,
        HaaTextLanguage language,
        HaaTextMode mode,
        IReadOnlyList<ExpectedCandidate> expected,
        float minConf)
    {
        HaaTextReadResult? lastRead = null;
        var outOfVocab = false;

        foreach (var cand in expected)
        {
            var read = multi.ReadLineBgr(in crop, language, mode, cand.Raw);
            lastRead = read;
            if ((read.Reasons & HaaTextReasons.OutOfVocab) != 0)
                outOfVocab = true;
            if (IsAcceptedRead(read, minConf) &&
                MatchesNormalizedExpected(
                    NormalizeForExpectedMatch(read.Text),
                    read.MinimumConfidence,
                    cand.Normalized,
                    exactMatch: true))
            {
                return new CropMatchOutcome(read, read);
            }
        }

        if (outOfVocab)
        {
            var openRead = multi.ReadLineBgr(in crop, language, HaaTextMode.OpenText, expectedLiteral: null);
            lastRead = openRead;
            if (IsAcceptedRead(openRead, minConf))
            {
                var normOpen = NormalizeForExpectedMatch(openRead.Text);
                foreach (var cand in expected)
                {
                    if (MatchesNormalizedExpected(normOpen, openRead.MinimumConfidence, cand.Normalized, exactMatch: true))
                        return new CropMatchOutcome(openRead, openRead);
                }
            }
        }

        return new CropMatchOutcome(null, lastRead);
    }

    private static bool IsAcceptedRead(HaaTextReadResult read, float minConf)
        => read.Accepted && read.Confidence >= minConf;

    private static bool IsOutOfVocabOrNonText(HaaTextReadResult read)
        => (read.Reasons & (HaaTextReasons.OutOfVocab | HaaTextReasons.NonText)) != 0;

    private static bool TryMatchAnyExpected(
        HaaTextReadResult read,
        IReadOnlyList<ExpectedCandidate> expected)
    {
        string? normText = null;
        foreach (var cand in expected)
        {
            if (cand.IsRegex)
            {
                if (cand.CompiledRegex is null)
                    continue;
                try
                {
                    if (cand.CompiledRegex.IsMatch(read.Text))
                        return true;
                }
                catch
                {
                    // Timed-out regex: keep scanning remaining candidates.
                }
                continue;
            }

            normText ??= NormalizeForExpectedMatch(read.Text);
            if (MatchesNormalizedExpected(normText, read.MinimumConfidence, cand.Normalized, exactMatch: false))
                return true;
        }
        return false;
    }

    private static bool MatchesNormalizedExpected(
        string normText,
        float minimumConfidence,
        string normCand,
        bool exactMatch)
    {
        if (normCand.Length == 0)
            return false;

        var matched = exactMatch
            ? string.Equals(normText, normCand, StringComparison.Ordinal)
            : normText.Contains(normCand, StringComparison.Ordinal);
        if (!matched)
            return false;

        if (HasAmbiguousStemRun(normCand) && minimumConfidence < 0.90f)
            return false;

        return true;
    }

    internal static string NormalizeForExpectedMatch(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            var ch = raw;
            if (ch is >= '\uFF01' and <= '\uFF5E')
                ch = (char)(ch - 0xFEE0);
            else if (char.IsWhiteSpace(ch))
                ch = ' ';

            if (ch == ' ' && (sb.Length == 0 || sb[^1] == ' '))
                continue;

            sb.Append(ch);
        }

        if (sb.Length > 0 && sb[^1] == ' ')
            sb.Length--;

        return sb.ToString();
    }

    internal static bool HasAmbiguousStemRun(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var runLen = 0;
        var hasUpperI = false;
        foreach (var c in text)
        {
            if (c is 'I' or 'l')
            {
                runLen++;
                if (c == 'I')
                    hasUpperI = true;
                if (runLen >= 2 && hasUpperI)
                    return true;
            }
            else
            {
                runLen = 0;
                hasUpperI = false;
            }
        }
        return false;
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

    private static (IReadOnlyList<string> Expected, bool HasInvalidEmptyExpected) ReadExpectedList(JsonNode? node)
    {
        if (node is null)
            return ([], false);

        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
        {
            var s = jv.GetValue<string>();
            return string.IsNullOrWhiteSpace(s) ? ([], true) : ([s], false);
        }

        if (node is JsonArray arr)
        {
            if (arr.Count == 0)
                return ([], false);

            var items = new List<string>(arr.Count);
            foreach (var item in arr)
            {
                if (item is JsonValue sv && sv.GetValueKind() == JsonValueKind.String)
                {
                    var s = sv.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(s))
                        items.Add(s);
                }
            }
            return items.Count == 0 ? ([], true) : (items, false);
        }

        return ([], false);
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
