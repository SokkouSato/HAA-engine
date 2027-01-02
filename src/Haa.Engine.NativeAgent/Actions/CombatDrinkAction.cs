using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

public sealed record StaminaPotionInventoryEntry(
    string Item,
    bool Present,
    int RestoreAp,
    int Remaining,
    MaaRect? Box,
    string Text);

public sealed record MergedOcrRow(
    string Text,
    MaaRect? Box);

/// <summary>
/// Wave 3A native parity for Python CombatDrink (src/agent/custom/action/combat_drink.py).
/// Parses stamina/DP recovery dialogs (TinyOCR fast-path + row-merged UtilsOCR fallback),
/// computes ceil(MaxAp / 2) half-potion recovery, strictly enforces BudgetV1Document caps
/// (hard Transient Stone refusal, MaxSpentAp, MaxRuns, MaxMini/Half/FullPotions), and
/// transactionally updates drink_times and remaining_ap via NativeSessionStore.Update.
/// </summary>
public sealed partial class CombatDrinkAction : IMaaCustomAction, IMaaCustomHandlerDependencyProvider
{
    public const string HandlerName = "CombatDrink";
    public string Name => HandlerName;

    public const string RestoredApKey = "RestoredAP";
    public const string ItemMini = "Mini";
    public const string ItemHalf = "Half";
    public const string ItemAll = "All";
    public const string ItemRanpoil = "Ranpoil";

    public const double RowMergeYTolerance = 30.0;
    public const int StaminaTinyBatchWidth = 480;
    public const float StaminaTinyMinConf = 0.70f;
    public const int MaxPlausibleStageApCost = 200;

    public static readonly IReadOnlyList<string> ApPriority = [ItemMini, ItemHalf, ItemAll];

    public static readonly MaaRect DialogOcrRoi = new(260, 130, 820, 490);
    public static readonly MaaRect QuestApCostRoi = new(600, 260, 560, 420);
    public static readonly MaaRect LangDetectRoi = new(0, 0, 1070, 595);
    public static readonly MaaRect PopupBackRoi = new(0, 0, 175, 133);
    public static readonly MaaRect ConfirmDialogRoi = new(282, 348, 716, 354);
    public static readonly MaaRect RecoveryTemplateRoi = new(282, 125, 789, 465);
    public static readonly MaaRect DpPromptRoi = new(328, 172, 622, 84);
    public static readonly MaaRect LoadingRoi = new(9, 572, 522, 148);
    public static readonly MaaRect BattleMenuRoi = new(0, 0, 640, 66);
    public static readonly MaaRect SupportDefaultRoi = new(110, 93, 799, 72);

    public static readonly MaaRect[] QuestApTinyRowRois =
    [
        new(760, 335, 260, 50),
        new(760, 466, 260, 50),
        new(760, 598, 260, 50)
    ];

    public static readonly MaaRect[] StaminaTinyRowRois =
    [
        new(470, 236, 440, 38),
        new(470, 324, 440, 38),
        new(470, 412, 440, 38),
        new(470, 500, 440, 38)
    ];

    public static readonly MaaHandlerDependencyMetadata HandlerDependencies = new(
        RunTaskTargets: ["Global.GoBackToHomePage"]);

    public MaaHandlerDependencyMetadata Dependencies => HandlerDependencies;

