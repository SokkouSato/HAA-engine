using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Shared, NativeAOT-safe helpers for Wave 2A native custom actions matching
/// legacy Python ActionContext, ActUtils.detect_lang, and ap_goal.py semantics.
/// </summary>
internal static partial class Wave2ActionHelpers
{
    public static readonly int[] DefaultProbeScheduleMs =
    [
        100, 100, 100, 100, 100,
        500, 500, 500, 500,
        1000, 1000, 1000
    ];

    public static readonly string[] DefaultIgnoreWords =
    [
        "ATK", "DEF", "HP", "SP", "CD",
        "Energy", "Shield", "Damage", "Heal", "Buff", "Debuff",
        "进行度", "進行度", "COMPELETED", "x100"
    ];

    // Simplified vs Traditional discriminator sets covering HAA UI, weekly missions, and quest terms.
    private static readonly HashSet<char> SimplifiedOnlyChars =
    [
        '显', '组', '队', '画', '计', '点', '体', '敌', '个', '务',
        '选', '择', '关', '闭', '继', '续', '转', '弃', '试', '炼',
        '击', '斩', '横', '无', '级', '进', '时', '钟', '领', '奖',
        '励', '战', '胜', '败', '确', '认', '单', '双', '属', '装'
    ];

    private static readonly HashSet<char> TraditionalOnlyChars =
    [
        '顯', '協', '編', '組', '隊', '畫', '計', '點', '體', '敵',
        '個', '務', '選', '擇', '關', '閉', '繼', '續', '轉', '棄',
        '試', '煉', '擊', '斬', '橫', '無', '級', '進', '時', '鐘',
        '領', '獎', '勵', '戰', '勝', '敗', '確', '認', '單', '雙',
        '屬', '裝', '週', '滅'
    ];

    private const int MaxPlausibleStageApCost = 200;

    private static readonly string[] CjkStageApPrefixes =
    [
        "消耗体力", "体力消耗", "消耗體力", "體力消耗", "消費スタミナ", "スタミナ消費"
    ];

    public static int ProbeDelayMs(int attempt, int[]? scheduleMs = null)
    {
        var sched = scheduleMs is { Length: > 0 } ? scheduleMs : DefaultProbeScheduleMs;
        var idx = Math.Clamp(attempt, 0, sched.Length - 1);
        return sched[idx];
    }

    public static bool SleepProbe(IMaaActionContext context, int attempt, int[]? scheduleMs = null)
    {
        if (context.IsStopping)
            return false;
        var delay = ProbeDelayMs(attempt, scheduleMs);
        if (delay > 0)
            context.SleepMs(delay);
        return !context.IsStopping;
    }

    public static bool SleepStoppableMs(IMaaActionContext context, int milliseconds)
    {
        if (context.IsStopping)
            return false;
        if (milliseconds > 0)
            context.SleepMs(milliseconds);
        return !context.IsStopping;
    }

    public static bool IsRealImage(MaaBgrFrame? frame, int minSide = 1)
        => frame is not null && frame.Width >= minSide && frame.Height >= minSide && frame.Channels >= 3;

    public static bool IsRecognitionHit(MaaRecognitionDetail? detail)
        => detail is not null && (detail.Hit || detail.Box.HasValue || detail.FilteredResults.Count > 0);

    public static MaaOcrItem? GetBestResult(MaaRecognitionDetail? detail)
    {
        if (detail is null)
            return null;
        if (detail.FilteredResults.Count > 0)
            return detail.FilteredResults[0];
        if (detail.Hit && detail.Box.HasValue)
            return new MaaOcrItem("", detail.Box.Value, 1.0);
        return null;
    }

    public static MaaRect ExtractHitBox(MaaRecognitionDetail? detail)
    {
        if (detail is null)
            return default;
        if (detail.FilteredResults.Count > 0 && IsPositiveRect(detail.FilteredResults[0].Box))
            return detail.FilteredResults[0].Box;
        if (detail.Box.HasValue)
            return detail.Box.Value;
        return default;
    }

