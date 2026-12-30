using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Rules;

namespace Haa.Engine.NativeAgent.Recognizers;

/// <summary>
/// Wave 4 NativeAOT-safe custom recognizer exposing HAA32-multi (5-head single-pass OCR)
/// for pipeline custom recognition nodes while preserving fast fail-closed UtilsOCR fallback
/// for full-screen multi-line OCR or unavailable native runtime.
/// </summary>
public sealed class HaaTextOcrRecognizer : IMaaCustomRecognizer
{
    public const string HandlerName = "HaaTextOcr";
    public string Name => HandlerName;

    public const int MaxSingleLineHeight = 240;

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
        if (multi is not { IsAvailable: true, IsMultiHead: true } ||
            param.Frame is null ||
            param.Frame.Channels != 3 ||
            roi.Width < HaaTextOcrBridge.MinWidth ||
            roi.Height < HaaTextOcrBridge.MinHeight ||
            roi.Height > MaxSingleLineHeight ||
            !IsInsideFrame(param.Frame, roi))
        {
            return allowFallback
                ? RunUtilsOcrFallback(context, param.Frame, roi, expected)
                : NoMatch();
        }

        TinyOcrCrop crop;
        try
        {
            crop = TinyOcrBridge.SliceFrameRoi(param.Frame, roi);
        }
        catch
        {
            return allowFallback
                ? RunUtilsOcrFallback(context, param.Frame, roi, expected)
                : NoMatch();
        }

        if (expected.Count == 0)
        {
            var read = multi.ReadLineBgr(in crop, language, mode, expectedLiteral: null);
            return EvaluateReadResult(context, param.Frame, roi, read, expected, minConf, allowFallback, fallbackOnUncertain);
        }

        HaaTextReadResult? lastRead = null;
        var outOfVocab = false;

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
                    return BuildMatchResult(roi, read, fallbackUsed: false);
                continue;
            }

            // Regex expected patterns are compiled via SupportRuleVm.CompileSafeRegex and evaluated in C#
            var regexMode = mode == HaaTextMode.Auto ? HaaTextMode.Wide : mode;
            var rawRead = multi.ReadLineBgr(in crop, language, regexMode, expectedLiteral: null);
            lastRead = rawRead;
            if (!rawRead.Accepted || rawRead.Confidence < minConf)
                continue;

            try
            {
                var rx = SupportRuleVm.CompileSafeRegex(cand);
                if (rx.IsMatch(rawRead.Text))
                    return BuildMatchResult(roi, rawRead, fallbackUsed: false);
            }
            catch
            {
                // Invalid or timed-out regex: fail closed and allow UtilsOCR fallback below.
                outOfVocab = true;
            }
        }

        if (allowFallback && (outOfVocab || fallbackOnUncertain))
            return RunUtilsOcrFallback(context, param.Frame, roi, expected);

        if (lastRead.HasValue)
            return new MaaRecognitionResult(false, roi, BuildDetailJson(lastRead.Value, fallbackUsed: false));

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

    private MaaRecognitionResult EvaluateReadResult(
        IMaaActionContext context,
        MaaBgrFrame frame,
        MaaRect roi,
        HaaTextReadResult read,
        IReadOnlyList<string> expected,
        float minConf,
        bool allowFallback,
        bool fallbackOnUncertain)
    {
        if (read.Accepted && read.Confidence >= minConf)
            return BuildMatchResult(roi, read, fallbackUsed: false);

        if (allowFallback && ((read.Reasons & HaaTextReasons.OutOfVocab) != 0 || fallbackOnUncertain))
            return RunUtilsOcrFallback(context, frame, roi, expected);

        return new MaaRecognitionResult(false, roi, BuildDetailJson(read, fallbackUsed: false));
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
