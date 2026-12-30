using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 2A native parity for Python QuestSelect (src/agent/custom/action/quest_select.py).
/// Handles bracket/variant alias expansion, smart scroll-to-top, folder expand & difficulty matching,
/// row AP cost extraction, session AP seeding, and consume_ap budget.v1 pre/post entry guards.
/// </summary>
public sealed class QuestSelectAction : IMaaCustomAction
{
    public const string HandlerName = "QuestSelect";
    public string Name => HandlerName;

    public static readonly MaaRect QuestRoi = new(494, 3, 779, 671);

    private static readonly (string Left, string Right)[] TextVariantPairs =
    [
        ("（", "("),
        ("）", ")"),
        ("试", "試"),
        ("炼", "煉"),
        ("击", "擊"),
        ("斩", "斬"),
        ("横", "橫"),
        ("无", "無")
    ];

    private static bool TryParseNumericDifficultyShorthand(ReadOnlySpan<char> s, out string digits)
    {
        digits = "";
        if (s.Length < 2 || s[0] is not ('n' or 'N'))
            return false;
        var rest = s[1..].TrimStart();
        if (rest.IsEmpty)
            return false;
        foreach (var ch in rest)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }
        digits = rest.ToString();
        return true;
    }

    private readonly NativeSessionStore _sessions;
    private readonly AtomicStateStore _stateStore;
    private readonly Func<ITinyOcrEngine?>? _tinyOcrProvider;
    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action<string>? _log;

    public QuestSelectAction(
        NativeSessionStore sessions,
        AtomicStateStore stateStore,
        ITinyOcrEngine? tinyOcr = null,
        NativeTimeoutGuard? timeoutGuard = null,
        Func<DateTimeOffset>? clock = null,
        Action<string>? log = null,
        Func<ITinyOcrEngine?>? tinyOcrProvider = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _tinyOcrProvider = tinyOcrProvider ?? (tinyOcr is not null ? () => tinyOcr : null);
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _log = log;
    }

    public static List<string> ExpandTextVariants(string text)
    {
        var variants = new List<string> { text };
        foreach (var (left, right) in TextVariantPairs)
        {
            var expanded = new List<string>();
            foreach (var val in variants)
            {
                foreach (var candidate in new[] { val, val.Replace(left, right, StringComparison.Ordinal), val.Replace(right, left, StringComparison.Ordinal) })
                {
                    if (!expanded.Contains(candidate, StringComparer.Ordinal))
                        expanded.Add(candidate);
                }
            }
            variants = expanded;
        }
        return variants;
    }

    public static List<string> NormalizeBrackets(IEnumerable<string> items)
    {
        var result = new List<string>();
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item))
                continue;
            foreach (var variant in ExpandTextVariants(item))
            {
                if (!result.Contains(variant, StringComparer.Ordinal))
                    result.Add(variant);
            }
        }
        return result;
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

        var succeeded = RunImpl(context, param);
        if (succeeded)
            _timeoutGuard.StopMonitoring(param.NodeName);
        return succeeded;
    }

    private bool RunImpl(IMaaActionContext context, MaaActionParam param)
    {
        if (!ConsumeApBudgetAllowsEnter(context))
            return false;

        JsonObject? parsedObj = null;
        if (!string.IsNullOrWhiteSpace(param.CustomActionParam))
        {
            try
            {
                parsedObj = JsonNode.Parse(param.CustomActionParam) as JsonObject;
            }
            catch
            {
                return false;
            }
        }
        if (parsedObj is null)
            return false;

        var folderName = NormalizeBrackets(ReadStringOrList(parsedObj["name"]));
        var rawDiffInputs = ReadStringOrList(parsedObj["difficulty"]);

        if (rawDiffInputs.Count == 1)
        {
            var single = rawDiffInputs[0].Trim();
            if (TryParseNumericDifficultyShorthand(single, out var n))
            {
                rawDiffInputs = [$"（{n}）", $"({n})", single];
            }
            else if (single is "初" or "中" or "上")
            {
                rawDiffInputs = [single + "級"];
            }
        }

        var difficultyCandidates = NormalizeBrackets(rawDiffInputs);
        var tileMode = difficultyCandidates.Count == 0;

        if (folderName.Count == 0 && difficultyCandidates.Count == 0)
        {
            _log?.Invoke("[QuestSelect] empty name and difficulty; refusing blind swipe");
            return false;
        }

        var earlyHit = ScrollToTopSmart(context, param.NodeName, folderName, difficultyCandidates, tileMode, out var timedOut);
        if (timedOut)
            return false;
        if (earlyHit is not null)
        {
            if (tileMode)
            {
                var best = Wave2ActionHelpers.GetBestResult(earlyHit);
                if (best is not null)
                    return SelectMatchedQuest(context, folderName, best, best.Text, earlyHit);
            }
            else
            {
                var matchedEarly = FindMatchingResult(earlyHit, difficultyCandidates);
                if (matchedEarly.HasValue)
                    return SelectMatchedQuest(context, folderName, matchedEarly.Value.Item, matchedEarly.Value.MatchedText, earlyHit);
            }
        }

        var i = 0;
        string? prevEmptySnapshot = null;
        var emptyStallCount = 0;
        var lastLen = 0;

        while (i < 30 && !tileMode)
        {
            if (context.IsStopping)
                return false;
            if (_timeoutGuard.CheckTimeout(param.NodeName))
            {
                _timeoutGuard.StopMonitoring(param.NodeName);
                return false;
            }

            var getQuest = RecognizeQuests(context, folderName);
            var results = getQuest?.FilteredResults ?? [];

            if (results.Count > 0)
            {
                prevEmptySnapshot = null;
                emptyStallCount = 0;

                var matched = FindMatchingResult(getQuest!, difficultyCandidates);
                if (matched.HasValue)
                    return SelectMatchedQuest(context, folderName, matched.Value.Item, matched.Value.MatchedText, getQuest!);

                if (results.Count == 1 && results[0].Box.X <= 700)
                {
                    var header = results[0];
                    MaaOcrItem? resultToExpand = header;

                    if (header.Box.Y >= 450)
                    {
                        SwipeList(context, new MaaRect(933, 603, 24, 18), new MaaRect(927, 460, 30, 24), endHoldMs: null);
                        var probedQuest = RecognizeQuests(context, folderName);
                        var probedResults = probedQuest?.FilteredResults ?? [];
                        if (probedResults.Count > 0)
                        {
                            var probedMatch = FindMatchingResult(probedQuest!, difficultyCandidates);
                            if (probedMatch.HasValue)
                                return SelectMatchedQuest(context, folderName, probedMatch.Value.Item, probedMatch.Value.MatchedText, probedQuest!);

                            if (!(probedResults.Count == 1 && probedResults[0].Box.X <= 700))
                            {
                                resultToExpand = null;
                            }
                            else
                            {
                                resultToExpand = probedResults[0];
                            }
                        }
                        else
                        {
                            resultToExpand = null;
                        }
                    }

                    if (resultToExpand is not null)
                    {
                        Wave2ActionHelpers.ClickBox(context, resultToExpand.Box);
                        i++;
                        continue;
                    }
                }
                else if (results.Count == 1)
                {
                    SwipeList(context, new MaaRect(927, 460, 30, 24), new MaaRect(933, 603, 24, 18), endHoldMs: null);
                    var afterQuest = RecognizeQuests(context, folderName);
                    var afterResults = afterQuest?.FilteredResults ?? [];
                    if (afterResults.Count == 1)
                    {
                        foreach (var r in afterResults)
                            Wave2ActionHelpers.ClickBox(context, r.Box);
                    }
                }
                else
                {
                    lastLen = results.Count;
                    SwipeList(context, new MaaRect(933, 603, 24, 18), new MaaRect(927, 460, 30, 24), endHoldMs: null);
                    var upQuest = RecognizeQuests(context, folderName);
                    if (upQuest is not null)
                    {
                        var swipeMatch = FindMatchingResult(upQuest, difficultyCandidates);
                        if (swipeMatch.HasValue)
                            return SelectMatchedQuest(context, folderName, swipeMatch.Value.Item, swipeMatch.Value.MatchedText, upQuest);

                        var upResults = upQuest.FilteredResults;
                        if (lastLen > upResults.Count)
                        {
                            SwipeList(context, new MaaRect(840, 47, 40, 23), new MaaRect(832, 327, 59, 35), endHoldMs: null);
                            i++;
                            continue;
                        }
                    }
                }

                SwipeList(context, new MaaRect(839, 551, 37, 25), new MaaRect(816, 120, 37, 26), endHoldMs: null);
            }
            else
            {
                var emptySnapshot = SnapshotTexts(getQuest);
                if (!string.IsNullOrEmpty(emptySnapshot) && string.Equals(emptySnapshot, prevEmptySnapshot, StringComparison.Ordinal))
                {
                    emptyStallCount++;
                    if (emptyStallCount >= 2)
                        return false;
                }
                else
                {
                    emptyStallCount = 0;
                }
                prevEmptySnapshot = emptySnapshot;
                SwipeList(context, new MaaRect(832, 327, 59, 35), new MaaRect(840, 47, 40, 23), endHoldMs: null);
            }

            i++;
        }

        while (i < 30 && tileMode)
        {
            if (context.IsStopping)
                return false;
            if (_timeoutGuard.CheckTimeout(param.NodeName))
            {
                _timeoutGuard.StopMonitoring(param.NodeName);
                return false;
            }

            var getQuest = RecognizeQuests(context, folderName);
            var best = Wave2ActionHelpers.GetBestResult(getQuest);
            if (best is not null)
                return SelectMatchedQuest(context, folderName, best, best.Text, getQuest!);

            SwipeList(context, new MaaRect(796, 611, 20, 20), new MaaRect(796, 66, 20, 20), endHoldMs: null);
            i++;
        }

        return false;
    }

    private MaaRecognitionDetail? ScrollToTopSmart(
        IMaaActionContext context,
        string nodeName,
        IReadOnlyList<string> folderName,
        IReadOnlyList<string> difficultyCandidates,
        bool tileMode,
        out bool timedOut)
    {
        timedOut = false;
        var maxTopSwipes = tileMode ? 3 : 5;
        string? prevSnapshot = null;

        for (var idx = 0; idx < maxTopSwipes; idx++)
        {
            if (context.IsStopping)
                return null;
            if (_timeoutGuard.CheckTimeout(nodeName))
            {
                _timeoutGuard.StopMonitoring(nodeName);
                timedOut = true;
                return null;
            }

            var probe = RecognizeQuests(context, folderName);
            if (tileMode)
            {
                if (Wave2ActionHelpers.GetBestResult(probe) is not null)
                    return probe;
            }
            else if (probe is not null && FindMatchingResult(probe, difficultyCandidates).HasValue)
            {
                return probe;
            }

            var snapshot = SnapshotTexts(probe);
            if (idx > 0 && !string.IsNullOrEmpty(snapshot) && string.Equals(snapshot, prevSnapshot, StringComparison.Ordinal))
                break;
            prevSnapshot = snapshot;

            SwipeList(context, new MaaRect(816, 120, 37, 26), new MaaRect(839, 551, 37, 25), endHoldMs: 0);
        }

        return null;
    }

    private bool ConsumeApBudgetAllowsEnter(IMaaActionContext context)
    {
        var session = _sessions.GetSnapshot(context.SessionKey);
        var (goalMode, targetAp) = Wave2ActionHelpers.ResolveChallengeGoal(context, session);
        if (!string.Equals(goalMode, CounterAction.GoalModeConsumeAp, StringComparison.OrdinalIgnoreCase))
            return true;

        var consumed = Math.Max(0, session.ConsumedAp);
        var stageCost = Math.Max(0, session.StageApCost);
        if (CounterAction.ShouldStopConsumeAp(targetAp, consumed, stageCost))
        {
            _log?.Invoke($"[QuestSelect] consume_ap budget blocks entry (consumed={consumed}, cost={stageCost}, target={targetAp})");
            return false;
        }

        return true;
    }

    private bool SelectMatchedQuest(
        IMaaActionContext context,
        IReadOnlyList<string> folderName,
        MaaOcrItem item,
        string matchedText,
        MaaRecognitionDetail ocrRes)
    {
        RecordQuestContext(context, folderName, matchedText, item.Box, ocrRes);
        if (!ConsumeApBudgetAllowsEnter(context))
            return false;
        Wave2ActionHelpers.ClickBox(context, item.Box);
        return true;
    }

    private void RecordQuestContext(
        IMaaActionContext context,
        IReadOnlyList<string> folderName,
        string selectedText,
        MaaRect selectedBox,
        MaaRecognitionDetail ocrRes)
    {
        var folderDesc = string.Join(" ", folderName);
        var questName = $"{folderDesc} {selectedText}".Trim();

        var lang = _sessions.Read(context.SessionKey, s => Wave2ActionHelpers.NormalizeLanguageCode(s.CurrentLang));
        if (string.IsNullOrEmpty(lang))
            lang = "cn";

        var cost = ExtractRowApCost(context, ocrRes, selectedBox, lang);

        JsonObject? resources = null;
        try
        {
            resources = _stateStore.ReadAppStateObject("resources");
        }
        catch
        {
            // Keep session state consistent even if state.json is absent or temporarily unreadable.
        }

        _sessions.Update(context.SessionKey, session =>
        {
            session.CurrentQuestName = questName;
            session.StageApCost = cost;
            if (resources is not null)
                Wave2ActionHelpers.SeedSessionApFromResources(session, resources, _clock());
        });
    }

    private int ExtractRowApCost(
        IMaaActionContext context,
        MaaRecognitionDetail? ocrRes,
        MaaRect selectedBox,
        string lang)
    {
        var hasBox = Wave2ActionHelpers.IsPositiveRect(selectedBox);
        var boxY = hasBox ? selectedBox.Y : (int?)null;
        var boxH = hasBox ? selectedBox.Height : 40;

        var items = ocrRes is null
            ? []
            : (ocrRes.AllResults.Count > 0 ? ocrRes.AllResults : ocrRes.FilteredResults);

        int? bestCost = null;
        double? bestDist = null;
        foreach (var item in items)
        {
            var cost = Wave2ActionHelpers.ParseStageApCost(item.Text);
            if (!cost.HasValue)
                continue;
            if (!boxY.HasValue || !Wave2ActionHelpers.IsPositiveRect(item.Box))
                return cost.Value;

            var iyCenter = item.Box.Y + item.Box.Height / 2.0;
            if (iyCenter >= (boxY.Value - 15) && iyCenter <= (boxY.Value + boxH + 70))
            {
                var dist = Math.Abs(iyCenter - (boxY.Value + boxH / 2.0));
                if (!bestDist.HasValue || dist < bestDist.Value)
                {
                    bestDist = dist;
                    bestCost = cost.Value;
                }
            }
        }
        if (bestCost.HasValue)
            return bestCost.Value;

        if (!boxY.HasValue)
            return 0;

        if (!context.TryGetCachedImagePooled(out var frameLease))
            return 0;

        using (frameLease)
        {
            var frame = frameLease.Frame;
            if (frame is null || !frame.IsStandard720pBgr)
                return 0;

            var rowY = Math.Max(0, boxY.Value - 10);
            var rowH = Math.Min(720 - rowY, Math.Max(85, boxH + 65));

            var tinyOcr = _tinyOcrProvider?.Invoke();
            var multi = tinyOcr as IHaaTextOcrEngine;
            var isMulti = multi is { IsAvailable: true, IsMultiHead: true };
            if (tinyOcr is { IsAvailable: true } && (isMulti || string.Equals(lang, "cn", StringComparison.Ordinal)))
            {
                try
                {
                    var crop = TinyOcrBridge.SliceFrameRoi(frame, new MaaRect(720, rowY, 340, rowH));
                    string? tinyText = null;
                    var tinyConf = 0f;
                    if (isMulti)
                    {
                        var read = multi!.ReadLineBgr(in crop, HaaTextOcrBridge.MapLanguage(lang), HaaTextMode.Wide);
                        if (read.Accepted)
                        {
                            tinyText = read.Text;
                            tinyConf = read.Confidence;
                        }
                    }
                    else
                    {
                        var batch = tinyOcr.RecognizeBatchBgr([crop], targetWidth: 256, digitOnly: false);
                        if (batch.Count > 0)
                        {
                            tinyText = batch[0].Text;
                            tinyConf = batch[0].Confidence;
                        }
                    }

                    if (tinyConf >= 0.70f && !string.IsNullOrEmpty(tinyText))
                    {
                        var tinyCost = Wave2ActionHelpers.ParseStageApCost(tinyText);
                        if (tinyCost.HasValue)
                            return tinyCost.Value;
                    }
                }
                catch
                {
                    // Fallback to pipeline row OCR.
                }
            }

            if (context.IsStopping)
                return 0;

            var rowOcr = context.RunRecognition(
                "UtilsOCR",
                frame,
                Wave2ActionHelpers.BuildUtilsOcrOverride(new MaaRect(494, rowY, 779, rowH), [""]));
            var rowItems = rowOcr is null
                ? []
                : (rowOcr.AllResults.Count > 0 ? rowOcr.AllResults : rowOcr.FilteredResults);

            foreach (var item in rowItems)
            {
                var cost = Wave2ActionHelpers.ParseStageApCost(item.Text);
                if (cost.HasValue)
                    return cost.Value;
            }
        }

        return 0;
    }

    private static MaaRecognitionDetail? RecognizeQuests(IMaaActionContext context, IReadOnlyList<string> expected)
    {
        if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
            return null;
        using (imageLease)
        {
            var image = imageLease.Frame;
            if (image is null)
                return null;
            return context.RunRecognition(
                "UtilsOCR",
                image,
                Wave2ActionHelpers.BuildUtilsOcrOverride(QuestRoi, expected, orderBy: "Vertical"));
        }
    }

    private static bool SwipeList(IMaaActionContext context, MaaRect begin, MaaRect end, int? endHoldMs)
        => context.RunAction("UtilsSwipe", QuestRoi, "", Wave2ActionHelpers.BuildUtilsSwipeOverride(begin, end, endHoldMs: endHoldMs));

    private static string RowTextForResult(MaaOcrItem res, IReadOnlyList<MaaOcrItem> allResults)
    {
        var baseText = (res.Text ?? "").Trim();
        if (!Wave2ActionHelpers.IsPositiveRect(res.Box) || allResults.Count == 0)
            return baseText;

        var rx = res.Box.X;
        var ryCenter = res.Box.Y + res.Box.Height / 2.0;
        var fragments = new List<(int X, string Text)>();

        foreach (var other in allResults)
        {
            var otext = (other.Text ?? "").Trim();
            if (string.IsNullOrEmpty(otext) || !Wave2ActionHelpers.IsPositiveRect(other.Box))
                continue;
            var oyCenter = other.Box.Y + other.Box.Height / 2.0;
            if (Math.Abs(oyCenter - ryCenter) <= 22.0 && other.Box.X >= rx - 15)
                fragments.Add((other.Box.X, otext));
        }

        if (fragments.Count == 0)
            return baseText;

        fragments.Sort((a, b) => a.X.CompareTo(b.X));
        var merged = string.Concat(fragments.Select(f => f.Text)).Trim();
        return string.IsNullOrEmpty(merged) ? baseText : merged;
    }

    private static (MaaOcrItem Item, string MatchedText)? FindMatchingResult(
        MaaRecognitionDetail ocrRes,
        IReadOnlyList<string> difficultyCandidates)
    {
        var filtered = ocrRes.FilteredResults;
        if (filtered.Count == 0)
            return null;
        var allResults = ocrRes.AllResults.Count > 0 ? ocrRes.AllResults : filtered;

        foreach (var res in filtered)
        {
            var resText = (res.Text ?? "").Trim();
            if (MatchesDifficulty(resText, difficultyCandidates))
                return (res, resText);
        }

        foreach (var res in filtered)
        {
            var resText = (res.Text ?? "").Trim();
            var rowText = RowTextForResult(res, allResults);
            if (!string.Equals(rowText, resText, StringComparison.Ordinal) &&
                MatchesDifficulty(rowText, difficultyCandidates))
            {
                return (res, rowText);
            }
        }

        return null;
    }

    private static bool MatchesDifficulty(string resText, IReadOnlyList<string> difficultyCandidates)
    {
        var textVariants = ExpandTextVariants(resText);
        foreach (var variant in textVariants)
        {
            foreach (var diff in difficultyCandidates)
            {
                if (variant.Contains(diff, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static string SnapshotTexts(MaaRecognitionDetail? ocrRes)
    {
        if (ocrRes is null)
            return "";
        var items = ocrRes.AllResults.Count > 0 ? ocrRes.AllResults : ocrRes.FilteredResults;
        if (items.Count == 0)
            return "";
        return string.Join("\u001f", items.Select(r => (r.Text ?? "").Trim()));
    }

    private static List<string> ReadStringOrList(JsonNode? node)
    {
        var result = new List<string>();
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
        {
            var s = jv.GetValue<string>();
            if (!string.IsNullOrEmpty(s))
                result.Add(s);
        }
        else if (node is JsonArray arr)
        {
            foreach (var el in arr)
            {
                if (el is JsonValue sv && sv.GetValueKind() == JsonValueKind.String)
                {
                    var s = sv.GetValue<string>();
                    if (!string.IsNullOrEmpty(s))
                        result.Add(s);
                }
            }
        }
        return result;
    }
}