    public static bool IsPositiveRect(MaaRect rect) => rect.Width > 0 && rect.Height > 0;

    public static JsonArray ToRectArray(MaaRect rect)
        => new(rect.X, rect.Y, rect.Width, rect.Height);

    public static string BuildUtilsOcrOverride(MaaRect roi, IReadOnlyList<string>? expected = null, string? orderBy = null)
    {
        var paramObj = new JsonObject
        {
            ["roi"] = ToRectArray(roi)
        };
        if (expected is not null)
        {
            if (expected.Count == 1)
            {
                paramObj["expected"] = expected[0];
            }
            else
            {
                var arr = new JsonArray();
                foreach (var item in expected)
                    arr.Add((JsonNode?)JsonValue.Create(item));
                paramObj["expected"] = arr;
            }
        }
        if (!string.IsNullOrWhiteSpace(orderBy))
            paramObj["order_by"] = orderBy;

        var root = new JsonObject
        {
            ["UtilsOCR"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["param"] = paramObj
                }
            }
        };
        return root.ToJsonString();
    }

    public static string BuildUtilsOcrClickTaskOverride(MaaRect roi, IReadOnlyList<string> expected, int timeoutMs = 8000)
    {
        var arr = new JsonArray();
        foreach (var item in expected)
            arr.Add((JsonNode?)JsonValue.Create(item));

        var root = new JsonObject
        {
            ["UtilsOCR"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["type"] = "OCR",
                    ["param"] = new JsonObject
                    {
                        ["expected"] = arr,
                        ["roi"] = ToRectArray(roi)
                    }
                },
                ["action"] = new JsonObject
                {
                    ["type"] = "Click"
                },
                ["timeout"] = timeoutMs
            }
        };
        return root.ToJsonString();
    }

    public static string BuildUtilsTemplateMatchOverride(string template, double threshold, MaaRect roi)
    {
        var root = new JsonObject
        {
            ["UtilsTemplateMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["param"] = new JsonObject
                    {
                        ["template"] = template,
                        ["threshold"] = threshold,
                        ["roi"] = ToRectArray(roi)
                    }
                }
            }
        };
        return root.ToJsonString();
    }

    public static string BuildUtilsClickOverride(MaaRect target)
    {
        var root = new JsonObject
        {
            ["UtilsClick"] = new JsonObject
            {
                ["action"] = new JsonObject
                {
                    ["param"] = new JsonObject
                    {
                        ["target"] = ToRectArray(target)
                    }
                }
            }
        };
        return root.ToJsonString();
    }

    public static string BuildUtilsSwipeOverride(
        MaaRect begin,
        MaaRect end,
        int? durationMs = null,
        int? endHoldMs = null,
        bool includeActionType = false,
        bool disablePreWaitFreezes = false)
    {
        var paramObj = new JsonObject
        {
            ["begin"] = ToRectArray(begin),
            ["end"] = ToRectArray(end)
        };
        if (durationMs.HasValue)
            paramObj["duration"] = durationMs.Value;
        if (endHoldMs.HasValue)
            paramObj["end_hold"] = endHoldMs.Value;

        var actionObj = new JsonObject
        {
            ["param"] = paramObj
        };
        if (includeActionType)
            actionObj["type"] = "Swipe";

        var swipeNode = new JsonObject
        {
            ["action"] = actionObj
        };
        if (disablePreWaitFreezes)
            swipeNode["pre_wait_freezes"] = 0;

        var root = new JsonObject
        {
            ["UtilsSwipe"] = swipeNode
        };
        return root.ToJsonString();
    }

    public static bool ClickBox(IMaaActionContext context, MaaRect box)
        => context.RunAction("UtilsClick", box, "", BuildUtilsClickOverride(box));

    public static string NormalizeLanguageCode(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "cn" or "zh" or "zh_cn" or "zh-cn" or "hans" => "cn",
            "tw" or "zh_tw" or "zh-tw" or "hk" or "zh_hk" or "hant" => "tw",
            "jp" or "ja" or "ja_jp" or "ja-jp" => "jp",
            "en" or "en_us" or "en-us" or "en_gb" => "en",
            _ => ""
        };
    }

    public static string ClassifyTextListLanguage(IReadOnlyList<string> texts, IReadOnlyList<string>? ignore = null)
    {
        var jp = 0;
        var cn = 0;
        var tw = 0;
        var en = 0;

        foreach (var raw in texts)
        {
            var text = (raw ?? "").Normalize(NormalizationForm.FormKC).Trim();
            if (string.IsNullOrEmpty(text))
                continue;
            var textSpan = text.AsSpan();
            if (MatchesQuantityTail(textSpan) && !HasLatinLetterIgnoringX(textSpan))
                continue;
            if (ignore is not null && IsIgnoredText(text, ignore))
                continue;

            if (HasJapaneseKana(textSpan))
            {
                jp++;
                continue;
            }

            if (HasCjkHan(textSpan))
            {
                var simpHits = 0;
                var tradHits = 0;
                foreach (var ch in text)
                {
                    if (SimplifiedOnlyChars.Contains(ch)) simpHits++;
                    else if (TraditionalOnlyChars.Contains(ch)) tradHits++;
                }

                if (tradHits > 0 && simpHits == 0)
                    tw++;
                else
                    cn++;
                continue;
            }

            if (HasLatinLetter(textSpan))
                en++;
        }

        if (jp == 0 && cn == 0 && tw == 0 && en == 0)
            return "";

        if (jp > 0 || cn > 0 || tw > 0)
        {
            // Tie-breaking matches Python dict insertion order: jp, cn, tw
            if (jp >= cn && jp >= tw) return "jp";
            if (cn >= tw) return "cn";
            return "tw";
        }

        return "en";
    }

    public static bool TryCaptureScreenOrCachedPooled(IMaaActionContext context, out PooledFrameLease lease)
    {
        if (context.TryCaptureScreenPooled(out lease))
            return true;
        return context.TryGetCachedImagePooled(out lease);
    }

    public static bool TryGetCachedOrCaptureScreenPooled(IMaaActionContext context, out PooledFrameLease lease)
    {
        if (context.TryGetCachedImagePooled(out lease))
            return true;
        return context.TryCaptureScreenPooled(out lease);
    }

    public static string DetectLanguage(
        IMaaActionContext context,
        MaaRect roi,
        NativeSessionStore sessions,
        IReadOnlyList<string>? ignore = null,
        IReadOnlyList<string>? compareList = null,
        int maxRetries = 10)
    {
        if (compareList is not null)
            return ClassifyTextListLanguage(compareList, ignore: null);

        var ocrTexts = new List<string>();
        for (var retry = 0; retry < maxRetries; retry++)
        {
            if (context.IsStopping)
                break;

            if (TryCaptureScreenOrCachedPooled(context, out var frameLease))
            {
                using (frameLease)
                {
                    var frame = frameLease.Frame;
                    if (frame is not null)
                    {
                        var res = context.RunRecognition("UtilsOCR", frame, BuildUtilsOcrOverride(roi, [""]));
                        if (res is not null)
                        {
                            ocrTexts.Clear();
                            var source = res.FilteredResults.Count > 0 ? res.FilteredResults : res.AllResults;
                            foreach (var item in source)
                            {
                                if (!string.IsNullOrWhiteSpace(item.Text))
                                    ocrTexts.Add(item.Text);
                            }
                            if (ocrTexts.Count > 0)
                                break;
                        }
                    }
                }
            }

            if (retry + 1 < maxRetries && !SleepProbe(context, retry))
                break;
        }

        var detected = ClassifyTextListLanguage(ocrTexts, ignore ?? DefaultIgnoreWords);
        if (string.IsNullOrEmpty(detected))
            return sessions.Read(context.SessionKey, s => NormalizeLanguageCode(s.CurrentLang));

        sessions.Update(context.SessionKey, s => s.CurrentLang = detected);
        return detected;
    }

    private static bool IsIgnoredText(string text, IReadOnlyList<string> ignore)
    {
        foreach (var word in ignore)
        {
            if (string.IsNullOrWhiteSpace(word))
                continue;
            if (text.Equals(word, StringComparison.OrdinalIgnoreCase) ||
                text.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static int? ParseStageApCost(string? text)
    {
        var norm = (text ?? "").Normalize(NormalizationForm.FormKC).Trim();
        if (string.IsNullOrEmpty(norm))
            return null;
        var span = norm.AsSpan();
        if (HasPlusDigits(span) || norm.Contains('/'))
            return null;

        if (TryParseCjkStageApCost(span, out var cjkVal))
            return cjkVal;
        if (TryParseEnStageApCost1(span, out var enVal1))
            return enVal1;
        if (TryParseEnStageApCost2(span, out var enVal2))
            return enVal2;
        return null;
    }

    private static bool IsRegexWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool MatchesQuantityTail(ReadOnlySpan<char> s)
    {
        var end = s.Length;
        if (end > 0 && s[end - 1] is 'x' or 'X' or '\u00d7')
            end--;
        while (end > 0 && char.IsWhiteSpace(s[end - 1]))
            end--;

        var fracEnd = end;
        var fracCursor = end;
        while (fracCursor > 0 && char.IsDigit(s[fracCursor - 1]))
            fracCursor--;
        if (fracCursor < fracEnd &&
            fracCursor > 1 &&
            s[fracCursor - 1] == '.' &&
            (char.IsDigit(s[fracCursor - 2]) || s[fracCursor - 2] == ','))
        {
            end = fracCursor - 1;
        }

        var count = 0;
        while (end > 0 && (char.IsDigit(s[end - 1]) || s[end - 1] == ','))
        {
            count++;
            end--;
        }
        return count > 0;
    }

    private static bool HasLatinLetterIgnoringX(ReadOnlySpan<char> s)
    {
        foreach (var c in s)
        {
            if (((c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z')) && c != 'x' && c != 'X')
                return true;
        }
        return false;
    }

    private static bool HasJapaneseKana(ReadOnlySpan<char> s)
    {
        foreach (var c in s)
        {
            if (c is >= '\u3040' and <= '\u30ff')
                return true;
        }
        return false;
    }

    private static bool HasCjkHan(ReadOnlySpan<char> s)
    {
        foreach (var c in s)
        {
            if (c is >= '\u3400' and <= '\u9fff')
                return true;
        }
        return false;
    }

    private static bool HasLatinLetter(ReadOnlySpan<char> s)
    {
        foreach (var c in s)
        {
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'))
                return true;
        }
        return false;
    }

    private static bool HasPlusDigits(ReadOnlySpan<char> s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '+')
                continue;
            var pos = i + 1;
            while (pos < s.Length && char.IsWhiteSpace(s[pos]))
                pos++;
            if (pos < s.Length && char.IsDigit(s[pos]))
                return true;
        }
        return false;
    }

    private static void SkipWhitespace(ReadOnlySpan<char> span, ref int pos)
    {
        while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            pos++;
    }

    private static bool TryParseStageCostDigits(ReadOnlySpan<char> span, ref int pos, out int value)
    {
        var start = pos;
        while (pos < span.Length && char.IsDigit(span[pos]))
            pos++;
        if (pos > start &&
            int.TryParse(span[start..pos], NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value is >= 1 and <= MaxPlausibleStageApCost)
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParseCjkStageApCost(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            foreach (var prefix in CjkStageApPrefixes)
            {
                if (i + prefix.Length > span.Length ||
                    !span.Slice(i, prefix.Length).Equals(prefix, StringComparison.Ordinal))
                {
                    continue;
                }
                var pos = i + prefix.Length;
                SkipWhitespace(span, ref pos);
                if (pos < span.Length && span[pos] is ':' or '：')
                    pos++;
                SkipWhitespace(span, ref pos);
                if (TryParseStageCostDigits(span, ref pos, out value))
                    return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryParseEnStageApCost1(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            foreach (var prefix in new[] { "stamina", "ap" })
            {
                if (i + prefix.Length > span.Length ||
                    !span.Slice(i, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var pos = i + prefix.Length;
                SkipWhitespace(span, ref pos);
                if (pos + 4 <= span.Length &&
                    span.Slice(pos, 4).Equals("cost", StringComparison.OrdinalIgnoreCase))
                {
                    pos += 4;
                    SkipWhitespace(span, ref pos);
                }
                if (pos >= span.Length || span[pos] is not (':' or '：'))
                    continue;
                pos++;
                SkipWhitespace(span, ref pos);
                var digitStart = pos;
                while (pos < span.Length && char.IsDigit(span[pos]))
                    pos++;
                if (pos > digitStart &&
                    (pos == span.Length || !IsRegexWordChar(span[pos])) &&
                    int.TryParse(span[digitStart..pos], NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
                    value is >= 1 and <= MaxPlausibleStageApCost)
                {
                    return true;
                }
            }
        }
        value = 0;
        return false;
    }

    private static bool TryParseEnStageApCost2(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i <= span.Length - 4; i++)
        {
            if (!span.Slice(i, 4).Equals("cost", StringComparison.OrdinalIgnoreCase))
                continue;
            var pos = i + 4;
            SkipWhitespace(span, ref pos);
            if (pos < span.Length && span[pos] is ':' or '：')
                pos++;
            SkipWhitespace(span, ref pos);
            var digitStart = pos;
            while (pos < span.Length && char.IsDigit(span[pos]))
                pos++;
            if (pos == digitStart)
                continue;
            if (!int.TryParse(span[digitStart..pos], NumberStyles.None, CultureInfo.InvariantCulture, out var candidate) ||
                candidate is < 1 or > MaxPlausibleStageApCost)
            {
                continue;
            }
            SkipWhitespace(span, ref pos);
            foreach (var suffix in new[] { "ap", "stamina" })
            {
                if (pos + suffix.Length <= span.Length &&
                    span.Slice(pos, suffix.Length).Equals(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    var end = pos + suffix.Length;
                    if (end == span.Length || !IsRegexWordChar(span[end]))
                    {
                        value = candidate;
                        return true;
                    }
                }
            }
        }
        value = 0;
        return false;
    }

    public static (string Mode, int Value) ResolveChallengeGoal(
        IMaaActionContext context,
        NativeSessionState session,
        string? rawParam = null)
    {
        var explicitGoal = ExtractGoalFromJson(rawParam, requireExplicitValue: true);
        if (explicitGoal.HasValue)
            return explicitGoal.Value;

        foreach (var nodeName in new[] { "Global.AutoCombat.Drink1", "Global.AutoCombat.PreDrink" })
        {
            var nodeJson = context.GetNodeDataJson(nodeName);
            if (string.IsNullOrWhiteSpace(nodeJson))
                continue;
            try
            {
                if (JsonNode.Parse(nodeJson) is JsonObject nodeObj &&
                    nodeObj["action"] is JsonObject actionObj &&
                    actionObj["param"] is JsonObject paramObj)
                {
                    var customParamNode = paramObj["custom_action_param"];
                    if (customParamNode is JsonObject cpObj)
                    {
                        var g = ExtractGoalFromObject(cpObj, requireExplicitValue: false);
                        if (g.HasValue) return g.Value;
                    }
                    else if (customParamNode is JsonValue cpVal && cpVal.GetValueKind() == JsonValueKind.String)
                    {
                        var g = ExtractGoalFromJson(cpVal.GetValue<string>(), requireExplicitValue: false);
                        if (g.HasValue) return g.Value;
                    }
                }
            }
            catch
            {
                // Ignore malformed node data.
            }
        }

        var sessMode = (session.ChallengeGoalMode ?? "").Trim().ToLowerInvariant();
        if (sessMode == CounterAction.GoalModeConsumeAp)
            return (CounterAction.GoalModeConsumeAp, Math.Max(0, session.ChallengeGoalValue));
        if (sessMode == CounterAction.GoalModeChallengeCount)
            return (CounterAction.GoalModeChallengeCount, Math.Max(0, session.ChallengeGoalValue));

        var fallbackExplicit = ExtractGoalFromJson(rawParam, requireExplicitValue: false);
        if (fallbackExplicit.HasValue)
            return fallbackExplicit.Value;

        return ("", 0);
    }

    public static bool SeedSessionApFromResources(
        NativeSessionState session,
        JsonObject? resources,
        DateTimeOffset nowUtc,
        double maxAgeSec = 1800.0)
    {
        if (session.RemainingAp.HasValue || resources is null)
            return false;
        if (resources["AP"] is not JsonObject apInfo)
            return false;

        var upper = ReadNonNegInt(apInfo["upper_limit"]);
        var val = TryReadNonNegInt(apInfo["value"], out var parsedVal) ? parsedVal : -1;
        if (upper <= 0 || val < 0)
            return false;

        if (apInfo["last_updated"] is not JsonValue luVal || !luVal.TryGetValue<double>(out var updatedTs) || updatedTs <= 0)
            return false;

        var nowUnix = nowUtc.ToUnixTimeMilliseconds() / 1000.0;
        if ((nowUnix - updatedTs) > maxAgeSec)
            return false;

        session.RemainingAp = val;
        session.ApUpperLimit = upper;
        return true;
    }

    private static (string Mode, int Value)? ExtractGoalFromJson(string? raw, bool requireExplicitValue)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            return JsonNode.Parse(raw) is JsonObject obj ? ExtractGoalFromObject(obj, requireExplicitValue) : null;
        }
        catch
        {
            return null;
        }
    }

    private static (string Mode, int Value)? ExtractGoalFromObject(JsonObject obj, bool requireExplicitValue)
    {
        var mode = ReadString(obj["challenge_goal_mode"]).ToLowerInvariant();
        if (mode == CounterAction.GoalModeConsumeAp)
        {
            var hasVal = obj.ContainsKey("challenge_goal_value") || obj.ContainsKey("target_ap");
            if (requireExplicitValue && !hasVal)
                return null;
            var rawVal = obj["challenge_goal_value"] ?? obj["target_ap"];
            return (CounterAction.GoalModeConsumeAp, ReadNonNegInt(rawVal));
        }
        if (mode == CounterAction.GoalModeChallengeCount)
        {
            if (requireExplicitValue && !obj.ContainsKey("challenge_goal_value"))
                return null;
            return (CounterAction.GoalModeChallengeCount, ReadNonNegInt(obj["challenge_goal_value"]));
        }
        if (obj.ContainsKey("target_ap"))
            return (CounterAction.GoalModeConsumeAp, ReadNonNegInt(obj["target_ap"]));
        return null;
    }

    private static string ReadString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>().Trim() : "";

    private static int ReadNonNegInt(JsonNode? node)
        => TryReadNonNegInt(node, out var v) ? v : 0;

    private static bool TryReadNonNegInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jv)
            return false;
        if (jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            return false;
        if (jv.TryGetValue<int>(out var i) && i >= 0) { value = i; return true; }
        if (jv.TryGetValue<double>(out var d) && d >= 0) { value = (int)d; return true; }
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), out var parsed) && parsed >= 0) { value = parsed; return true; }
        return false;
    }
}