    private static readonly Dictionary<string, (string Confirm, string Back)> ConfirmBackMarkers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["jp"] = ("OK", "戻る"),
            ["cn"] = ("确定", "返回"),
            ["tw"] = ("OK", "返回"),
            ["en"] = ("OK", "Back")
        };

    private static readonly Dictionary<string, string> DrinkTemplates = new(StringComparer.Ordinal)
    {
        [ItemAll] = "fight/recovery/apRecoveryAll.png",
        [ItemHalf] = "fight/recovery/apRecoveryHalf.png",
        [ItemMini] = "fight/recovery/apRecoveryMini.png"
    };

    private static readonly Dictionary<string, int> DefaultRestoreAp = new(StringComparer.Ordinal)
    {
        [ItemMini] = 10,
        [ItemHalf] = 36,
        [ItemAll] = 72
    };

    private static readonly Dictionary<string, string> ItemDisplayNames = new(StringComparer.Ordinal)
    {
        [ItemMini] = "微体力",
        [ItemHalf] = "半体力",
        [ItemAll] = "全体力",
        [ItemRanpoil] = "灯油(DP)"
    };

    private static readonly string[] StoneMarkers =
    [
        "转光石", "轉光石", "転光石", "transient stone", "transientstone"
    ];

    private static readonly string[] MiniMarkers =
    [
        "微体力", "微體力", "小体力", "小體力", "スタミナミニ", "ミニ", "minor", "mini"
    ];

    private static readonly string[] HalfMarkers =
    [
        "半体力", "半體力", "中体力", "中體力", "スタミナハーフ", "ハーフ", "major", "half"
    ];

    private static readonly string[] AllMarkers =
    [
        "全体力", "全體力", "大体力", "大體力", "全回復", "フル",
        "スタミナドリンク", "stamina drink", "stamina potion", "full"
    ];

    private static readonly string[] RestoreLabelPrefixes =
    [
        "体力", "體力", "スタミナ", "stamina", "ap"
    ];

    private static readonly string[] RemainingCjkPrefixes =
    [
        "剩余", "剩餘", "残り", "残", "余"
    ];

    private readonly NativeSessionStore _sessions;
    private readonly Func<ITinyOcrEngine?>? _tinyOcrProvider;
    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Action<string>? _log;

    public CombatDrinkAction(
        NativeSessionStore sessions,
        ITinyOcrEngine? tinyOcr = null,
        NativeTimeoutGuard? timeoutGuard = null,
        Func<DateTimeOffset>? clock = null,
        Action<string>? log = null,
        Func<ITinyOcrEngine?>? tinyOcrProvider = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _tinyOcrProvider = tinyOcrProvider ?? (tinyOcr is not null ? () => tinyOcr : null);
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard(clock);
        _log = log;
    }

    /// <summary>
    /// Exact half-potion restore math matching Housamo &amp; Haa.Engine.Planner: ceil(MaxAp / 2).
    /// </summary>
    public static int ComputeHalfPotionRestoreAp(int maxAp)
        => maxAp <= 0 ? DefaultRestoreAp[ItemHalf] : Math.Max(1, (maxAp + 1) / 2);

    public static bool IsStoneRowText(string? text)
    {
        var norm = (text ?? "").Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(norm))
            return false;

        foreach (var marker in StoneMarkers)
        {
            if (norm.Contains(marker, StringComparison.Ordinal))
                return true;
        }
        return ContainsWordIgnoreCase(norm.AsSpan(), "stone");
    }

    public static string? ClassifyPotionRow(string? text)
    {
        var norm = (text ?? "").Normalize(NormalizationForm.FormKC).Trim();
        if (string.IsNullOrEmpty(norm))
            return null;

        var low = norm.ToLowerInvariant();
        if (IsStoneRowText(low))
            return null;

        foreach (var m in MiniMarkers)
        {
            if (low.Contains(m, StringComparison.Ordinal))
                return ItemMini;
        }
        foreach (var m in HalfMarkers)
        {
            if (low.Contains(m, StringComparison.Ordinal))
                return ItemHalf;
        }
        foreach (var m in AllMarkers)
        {
            if (low.Contains(m, StringComparison.Ordinal))
                return ItemAll;
        }
        return null;
    }

    public static int? ParseRestoreAp(string? text)
    {
        var norm = (text ?? "").Normalize(NormalizationForm.FormKC);
        var span = norm.AsSpan();
        if (TryMatchPlusNumber(span, out var val) && val > 0)
            return val;
        if (TryMatchPrefixedRestore(span, out val) && val > 0)
            return val;
        if (TryMatchRecoverWord(span, out val) && val > 0)
            return val;
        return null;
    }

    public static int? ParseRemainingCount(string? text)
    {
        var norm = (text ?? "").Normalize(NormalizationForm.FormKC);
        var span = norm.AsSpan();
        if (TryMatchCjkRemaining(span, out var val))
            return Math.Max(0, val);
        if (TryMatchEnRemainingSuffix(span, out val))
            return Math.Max(0, val);
        if (TryMatchEnRemainingPrefix(span, out val))
            return Math.Max(0, val);
        if (TryMatchParenRemaining(span, out val))
            return Math.Max(0, val);
        return null;
    }

    private static bool IsRegexWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool ContainsWordIgnoreCase(ReadOnlySpan<char> text, ReadOnlySpan<char> word)
    {
        var offset = 0;
        while (offset <= text.Length - word.Length)
        {
            var rel = text[offset..].IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (rel < 0)
                return false;
            var idx = offset + rel;
            var end = idx + word.Length;
            var leftOk = idx == 0 || !IsRegexWordChar(text[idx - 1]);
            var rightOk = end == text.Length || !IsRegexWordChar(text[end]);
            if (leftOk && rightOk)
                return true;
            offset = idx + 1;
        }
        return false;
    }

    private static bool TryParseDigits(ReadOnlySpan<char> span, ref int pos, out int value)
    {
        var start = pos;
        while (pos < span.Length && char.IsDigit(span[pos]))
            pos++;
        if (pos == start)
        {
            value = 0;
            return false;
        }
        return int.TryParse(span[start..pos], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static void SkipWhitespace(ReadOnlySpan<char> span, ref int pos)
    {
        while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            pos++;
    }

    private static bool TryMatchPlusNumber(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] != '+')
                continue;
            var pos = i + 1;
            SkipWhitespace(span, ref pos);
            if (TryParseDigits(span, ref pos, out value))
                return true;
        }
        value = 0;
        return false;
    }

    private static bool TryMatchPrefixedRestore(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            foreach (var prefix in RestoreLabelPrefixes)
            {
                if (i + prefix.Length > span.Length ||
                    !span.Slice(i, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var pos = i + prefix.Length;
                SkipWhitespace(span, ref pos);
                if (pos < span.Length && span[pos] is 'を' or ':' or '：')
                    pos++;
                SkipWhitespace(span, ref pos);
                if (pos < span.Length && span[pos] == '+')
                    pos++;
                SkipWhitespace(span, ref pos);
                if (TryParseDigits(span, ref pos, out value))
                    return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryMatchRecoverWord(ReadOnlySpan<char> span, out int value)
    {
        const string word = "recover";
        for (var i = 0; i <= span.Length - word.Length; i++)
        {
            if ((i > 0 && IsRegexWordChar(span[i - 1])) ||
                !span.Slice(i, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var pos = i + word.Length;
            SkipWhitespace(span, ref pos);
            if (pos < span.Length && span[pos] == '+')
                pos++;
            SkipWhitespace(span, ref pos);
            if (TryParseDigits(span, ref pos, out value))
                return true;
        }
        value = 0;
        return false;
    }

    private static bool TryMatchCjkRemaining(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            foreach (var prefix in RemainingCjkPrefixes)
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
                if (TryParseDigits(span, ref pos, out value))
                    return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryMatchEnRemainingSuffix(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (!char.IsDigit(span[i]))
                continue;
            var pos = i;
            if (!TryParseDigits(span, ref pos, out var candidate))
                continue;
            var afterDigits = pos;
            SkipWhitespace(span, ref pos);
            foreach (var word in new[] { "left", "remaining" })
            {
                if (pos + word.Length <= span.Length &&
                    span.Slice(pos, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase))
                {
                    var end = pos + word.Length;
                    if (end == span.Length || !IsRegexWordChar(span[end]))
                    {
                        value = candidate;
                        return true;
                    }
                }
            }
            i = afterDigits - 1;
        }
        value = 0;
        return false;
    }

    private static bool TryMatchEnRemainingPrefix(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (i > 0 && IsRegexWordChar(span[i - 1]))
                continue;
            foreach (var word in new[] { "left", "remaining" })
            {
                if (i + word.Length > span.Length ||
                    !span.Slice(i, word.Length).Equals(word, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var pos = i + word.Length;
                SkipWhitespace(span, ref pos);
                if (pos < span.Length && span[pos] is ':' or '：')
                    pos++;
                SkipWhitespace(span, ref pos);
                if (TryParseDigits(span, ref pos, out value))
                    return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryMatchParenRemaining(ReadOnlySpan<char> span, out int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] != '(')
                continue;
            var pos = i + 1;
            SkipWhitespace(span, ref pos);
            if (pos < span.Length && span[pos] is 'x' or 'X' or '\u00d7')
                pos++;
            SkipWhitespace(span, ref pos);
            if (!TryParseDigits(span, ref pos, out var candidate))
                continue;
            SkipWhitespace(span, ref pos);
            if (pos < span.Length && span[pos] is '个' or '個' or '本')
                pos++;
            SkipWhitespace(span, ref pos);
            if (pos < span.Length && span[pos] == ')')
            {
                value = candidate;
                return true;
            }
        }
        value = 0;
        return false;
    }

    public static List<MergedOcrRow> GroupOcrRows(IReadOnlyList<MaaOcrItem>? results)
    {
        var entries = new List<(double YCenter, int XLeft, string Text, MaaRect Box)>();
        var unboxed = new List<MergedOcrRow>();

        if (results is not null)
        {
            foreach (var item in results)
            {
                var text = (item.Text ?? "").Trim();
                if (string.IsNullOrEmpty(text))
                    continue;
                if (!Wave2ActionHelpers.IsPositiveRect(item.Box))
                {
                    unboxed.Add(new MergedOcrRow(text, null));
                }
                else
                {
                    var yCenter = item.Box.Y + item.Box.Height / 2.0;
                    entries.Add((yCenter, item.Box.X, text, item.Box));
                }
            }
        }

        entries.Sort((a, b) =>
        {
            var cmp = a.YCenter.CompareTo(b.YCenter);
            return cmp != 0 ? cmp : a.XLeft.CompareTo(b.XLeft);
        });

        var clusters = new List<(double YCenter, List<(int XLeft, string Text, MaaRect Box)> Items)>();
        foreach (var entry in entries)
        {
            var placed = false;
            for (var i = 0; i < clusters.Count; i++)
            {
                if (Math.Abs(entry.YCenter - clusters[i].YCenter) <= RowMergeYTolerance)
                {
                    clusters[i].Items.Add((entry.XLeft, entry.Text, entry.Box));
                    var n = clusters[i].Items.Count;
                    var updatedCenter = (clusters[i].YCenter * (n - 1) + entry.YCenter) / n;
                    clusters[i] = (updatedCenter, clusters[i].Items);
                    placed = true;
                    break;
                }
            }
            if (!placed)
                clusters.Add((entry.YCenter, [(entry.XLeft, entry.Text, entry.Box)]));
        }

        clusters.Sort((a, b) => a.YCenter.CompareTo(b.YCenter));

        var rows = new List<MergedOcrRow>(clusters.Count + unboxed.Count);
        foreach (var cluster in clusters)
        {
            cluster.Items.Sort((a, b) => a.XLeft.CompareTo(b.XLeft));
            var minX = int.MaxValue;
            var minY = int.MaxValue;
            var maxX = int.MinValue;
            var maxY = int.MinValue;
            var parts = new List<string>(cluster.Items.Count);
            foreach (var it in cluster.Items)
            {
                parts.Add(it.Text);
                if (it.Box.X < minX) minX = it.Box.X;
                if (it.Box.Y < minY) minY = it.Box.Y;
                var right = it.Box.X + it.Box.Width;
                var bottom = it.Box.Y + it.Box.Height;
                if (right > maxX) maxX = right;
                if (bottom > maxY) maxY = bottom;
            }
            rows.Add(new MergedOcrRow(
                JoinRowTexts(parts),
                new MaaRect(minX, minY, maxX - minX, maxY - minY)));
        }

        rows.AddRange(unboxed);
        return rows;
    }

    public static Dictionary<string, StaminaPotionInventoryEntry> ParseStaminaDialog(
        IReadOnlyList<MaaOcrItem>? ocrResults,
        int? knownMaxAp = null)
    {
        var parsed = new Dictionary<string, StaminaPotionInventoryEntry>(StringComparer.Ordinal);
        foreach (var row in GroupOcrRows(ocrResults))
        {
            var item = ClassifyPotionRow(row.Text);
            if (item is null)
                continue;
            var restoreAp = ParseRestoreAp(row.Text) ?? 0;
            var remaining = ParseRemainingCount(row.Text) ?? 0;
            parsed[item] = new StaminaPotionInventoryEntry(
                item,
                Present: true,
                RestoreAp: restoreAp,
                Remaining: remaining,
                Box: row.Box,
                Text: row.Text);
        }

        var allAp = parsed.TryGetValue(ItemAll, out var allEntry) && allEntry.RestoreAp > 0
            ? allEntry.RestoreAp
            : (knownMaxAp is > 0 ? knownMaxAp.Value : 0);
        var halfAp = parsed.TryGetValue(ItemHalf, out var halfEntry) && halfEntry.RestoreAp > 0
            ? halfEntry.RestoreAp
            : 0;

        var fallbackMini = DefaultRestoreAp[ItemMini];
        var fallbackHalf = allAp > 0 ? ComputeHalfPotionRestoreAp(allAp) : DefaultRestoreAp[ItemHalf];
        var fallbackAll = allAp > 0 ? allAp : (halfAp > 0 ? halfAp * 2 : DefaultRestoreAp[ItemAll]);

        var fallbackMap = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [ItemMini] = fallbackMini,
            [ItemHalf] = fallbackHalf,
            [ItemAll] = fallbackAll
        };

        var inventory = new Dictionary<string, StaminaPotionInventoryEntry>(StringComparer.Ordinal);
        foreach (var item in ApPriority)
        {
            if (parsed.TryGetValue(item, out var entry))
            {
                var resolvedRestore = entry.RestoreAp > 0 ? entry.RestoreAp : fallbackMap[item];
                inventory[item] = entry with { RestoreAp = resolvedRestore };
            }
            else
            {
                inventory[item] = new StaminaPotionInventoryEntry(
                    item,
                    Present: false,
                    RestoreAp: fallbackMap[item],
                    Remaining: 0,
                    Box: null,
                    Text: "");
            }
        }

        return inventory;
    }

    public static Dictionary<string, StaminaPotionInventoryEntry>? TryScanStaminaDialogTiny(
        MaaBgrFrame? frame,
        string lang,
        ITinyOcrEngine? engine,
        int? knownMaxAp = null,
        float minConf = StaminaTinyMinConf)
    {
        if (frame is null || !frame.IsStandard720pBgr || engine is null || !engine.IsAvailable)
            return null;

        var multi = engine as IHaaTextOcrEngine;
        var isMulti = multi is { IsMultiHead: true };
        if (!isMulti && !string.Equals(lang, "cn", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var crops = new TinyOcrCrop[StaminaTinyRowRois.Length];
            for (var i = 0; i < StaminaTinyRowRois.Length; i++)
                crops[i] = TinyOcrBridge.SliceFrameRoi(frame, StaminaTinyRowRois[i]);

            IReadOnlyList<TinyOcrItemResult> batchResults;
            if (isMulti)
            {
                var reads = multi!.ReadBatchBgr(crops, HaaTextOcrBridge.MapLanguage(lang), HaaTextMode.Wide);
                var converted = new TinyOcrItemResult[reads.Count];
                for (var i = 0; i < reads.Count; i++)
                    converted[i] = reads[i].Accepted ? new TinyOcrItemResult(reads[i].Text, reads[i].Confidence) : new TinyOcrItemResult("", 0f);
                batchResults = converted;
            }
            else
            {
                batchResults = engine.RecognizeBatchBgr(crops, targetWidth: StaminaTinyBatchWidth, digitOnly: false);
            }

            if (batchResults.Count != StaminaTinyRowRois.Length)
                return null;

            var synthetic = new List<MaaOcrItem>(StaminaTinyRowRois.Length);
            var seenPotions = new HashSet<string>(StringComparer.Ordinal);
            var sawStone = false;

            for (var i = 0; i < StaminaTinyRowRois.Length; i++)
            {
                var res = batchResults[i];
                var cleaned = (res.Text ?? "").Trim();
                if (string.IsNullOrEmpty(cleaned) || res.Confidence < minConf)
                    return null;

                if (IsStoneRowText(cleaned))
                {
                    sawStone = true;
                }
                else
                {
                    var kind = ClassifyPotionRow(cleaned);
                    if (kind is null || !seenPotions.Add(kind))
                        return null;
                    if (ParseRestoreAp(cleaned) is null || ParseRemainingCount(cleaned) is null)
                        return null;
                }

                synthetic.Add(new MaaOcrItem(cleaned, StaminaTinyRowRois[i], res.Confidence));
            }

            if (!sawStone || seenPotions.Count != ApPriority.Count)
                return null;

            var inventory = ParseStaminaDialog(synthetic, knownMaxAp);
            foreach (var k in ApPriority)
            {
                if (!inventory[k].Present)
                    return null;
            }

            if (!(inventory[ItemAll].RestoreAp >= inventory[ItemHalf].RestoreAp &&
                  inventory[ItemHalf].RestoreAp >= inventory[ItemMini].RestoreAp &&
                  inventory[ItemMini].RestoreAp > 0))
            {
                return null;
            }

            return inventory;
        }
        catch
        {
            return null;
        }
    }

    public static int? TryDetectStageApCostTiny(
        MaaBgrFrame? frame,
        string lang,
        ITinyOcrEngine? engine,
        float minConf = StaminaTinyMinConf)
    {
        if (frame is null || !frame.IsStandard720pBgr || engine is null || !engine.IsAvailable)
            return null;

        var multi = engine as IHaaTextOcrEngine;
        var isMulti = multi is { IsMultiHead: true };
        if (!isMulti && !string.Equals(lang, "cn", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var crops = new TinyOcrCrop[QuestApTinyRowRois.Length];
            for (var i = 0; i < QuestApTinyRowRois.Length; i++)
                crops[i] = TinyOcrBridge.SliceFrameRoi(frame, QuestApTinyRowRois[i]);

            int? lastCost = null;
            if (isMulti)
            {
                var reads = multi!.ReadBatchBgr(crops, HaaTextOcrBridge.MapLanguage(lang), HaaTextMode.Wide);
                foreach (var r in reads)
                {
                    var cleaned = (r.Text ?? "").Trim();
                    if (!r.Accepted || string.IsNullOrEmpty(cleaned) || r.Confidence < minConf)
                        continue;
                    var cost = Wave2ActionHelpers.ParseStageApCost(cleaned);
                    if (cost.HasValue)
                        lastCost = cost.Value;
                }
            }
            else
            {
                var results = engine.RecognizeBatchBgr(crops, targetWidth: 256, digitOnly: false);
                foreach (var r in results)
                {
                    var cleaned = (r.Text ?? "").Trim();
                    if (string.IsNullOrEmpty(cleaned) || r.Confidence < minConf)
                        continue;
                    var cost = Wave2ActionHelpers.ParseStageApCost(cleaned);
                    if (cost.HasValue)
                        lastCost = cost.Value;
                }
            }
            return lastCost;
        }
        catch
        {
            return null;
        }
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

        var succeeded = RunImpl(context, param, out var timedOut);
        if (succeeded || timedOut)
            _timeoutGuard.StopMonitoring(param.NodeName);
        return succeeded;
    }

    private bool RunImpl(IMaaActionContext context, MaaActionParam param, out bool timedOut)
    {
        timedOut = false;

        var budget = _sessions.GetBudget(context.SessionKey);
        if (budget is not null && budget.AllowPremium)
        {
            _log?.Invoke("[CombatDrink] budget.v1 allow_premium=true is permanently forbidden; refusing recovery.");
            return false;
        }

        var paramObj = ParseActionParamObject(param.CustomActionParam);
        var isPreDrink = string.Equals(param.NodeName, "Global.AutoCombat.PreDrink", StringComparison.Ordinal);

        var lang = _sessions.Read(context.SessionKey, s => Wave2ActionHelpers.NormalizeLanguageCode(s.CurrentLang));
        if (!ConfirmBackMarkers.ContainsKey(lang))
            lang = Wave2ActionHelpers.DetectLanguage(context, LangDetectRoi, _sessions);

        if (!ConfirmBackMarkers.TryGetValue(lang, out var markers))
        {
            _log?.Invoke("[CombatDrink] unable to determine stamina recovery dialog language.");
            return false;
        }

        // -1) Dungeon automatic Ranpoil (DP) contract (takes priority over AP goal modes)
        if (paramObj.ContainsKey("auto_use_ranpoil"))
            return RunAutoRanpoil(context, param.NodeName, paramObj, markers, isPreDrink, budget, out timedOut);

        // 0) Dual challenge goal modes (consume_ap / challenge_count)
        var goalMode = ReadString(paramObj["challenge_goal_mode"]).ToLowerInvariant();
        if (goalMode == CounterAction.GoalModeChallengeCount)
        {
            var targetCount = ReadNonNegInt(paramObj["challenge_goal_value"]);
            int? optionalTargetAp = HasMeaningfulParamValue(paramObj["target_ap"])
                ? ReadNonNegInt(paramObj["target_ap"])
                : null;
            _sessions.Update(context.SessionKey, s =>
            {
                s.ChallengeGoalMode = CounterAction.GoalModeChallengeCount;
                s.ChallengeGoalValue = targetCount;
            });
            return RunChallengeCount(context, param.NodeName, targetCount, optionalTargetAp, paramObj, markers, isPreDrink, lang, budget, out timedOut);
        }

        if (goalMode == CounterAction.GoalModeConsumeAp)
        {
            var rawGoal = paramObj["challenge_goal_value"];
            if (rawGoal is null || (rawGoal is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(jv.GetValue<string>())))
                rawGoal = paramObj["target_ap"];
            var targetAp = ReadNonNegInt(rawGoal);
            _sessions.Update(context.SessionKey, s =>
            {
                s.ChallengeGoalMode = CounterAction.GoalModeConsumeAp;
                s.ChallengeGoalValue = targetAp;
            });
            var stageCost = ResolveStageApCost(context, paramObj, lang);
            return RunTargetAp(context, param.NodeName, targetAp, markers, isPreDrink, lang, stageCost, budget, out timedOut);
        }

        // 1) Legacy target_ap key backward compatibility
        if (paramObj.ContainsKey("target_ap"))
        {
            var targetAp = ReadNonNegInt(paramObj["target_ap"]);
            _sessions.Update(context.SessionKey, s =>
            {
                s.ChallengeGoalMode = CounterAction.GoalModeConsumeAp;
                s.ChallengeGoalValue = targetAp;
            });
            var stageCost = ResolveStageApCost(context, paramObj, lang);
            return RunTargetAp(context, param.NodeName, targetAp, markers, isPreDrink, lang, stageCost, budget, out timedOut);
        }

        // 2) Legacy Dungeon Ranpoil (DP) limit mode
        if (paramObj.ContainsKey(ItemRanpoil))
        {
            var dpLimit = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [ItemRanpoil] = ReadNonNegInt(paramObj[ItemRanpoil])
            };
            if (!context.IsStopping)
            {
                var usedBefore = GetDrinkCount(context, ItemRanpoil);
                if (Drink(context, param.NodeName, ItemRanpoil, dpLimit, markers, targetBox: null, restoreAp: null, budget: budget, out timedOut))
                    return true;
                if (timedOut || GetDrinkCount(context, ItemRanpoil) > usedBefore)
                    return false;
            }
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        // 3) Legacy per-potion count limits (Mini / Half / All)
        var legacyLimits = new Dictionary<string, int>(StringComparer.Ordinal);
        var hasAnyLegacy = false;
        foreach (var item in ApPriority)
        {
            var lim = ReadNonNegInt(paramObj[item]);
            legacyLimits[item] = lim;
            if (lim > 0) hasAnyLegacy = true;
        }

        if (hasAnyLegacy)
        {
            if (IsBudgetApOrRunsExhausted(context, budget, stageApCost: _sessions.Read(context.SessionKey, s => Math.Max(0, s.StageApCost))))
            {
                ClosePopup(context, markers, isPreDrink);
                return false;
            }

            var priority = ReadPriorityList(paramObj["priority"]);
            foreach (var item in priority)
            {
                if (!DrinkTemplates.ContainsKey(item))
                    continue;
                if (context.IsStopping)
                    return false;
                if (_timeoutGuard.CheckTimeout(param.NodeName))
                {
                    timedOut = true;
                    return false;
                }
                if (!IsPotionAllowedByBudget(context, item, budget))
                    continue;

                var usedBefore = GetDrinkCount(context, item);
                var fallbackRestore = ResolveFallbackRestoreAp(context, item);
                if (Drink(context, param.NodeName, item, legacyLimits, markers, targetBox: null, restoreAp: fallbackRestore, budget: budget, out timedOut))
                    return true;
                if (timedOut || GetDrinkCount(context, item) > usedBefore)
                    return false;
            }
        }

        return RunTargetAp(context, param.NodeName, 0, markers, isPreDrink, lang, stageApCost: 0, budget: budget, out timedOut);
    }

    private bool RunTargetAp(
        IMaaActionContext context,
        string nodeName,
        int targetAp,
        (string Confirm, string Back) markers,
        bool isPreDrink,
        string lang,
        int stageApCost,
        BudgetV1Document? budget,
        out bool timedOut)
    {
        timedOut = false;

        var snapshot = _sessions.GetSnapshot(context.SessionKey);
        var restored = GetRestoredAp(snapshot);
        var consumed = Math.Max(0, snapshot.ConsumedAp);
        var sessionConsumed = GetEffectiveSessionConsumedAp(snapshot);
        var sessionCompleted = GetEffectiveSessionCompletedRuns(snapshot);

        var effectiveTargetAp = targetAp;
        if (budget?.MaxSpentAp is int maxSpent)
        {
            if (maxSpent <= 0 || sessionConsumed >= maxSpent)
            {
                _log?.Invoke($"[CombatDrink] budget max_spent_ap reached ({sessionConsumed}/{maxSpent}); refusing to drink.");
                ClosePopup(context, markers, isPreDrink);
                return false;
            }
            if (stageApCost <= 0)
            {
                _log?.Invoke($"[CombatDrink] hard budget max_spent_ap={maxSpent} active with unknown stage_ap_cost (0); failing closed.");
                ClosePopup(context, markers, isPreDrink);
                return false;
            }
            if (sessionConsumed + stageApCost > maxSpent)
            {
                _log?.Invoke($"[CombatDrink] budget max_spent_ap cap ({sessionConsumed}+{stageApCost}>{maxSpent}); refusing to drink.");
                ClosePopup(context, markers, isPreDrink);
                return false;
            }
            var remainingCap = maxSpent - sessionConsumed;
            effectiveTargetAp = effectiveTargetAp > 0 ? Math.Min(effectiveTargetAp, consumed + remainingCap) : 0;
        }

        if (effectiveTargetAp <= 0)
        {
            _log?.Invoke("[CombatDrink] target AP is 0; refusing to drink stamina potions.");
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        if (budget?.MaxRuns is int maxRuns && (maxRuns <= 0 || sessionCompleted >= maxRuns))
        {
            _log?.Invoke($"[CombatDrink] budget max_runs reached ({sessionCompleted}/{maxRuns}); refusing to drink.");
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        if (stageApCost > 0)
        {
            if (CounterAction.ShouldStopConsumeAp(effectiveTargetAp, consumed, stageApCost))
            {
                _log?.Invoke($"[CombatDrink] consume_ap budget stop (consumed={consumed}/{effectiveTargetAp}, stage_cost={stageApCost}).");
                ClosePopup(context, markers, isPreDrink);
                return false;
            }
        }
        else
        {
            var progress = Math.Max(restored, consumed);
            if (effectiveTargetAp - progress <= 0)
            {
                _log?.Invoke($"[CombatDrink] target AP already satisfied ({progress}/{effectiveTargetAp}); stopping.");
                ClosePopup(context, markers, isPreDrink);
                return false;
            }
        }

        if (context.IsStopping)
            return false;
        if (_timeoutGuard.CheckTimeout(nodeName))
        {
            timedOut = true;
            return false;
        }

        var inventory = ScanStaminaDialog(context, lang, snapshot.ApUpperLimit > 0 ? snapshot.ApUpperLimit : null);
        var totalAvailableAp =
            inventory[ItemMini].Remaining * inventory[ItemMini].RestoreAp +
            inventory[ItemHalf].Remaining * inventory[ItemHalf].RestoreAp +
            inventory[ItemAll].Remaining * inventory[ItemAll].RestoreAp;

        if (totalAvailableAp <= 0)
        {
            _log?.Invoke($"[CombatDrink] all stamina potions exhausted (restored {restored}/{effectiveTargetAp}).");
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        foreach (var item in ApPriority)
        {
            if (context.IsStopping)
                return false;
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return false;
            }

            var entry = inventory[item];
            if (entry.Remaining <= 0)
                continue;
            if (!IsPotionAllowedByBudget(context, item, budget))
            {
                _log?.Invoke($"[CombatDrink] {ItemDisplayNames[item]} capped by budget.v1 policy; skipping.");
                continue;
            }

            var usedBefore = GetDrinkCount(context, item);
            if (Drink(context, nodeName, item, drinkLimit: null, markers, entry.Box, entry.RestoreAp, budget, out timedOut))
            {
                var newRestored = _sessions.Read(context.SessionKey, GetRestoredAp);
                _log?.Invoke($"[CombatDrink] used 1 {ItemDisplayNames[item]} (+{entry.RestoreAp} AP, restored={newRestored}/{effectiveTargetAp}).");
                return true;
            }
            if (timedOut || GetDrinkCount(context, item) > usedBefore)
                return false;
        }

        _log?.Invoke($"[CombatDrink] unable to consume any permitted stamina potion (restored={restored}/{effectiveTargetAp}).");
        ClosePopup(context, markers, isPreDrink);
        return false;
    }

    private bool RunChallengeCount(
        IMaaActionContext context,
        string nodeName,
        int targetCount,
        int? optionalTargetAp,
        JsonObject paramObj,
        (string Confirm, string Back) markers,
        bool isPreDrink,
        string lang,
        BudgetV1Document? budget,
        out bool timedOut)
    {
        timedOut = false;

        var snapshot = _sessions.GetSnapshot(context.SessionKey);
        var completed = GetCompletedRuns(snapshot);
        var sessionCompleted = GetEffectiveSessionCompletedRuns(snapshot);
        var effectiveTargetCount = targetCount;

        if (effectiveTargetCount <= 0 || completed >= effectiveTargetCount)
        {
            _log?.Invoke($"[CombatDrink] challenge_count target reached ({completed}/{effectiveTargetCount}); stopping.");
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        if (budget?.MaxRuns is int maxRuns && (maxRuns <= 0 || sessionCompleted >= maxRuns))
        {
            _log?.Invoke($"[CombatDrink] budget max_runs reached ({sessionCompleted}/{maxRuns}); refusing to drink.");
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        var stageApCost = Math.Max(0, snapshot.StageApCost);
        if (stageApCost <= 0)
        {
            var explicitCost = ReadNonNegInt(paramObj["stage_ap_cost"]);
            if (explicitCost is >= 1 and <= MaxPlausibleStageApCost)
                stageApCost = explicitCost;
        }

        if (optionalTargetAp is int targetAp)
        {
            var effectiveConsumed = GetEffectiveSessionConsumedAp(snapshot);
            if (stageApCost <= 0 || CounterAction.ShouldStopConsumeAp(targetAp, effectiveConsumed, stageApCost))
            {
                _log?.Invoke($"[CombatDrink] challenge_count target_ap cap reached or unknown stage_ap_cost (consumed={effectiveConsumed}/{targetAp}, stage_cost={stageApCost}); refusing to drink.");
                ClosePopup(context, markers, isPreDrink);
                return false;
            }
        }

        if (IsBudgetApOrRunsExhausted(context, budget, stageApCost))
        {
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        if (context.IsStopping)
            return false;
        if (_timeoutGuard.CheckTimeout(nodeName))
        {
            timedOut = true;
            return false;
        }

        var inventory = ScanStaminaDialog(context, lang, snapshot.ApUpperLimit > 0 ? snapshot.ApUpperLimit : null);
        var totalAvailableAp =
            inventory[ItemMini].Remaining * inventory[ItemMini].RestoreAp +
            inventory[ItemHalf].Remaining * inventory[ItemHalf].RestoreAp +
            inventory[ItemAll].Remaining * inventory[ItemAll].RestoreAp;

        if (totalAvailableAp <= 0)
        {
            _log?.Invoke($"[CombatDrink] all stamina potions exhausted ({completed}/{effectiveTargetCount} runs).");
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        foreach (var item in ApPriority)
        {
            if (context.IsStopping)
                return false;
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return false;
            }

            var entry = inventory[item];
            if (entry.Remaining <= 0)
                continue;
            if (!IsPotionAllowedByBudget(context, item, budget))
            {
                _log?.Invoke($"[CombatDrink] {ItemDisplayNames[item]} capped by budget.v1 policy; skipping.");
                continue;
            }

            var usedBefore = GetDrinkCount(context, item);
            if (Drink(context, nodeName, item, drinkLimit: null, markers, entry.Box, entry.RestoreAp, budget, out timedOut))
            {
                _log?.Invoke($"[CombatDrink] challenge_count ({completed}/{effectiveTargetCount}) used 1 {ItemDisplayNames[item]} (+{entry.RestoreAp} AP).");
                return true;
            }
            if (timedOut || GetDrinkCount(context, item) > usedBefore)
                return false;
        }

        ClosePopup(context, markers, isPreDrink);
        return false;
    }

    private bool RunAutoRanpoil(
        IMaaActionContext context,
        string nodeName,
        JsonObject paramObj,
        (string Confirm, string Back) markers,
        bool isPreDrink,
        BudgetV1Document? budget,
        out bool timedOut)
    {
        timedOut = false;
        var autoUse = ReadBool(paramObj["auto_use_ranpoil"], defaultValue: false);

        var goalMode = ReadString(paramObj["challenge_goal_mode"]).ToLowerInvariant();
        if (goalMode == CounterAction.GoalModeChallengeCount)
        {
            var targetCount = ReadNonNegInt(paramObj["challenge_goal_value"]);
            var completed = _sessions.Read(context.SessionKey, GetCompletedRuns);
            if (targetCount <= 0 || completed >= targetCount)
            {
                ClosePopup(context, markers, isPreDrink);
                return false;
            }
        }

        if (budget?.MaxRuns is int maxRuns)
        {
            var sessionCompleted = _sessions.Read(context.SessionKey, GetEffectiveSessionCompletedRuns);
            if (maxRuns <= 0 || sessionCompleted >= maxRuns)
            {
                ClosePopup(context, markers, isPreDrink);
                return false;
            }
        }

        if (!autoUse)
        {
            ClosePopup(context, markers, isPreDrink);
            return false;
        }

        if (context.IsStopping)
            return false;

        var usedBefore = GetDrinkCount(context, ItemRanpoil);
        if (Drink(context, nodeName, ItemRanpoil, drinkLimit: null, markers, targetBox: null, restoreAp: null, budget: budget, out timedOut))
            return true;

        if (!timedOut && GetDrinkCount(context, ItemRanpoil) == usedBefore)
            ClosePopup(context, markers, isPreDrink);
        return false;
    }

    private bool Drink(
        IMaaActionContext context,
        string nodeName,
        string item,
        Dictionary<string, int>? drinkLimit,
        (string Confirm, string Back) markers,
        MaaRect? targetBox,
        int? restoreAp,
        BudgetV1Document? budget,
        out bool timedOut)
    {
        timedOut = false;

        if (budget is not null && budget.AllowPremium)
            return false;

        if (item != ItemRanpoil && !IsPotionAllowedByBudget(context, item, budget))
            return false;

        if (drinkLimit is not null)
        {
            var limitVal = drinkLimit.TryGetValue(item, out var lim) && lim > 0 ? lim : 0;
            if (limitVal <= GetDrinkCount(context, item))
                return false;
        }

        MaaRect clickBox;
        if (targetBox.HasValue && Wave2ActionHelpers.IsPositiveRect(targetBox.Value))
        {
            clickBox = targetBox.Value;
        }
        else
        {
            if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
                return false;

            using (imageLease)
            {
                var image = imageLease.Frame;
                if (image is null)
                    return false;

                MaaRecognitionDetail? itemIn;
                if (item == ItemRanpoil)
                {
                    itemIn = RunOcr(context, image, DpPromptRoi, ["DP"]);
                    if (itemIn is not null && Wave2ActionHelpers.GetBestResult(itemIn) is not null && IsRanpoilEmptyOcr(itemIn))
                    {
                        _log?.Invoke("[CombatDrink] Ranpoil (DP) inventory is 0; refusing.");
                        return false;
                    }
                }
                else
                {
                    if (!DrinkTemplates.TryGetValue(item, out var tpl))
                        return false;
                    itemIn = context.RunRecognition(
                        "UtilsTemplateMatch",
                        image,
                        BuildTemplateMatchWithOrderOverride(tpl, 0.8, RecoveryTemplateRoi, "Score"));
                }

                var best = Wave2ActionHelpers.GetBestResult(itemIn);
                if (best is null || !Wave2ActionHelpers.IsPositiveRect(best.Box))
                    return false;
                clickBox = best.Box;
            }
        }

        if (!Wave2ActionHelpers.ClickBox(context, clickBox))
            return false;

        // For Ranpoil (DP), the initial click can consume the item immediately; debit count now.
        if (item == ItemRanpoil)
            RecordUse(context, item, restoreAp: null);

        var transitionHits = 0;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (context.IsStopping)
                return false;
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return false;
            }

            if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
                return false;

            MaaOcrItem? bestConfirm;
            var dpTransitioned = false;
            using (imageLease)
            {
                var image = imageLease.Frame;
                if (image is null)
                    return false;

                var confirm = RunOcr(context, image, ConfirmDialogRoi, [markers.Confirm]);
                bestConfirm = Wave2ActionHelpers.GetBestResult(confirm);
                if ((bestConfirm is null ||
                     !Wave2ActionHelpers.IsPositiveRect(bestConfirm.Box) ||
                     !string.Equals(bestConfirm.Text, markers.Confirm, StringComparison.Ordinal)) &&
                    item == ItemRanpoil)
                {
                    dpTransitioned = IsDpTransitionSeen(context, image);
                }
            }

            if (bestConfirm is not null &&
                Wave2ActionHelpers.IsPositiveRect(bestConfirm.Box) &&
                string.Equals(bestConfirm.Text, markers.Confirm, StringComparison.Ordinal))
            {
                if (!Wave2ActionHelpers.ClickBox(context, bestConfirm.Box))
                    return false;

                if (item != ItemRanpoil)
                    RecordUse(context, item, restoreAp);

                var ack = context.RunTask(
                    "UtilsOCR",
                    Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(ConfirmDialogRoi, [markers.Confirm], timeoutMs: 8000));
                if (!ack)
                {
                    _log?.Invoke($"[CombatDrink] {ItemDisplayNames.GetValueOrDefault(item, item)} recovery acknowledgment failed.");
                    return false;
                }

                return true;
            }

            if (item == ItemRanpoil)
            {
                transitionHits = dpTransitioned ? transitionHits + 1 : 0;
                if (transitionHits >= 2)
                    return true;
            }

            if (!Wave2ActionHelpers.SleepProbe(context, attempt))
                return false;
        }

        return false;
    }

    private Dictionary<string, StaminaPotionInventoryEntry> ScanStaminaDialog(
        IMaaActionContext context,
        string lang,
        int? knownMaxAp)
    {
        if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
            return ParseStaminaDialog([], knownMaxAp);

        using (imageLease)
        {
            var image = imageLease.Frame;
            if (image is null)
                return ParseStaminaDialog([], knownMaxAp);

            if (string.Equals(lang, "cn", StringComparison.OrdinalIgnoreCase) && image.IsStandard720pBgr)
            {
                var tiny = TryScanStaminaDialogTiny(image, lang, _tinyOcrProvider?.Invoke(), knownMaxAp);
                if (tiny is not null)
                    return tiny;
            }

            var ocrRes = RunOcr(context, image, DialogOcrRoi, [""]);
            var results = ocrRes is null
                ? []
                : (ocrRes.FilteredResults.Count > 0 ? ocrRes.FilteredResults : ocrRes.AllResults);
            return ParseStaminaDialog(results, knownMaxAp);
        }
    }

    private int ResolveStageApCost(IMaaActionContext context, JsonObject paramObj, string lang)
    {
        var explicitCost = ReadNonNegInt(paramObj["stage_ap_cost"]);
        if (explicitCost is >= 1 and <= MaxPlausibleStageApCost)
        {
            _sessions.Update(context.SessionKey, s => s.StageApCost = explicitCost);
            return explicitCost;
        }

        var cached = _sessions.Read(context.SessionKey, s => Math.Max(0, s.StageApCost));
        if (cached is >= 1 and <= MaxPlausibleStageApCost)
            return cached;

        if (!context.TryGetCachedImagePooled(out var frameLease))
            return 0;

        using (frameLease)
        {
            var frame = frameLease.Frame;
            if (frame is null)
                return 0;

            if (string.Equals(lang, "cn", StringComparison.OrdinalIgnoreCase) && frame.IsStandard720pBgr)
            {
                var tinyCost = TryDetectStageApCostTiny(frame, lang, _tinyOcrProvider?.Invoke());
                if (tinyCost.HasValue)
                {
                    _sessions.Update(context.SessionKey, s => s.StageApCost = tinyCost.Value);
                    return tinyCost.Value;
                }
            }

            if (!context.IsStopping && ReadBool(paramObj["probe_stage_ap_ocr"], defaultValue: false))
            {
                var ocrRes = RunOcr(context, frame, QuestApCostRoi, [""]);
                var items = ocrRes is null
                    ? []
                    : (ocrRes.FilteredResults.Count > 0 ? ocrRes.FilteredResults : ocrRes.AllResults);
                int? lastCost = null;
                foreach (var row in GroupOcrRows(items))
                {
                    var c = Wave2ActionHelpers.ParseStageApCost(row.Text);
                    if (c.HasValue)
                        lastCost = c.Value;
                }
                if (lastCost.HasValue)
                {
                    _sessions.Update(context.SessionKey, s => s.StageApCost = lastCost.Value);
                    return lastCost.Value;
                }
            }
        }

        return 0;
    }

    private bool IsDpTransitionSeen(IMaaActionContext context, MaaBgrFrame image)
    {
        var prompt = RunOcr(context, image, DpPromptRoi, ["DP"]);
        if (prompt is null || Wave2ActionHelpers.GetBestResult(prompt) is not null)
            return false;

        var loading = RunOcr(context, image, LoadingRoi, ["LOADING"]);
        if (Wave2ActionHelpers.GetBestResult(loading) is not null)
            return true;

        var battle = RunOcr(context, image, BattleMenuRoi, ["MENU"]);
        if (Wave2ActionHelpers.GetBestResult(battle) is not null)
            return true;

        var support = context.RunRecognition(
            "UtilsTemplateMatch",
            image,
            Wave2ActionHelpers.BuildUtilsTemplateMatchOverride("fight/support/support_default.png", 0.7, SupportDefaultRoi));
        return Wave2ActionHelpers.GetBestResult(support) is not null;
    }

    private static void ClosePopup(IMaaActionContext context, (string Confirm, string Back) markers, bool isPreDrink)
    {
        context.RunTask(
            "UtilsOCR",
            Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(PopupBackRoi, [markers.Back], timeoutMs: 8000));

        if (isPreDrink && !context.IsStopping)
        {
            try
            {
                context.RunTask("Global.GoBackToHomePage");
            }
            catch
            {
                // Ignore cleanup failure when exiting pre-drink dialog.
            }
        }
    }

    private bool IsPotionAllowedByBudget(IMaaActionContext context, string item, BudgetV1Document? budget)
    {
        if (budget is null)
            return true;
        if (budget.AllowPremium)
            return false;

        var used = GetSessionDrinkCount(context, item);
        return item switch
        {
            ItemMini => used < Math.Max(0, budget.MaxMiniPotions),
            ItemHalf => used < Math.Max(0, budget.MaxHalfPotions),
            ItemAll => used < Math.Max(0, budget.MaxFullPotions),
            _ => true
        };
    }

    private bool IsBudgetApOrRunsExhausted(IMaaActionContext context, BudgetV1Document? budget, int stageApCost)
    {
        if (budget is null)
            return false;
        if (budget.AllowPremium)
            return true;

        var snap = _sessions.GetSnapshot(context.SessionKey);
        var sessionCompleted = GetEffectiveSessionCompletedRuns(snap);
        var sessionConsumed = GetEffectiveSessionConsumedAp(snap);

        if (budget.MaxRuns is int maxRuns && (maxRuns <= 0 || sessionCompleted >= maxRuns))
            return true;

        if (budget.MaxSpentAp is int maxSpent)
        {
            if (maxSpent <= 0 || sessionConsumed >= maxSpent)
                return true;
            // Fail closed under hard AP cap when stage AP cost is unknown.
            if (stageApCost <= 0)
                return true;
            if (sessionConsumed + stageApCost > maxSpent)
                return true;
        }

        return false;
    }

    private int ResolveFallbackRestoreAp(IMaaActionContext context, string item)
    {
        var upper = _sessions.Read(context.SessionKey, s => Math.Max(0, s.ApUpperLimit));
        return item switch
        {
            ItemMini => DefaultRestoreAp[ItemMini],
            ItemHalf => upper > 0 ? ComputeHalfPotionRestoreAp(upper) : DefaultRestoreAp[ItemHalf],
            ItemAll => upper > 0 ? upper : DefaultRestoreAp[ItemAll],
            _ => 0
        };
    }

    private int GetDrinkCount(IMaaActionContext context, string item)
        => _sessions.Read(context.SessionKey, s => s.DrinkTimes.TryGetValue(item, out var v) && v > 0 ? v : 0);

    private int GetSessionDrinkCount(IMaaActionContext context, string item)
        => _sessions.Read(context.SessionKey, s =>
        {
            var taskVal = s.DrinkTimes.TryGetValue(item, out var tv) && tv > 0 ? tv : 0;
            var sessionVal = s.SessionDrinkTimes.TryGetValue(item, out var sv) && sv > 0 ? sv : 0;
            return Math.Max(sessionVal, taskVal);
        });

    private void RecordUse(IMaaActionContext context, string item, int? restoreAp)
    {
        _sessions.Update(context.SessionKey, s =>
        {
            s.DrinkTimes[item] = s.DrinkTimes.TryGetValue(item, out var cur) && cur > 0 ? cur + 1 : 1;
            s.SessionDrinkTimes[item] = s.SessionDrinkTimes.TryGetValue(item, out var scur) && scur > 0 ? scur + 1 : 1;
            if (restoreAp is > 0)
            {
                var prevRestored = s.DrinkTimes.TryGetValue(RestoredApKey, out var r) && r > 0 ? r : 0;
                s.DrinkTimes[RestoredApKey] = prevRestored + restoreAp.Value;
                var prevSessionRestored = s.SessionDrinkTimes.TryGetValue(RestoredApKey, out var sr) && sr > 0 ? sr : 0;
                s.SessionDrinkTimes[RestoredApKey] = prevSessionRestored + restoreAp.Value;
                if (s.RemainingAp.HasValue)
                    s.RemainingAp = Math.Max(0, s.RemainingAp.Value) + restoreAp.Value;
            }
        });
    }

    private static int GetRestoredAp(NativeSessionState s)
        => s.DrinkTimes.TryGetValue(RestoredApKey, out var v) && v > 0 ? v : 0;

    private static int GetCompletedRuns(NativeSessionState s)
        => Math.Max(Math.Max(0, s.CompletedRuns), Math.Max(0, s.Counter - 1));

    private static int GetEffectiveSessionCompletedRuns(NativeSessionState s)
        => Math.Max(Math.Max(0, s.SessionCompletedRuns), GetCompletedRuns(s));

    private static int GetEffectiveSessionConsumedAp(NativeSessionState s)
        => Math.Max(0, Math.Max(s.SessionConsumedAp, s.ConsumedAp));

    private static bool IsRanpoilEmptyOcr(MaaRecognitionDetail ocrRes)
    {
        var best = Wave2ActionHelpers.GetBestResult(ocrRes);
        if (best is not null && !string.IsNullOrWhiteSpace(best.Text) && ParseRemainingCount(best.Text) == 0)
            return true;

        foreach (var item in ocrRes.AllResults)
        {
            if (!string.IsNullOrWhiteSpace(item.Text) && ParseRemainingCount(item.Text) == 0)
                return true;
        }
        return false;
    }

    private static MaaRecognitionDetail? RunOcr(IMaaActionContext context, MaaBgrFrame image, MaaRect roi, IReadOnlyList<string> expected)
        => context.RunRecognition("UtilsOCR", image, Wave2ActionHelpers.BuildUtilsOcrOverride(roi, expected));

    private static string BuildTemplateMatchWithOrderOverride(string template, double threshold, MaaRect roi, string orderBy)
    {
        var root = new JsonObject
        {
            ["UtilsTemplateMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["param"] = new JsonObject
                    {
                        ["roi"] = Wave2ActionHelpers.ToRectArray(roi),
                        ["template"] = template,
                        ["threshold"] = threshold,
                        ["order_by"] = orderBy
                    }
                }
            }
        };
        return root.ToJsonString();
    }

    private static string JoinRowTexts(IReadOnlyList<string> parts)
    {
        var sb = new StringBuilder();
        foreach (var raw in parts)
        {
            var piece = (raw ?? "").Trim();
            if (string.IsNullOrEmpty(piece))
                continue;
            if (sb.Length > 0 && IsAsciiAlnum(sb[^1]) && IsAsciiAlnum(piece[0]))
                sb.Append(' ');
            sb.Append(piece);
        }
        return sb.ToString();
    }

    private static bool IsAsciiAlnum(char c)
        => (c is >= '0' and <= '9') || (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z');

    private static JsonObject ParseActionParamObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new JsonObject();
        try
        {
            return JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static IReadOnlyList<string> ReadPriorityList(JsonNode? node)
    {
        if (node is JsonArray arr && arr.Count > 0)
        {
            var list = new List<string>(arr.Count);
            foreach (var el in arr)
            {
                if (el is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
                {
                    var s = jv.GetValue<string>().Trim();
                    if (!string.IsNullOrEmpty(s))
                        list.Add(s);
                }
            }
            if (list.Count > 0)
                return list;
        }
        return ApPriority;
    }

    private static bool HasMeaningfulParamValue(JsonNode? node)
    {
        if (node is null)
            return false;
        if (node is JsonValue jv)
        {
            if (jv.GetValueKind() == JsonValueKind.Null)
                return false;
            if (jv.GetValueKind() == JsonValueKind.String)
                return !string.IsNullOrWhiteSpace(jv.GetValue<string>());
        }
        return true;
    }

    private static string ReadString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>().Trim() : "";

    private static int ReadNonNegInt(JsonNode? node)
    {
        if (node is not JsonValue jv)
            return 0;
        if (jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            return 0;
        if (jv.TryGetValue<int>(out var i))
            return i >= 0 ? i : 0;
        if (jv.TryGetValue<double>(out var d))
            return d >= 0 ? (int)d : 0;
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), out var parsed))
            return parsed >= 0 ? parsed : 0;
        return 0;
    }

    private static bool ReadBool(JsonNode? node, bool defaultValue)
    {
        if (node is not JsonValue jv)
            return defaultValue;
        var kind = jv.GetValueKind();
        if (kind == JsonValueKind.True) return true;
        if (kind == JsonValueKind.False) return false;
        if (jv.TryGetValue<double>(out var d)) return d != 0.0;
        if (jv.TryGetValue<string>(out var s))
        {
            var low = s.Trim().ToLowerInvariant();
            if (low is "true" or "1" or "yes" or "on") return true;
            if (low is "false" or "0" or "no" or "off" or "") return false;
        }
        return defaultValue;
    }
}
