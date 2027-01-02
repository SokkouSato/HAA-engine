using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 3B native parity for Python Formation (src/agent/custom/action/formation.py).
/// Implements fast current-team modal verification (clicking team select, narrow [选择中] ROI
/// + 5 88x88 avatar slots via AvatarIdentifierV2 + light-background empty-slot check -> match
/// skips disband/rebuild), disband &amp; rebuild flow with slot title normalization, character/AR
/// grid scroll + TraverseMatch/FeatureMatch selection, TOTAL COST validation &amp; overload recovery,
/// ui.json metadata lookup, NativeTimeoutGuard, and IMaaCustomHandlerDependencyProvider.
/// </summary>
public sealed class FormationAction : IMaaCustomAction, IMaaCustomHandlerDependencyProvider
{
    public const string HandlerName = "Formation";
    public string Name => HandlerName;

    public static readonly MaaRect CharacterGridRoi = new(20, 110, 1020, 580);
    public static readonly MaaRect ArGridRoi = new(15, 110, 770, 580);
    public static readonly MaaRect TeamBtnRoi = new(298, 0, 145, 85);
    public static readonly MaaRect TeamCloseRoi = new(998, 4, 277, 196);
    public static readonly MaaRect TeamModalStatusRoi = new(1015, 195, 200, 475);
    public static readonly MaaRect TitleRoi = new(20, 95, 1035, 55);
    public static readonly MaaRect DisbandRoi = new(170, 0, 135, 90);
    public static readonly MaaRect LoadingRoi = new(9, 572, 522, 148);
    public static readonly MaaRect SupportRankRoi = new(40, 165, 110, 545);
    public static readonly MaaRect TeamCostRoi = new(1120, 495, 155, 75);
    public static readonly MaaRect CostErrorRoi = new(390, 220, 490, 170);
    public static readonly MaaRect CostConfirmRoi = new(520, 430, 270, 130);
    public static readonly MaaRect AutoCombatToggleRoi = new(863, 5, 157, 82);
    public static readonly MaaRect CommunitySlotRoi = new(1086, 87, 189, 400);
    public static readonly MaaRect ArBarRoi = new(21, 585, 1033, 96);

    public static readonly MaaRect[] TeamModalRowBtnRois =
    [
        new(1035, 202, 168, 82),
        new(1035, 325, 168, 83),
        new(1035, 448, 168, 83),
        new(1035, 572, 168, 83)
    ];

    public static readonly int[] TeamModalSlotX = [543, 639, 735, 831, 927];
    public const int TeamModalSlotW = 88;
    public const int TeamModalSlotH = 88;

    public static readonly MaaHandlerDependencyMetadata HandlerDependencies = new(
        RunTaskTargets: ["Global.GoBackToHomePage"],
        RunRecognitionTargets: ["Global.TeamSelectClose"],
        DirectRecognitionHandlers: ["TraverseMatch"]);

    public MaaHandlerDependencyMetadata Dependencies => HandlerDependencies;

    private static readonly string[] TeamModalActiveExpected = ["选择中", "選擇中", "選択中", "Selected"];

    private static readonly string[] TeamBtnExpected =
    [
        "选择队伍", "队伍选择", "^选择$", "^队伍$",
        "Select Team", "^Select$", "^Team$",
        "選擇隊伍", "^選擇$", "^隊伍$",
        "チーム選択", "チーム", "^選択$", "^チーム$"
    ];

    private static readonly Dictionary<string, (string[] Disband, string Ok1, string Ok2)> DisbandMarkers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["jp"] = (["編成解散", "解散"], "OK", "OK"),
            ["cn"] = (["解散队伍", "解散"], "OK", "确定"),
            ["tw"] = (["解散編組", "解散"], "OK", "OK"),
            ["en"] = (["Disband"], "OK", "OK")
        };

    private static readonly Dictionary<string, (string Filter, string Reset, string Confirm, string EquippableOnly)> FilterMarkers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["jp"] = ("フィルタ", "全フィルタ解除", "OK", "装備可能のみ"),
            ["cn"] = ("筛选", "解除所有筛选", "确定", "只能装备"),
            ["tw"] = ("篩選", "解除所有篩選", "OK", "只能裝備"),
            ["en"] = ("Filter", "Reset Filter", "OK", "Can be Equipped only")
        };

    private static readonly int[] ModalPollScheduleMs = [300, 350, 400];
    private static readonly int[] FastWaitScheduleMs = [350];

    private readonly string _workspaceRoot;
    private readonly string? _assetsDirectory;
    private readonly NativeSessionStore _sessions;
    private readonly Func<ITinyOcrEngine?>? _tinyOcrProvider;
    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Func<AvatarIndexV2?> _avatarIndexProvider;
    private readonly Func<TraverseMetadataCatalog> _metadataProvider;
    private readonly Action<string>? _log;

    public FormationAction(
        string workspaceRoot,
        NativeSessionStore sessions,
        ITinyOcrEngine? tinyOcr = null,
        NativeTimeoutGuard? timeoutGuard = null,
        Func<AvatarIndexV2?>? avatarIndexProvider = null,
        Func<TraverseMetadataCatalog>? metadataProvider = null,
        Action<string>? log = null,
        string? assetsDirectory = null,
        Func<ITinyOcrEngine?>? tinyOcrProvider = null)
    {
        _workspaceRoot = workspaceRoot ?? "";
        _assetsDirectory = assetsDirectory;
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _tinyOcrProvider = tinyOcrProvider ?? (tinyOcr is not null ? () => tinyOcr : null);
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard();
        _avatarIndexProvider = avatarIndexProvider ?? (() => null);
        _metadataProvider = metadataProvider ?? (() => TraverseMetadataCatalog.Empty);
        _log = log;
    }

    public static string NormalizeParam(string? rawParam)
    {
        if (string.IsNullOrWhiteSpace(rawParam))
            return "";
        var text = rawParam.Trim();
        if (text.StartsWith('{') || text.StartsWith('['))
        {
            if (text == "{}") return "";
            return "";
        }
        if ((text.StartsWith('"') && text.EndsWith('"')) || (text.StartsWith('\'') && text.EndsWith('\'')))
            text = text[1..^1].Trim();
        if (string.IsNullOrEmpty(text) ||
            text.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            text == "{}")
        {
            return "";
        }
        return text;
    }

    public static string NormalizeCharacterId(JsonNode? node)
    {
        if (node is not JsonValue jv)
            return "";
        if (jv.GetValueKind() == JsonValueKind.Number && jv.TryGetValue<int>(out var iv))
            return iv.ToString("D2", CultureInfo.InvariantCulture);
        if (jv.GetValueKind() == JsonValueKind.String)
        {
            var s = jv.GetValue<string>().Trim();
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && s.All(char.IsAsciiDigit))
                return parsed.ToString("D2", CultureInfo.InvariantCulture);
            return s;
        }
        return "";
    }

    public static (int Current, int Max)? ParseTeamCostText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var norm = text.Trim()
            .Replace('\uFF0F', '/')
            .Replace('\u2215', '/')
            .Replace('\u4E28', '/')
            .Replace('|', '/');

        for (var i = 0; i < norm.Length; i++)
        {
            if (!char.IsAsciiDigit(norm[i]))
                continue;
            if (i > 0 && char.IsAsciiDigit(norm[i - 1]))
                continue;

            var aStart = i;
            var aEnd = i;
            while (aEnd < norm.Length && char.IsAsciiDigit(norm[aEnd])) aEnd++;
            var aLen = aEnd - aStart;
            if (aLen < 1 || aLen > 3)
            {
                i = aEnd - 1;
                continue;
            }

            var j = aEnd;
            while (j < norm.Length && char.IsWhiteSpace(norm[j])) j++;
            if (j >= norm.Length || norm[j] != '/')
                continue;
            j++;
            while (j < norm.Length && char.IsWhiteSpace(norm[j])) j++;

            var bStart = j;
            var bEnd = j;
            while (bEnd < norm.Length && char.IsAsciiDigit(norm[bEnd])) bEnd++;
            var bLen = bEnd - bStart;
            if (bLen < 1 || bLen > 3)
                continue;
            if (bEnd < norm.Length && char.IsAsciiDigit(norm[bEnd]))
                continue;

            if (int.TryParse(norm.AsSpan(aStart, aLen), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cur) &&
                int.TryParse(norm.AsSpan(bStart, bLen), NumberStyles.Integer, CultureInfo.InvariantCulture, out var max))
            {
                return (cur, max);
            }
        }
        return null;
    }

    public static bool IsCostErrorText(string? text)
    {
        var norm = NormalizeOcrText(text);
        if (string.IsNullOrEmpty(norm))
            return false;

        var cjk = norm.Contains('超') &&
            (norm.Contains("编队", StringComparison.Ordinal) || norm.Contains("编成", StringComparison.Ordinal) || norm.Contains("编组", StringComparison.Ordinal)) &&
            (norm.Contains("消耗", StringComparison.Ordinal) || norm.Contains("コスト", StringComparison.Ordinal) || norm.Contains("cost", StringComparison.Ordinal) || norm.Contains("上限", StringComparison.Ordinal) || norm.Contains("最大", StringComparison.Ordinal));
        var reduce = norm.Contains("减少", StringComparison.Ordinal) &&
            (norm.Contains("消耗", StringComparison.Ordinal) || norm.Contains("コスト", StringComparison.Ordinal) || norm.Contains("cost", StringComparison.Ordinal));
        var en = norm.Contains("cost", StringComparison.Ordinal) &&
            (norm.Contains("exceed", StringComparison.Ordinal) || norm.Contains("maximum", StringComparison.Ordinal) || norm.Contains("limit", StringComparison.Ordinal) || norm.Contains("reduce", StringComparison.Ordinal) || norm.Contains("over", StringComparison.Ordinal));
        return cjk || reduce || en;
    }

    public static bool IsConfirmText(string? text)
    {
        var norm = NormalizeOcrText(text);
        return norm is "确定" or "确认" or "ok" or "confirm" or "close" or "閉じる";
    }

    /// <summary>
    /// Sorts slot title OCR results by X, merges split boxes within 80px (preferring SUPPORT
    /// or higher score), interpolates missing middle slots, and pads up to target slot count (max 6).
    /// </summary>
    public static List<MaaOcrItem> NormalizeTitleBoxes(IReadOnlyList<MaaOcrItem>? rawResults, int minSlots = 0)
    {
        var items = new List<MaaOcrItem>();
        if (rawResults is not null)
        {
            foreach (var r in rawResults)
            {
                if (Wave2ActionHelpers.IsPositiveRect(r.Box))
                    items.Add(r);
            }
        }

        items.Sort((a, b) => a.Box.X.CompareTo(b.Box.X));
        var deduped = new List<MaaOcrItem>();
        foreach (var item in items)
        {
            if (deduped.Count == 0)
            {
                deduped.Add(item);
                continue;
            }
            var prev = deduped[^1];
            if (Math.Abs(item.Box.X - prev.Box.X) < 80)
            {
                var prevSup = FuzzyContainsToken(prev.Text, "SUPPORT");
                var curSup = FuzzyContainsToken(item.Text, "SUPPORT");
                if (curSup && !prevSup)
                    deduped[^1] = item;
                else if (!prevSup && item.Score > prev.Score)
                    deduped[^1] = item;
            }
            else
            {
                deduped.Add(item);
            }
        }

        var targetSlots = Math.Min(6, Math.Max(minSlots, deduped.Count));
        if (deduped.Count >= 2 && deduped.Count < targetSlots)
        {
            var gapSum = 0;
            var gapCount = 0;
            for (var i = 0; i < deduped.Count - 1; i++)
            {
                var dx = deduped[i + 1].Box.X - deduped[i].Box.X;
                if (dx is >= 130 and <= 215)
                {
                    gapSum += dx;
                    gapCount++;
                }
            }
            var step = gapCount > 0 ? (int)Math.Round(gapSum / (double)gapCount) : 172;

            var filled = new List<MaaOcrItem> { deduped[0] };
            for (var i = 1; i < deduped.Count; i++)
            {
                var item = deduped[i];
                var prevBox = filled[^1].Box;
                var dx = item.Box.X - prevBox.X;
                var missing = (int)Math.Round(dx / (double)step) - 1;
                if (missing > 0 && dx >= (int)Math.Round(step * 1.6))
                {
                    for (var m = 1; m <= missing && filled.Count < targetSlots; m++)
                    {
                        var interpX = prevBox.X + (int)Math.Round(dx * m / (double)(missing + 1));
                        filled.Add(new MaaOcrItem("MEMBER", new MaaRect(interpX, prevBox.Y, prevBox.Width, prevBox.Height), 0.8));
                    }
                }
                filled.Add(item);
            }
            deduped = filled;

            while (deduped.Count < targetSlots)
            {
                var lastBox = deduped[^1].Box;
                var nextX = lastBox.X + step;
                if (nextX > 1060)
                {
                    var firstBox = deduped[0].Box;
                    var prevX = firstBox.X - step;
                    if (prevX < 10)
                        break;
                    deduped.Insert(0, new MaaOcrItem("LEADER", new MaaRect(prevX, firstBox.Y, firstBox.Width, firstBox.Height), 0.8));
                    continue;
                }
                deduped.Add(new MaaOcrItem("SUB", new MaaRect(nextX, lastBox.Y, lastBox.Width, lastBox.Height), 0.8));
            }
        }

        return deduped;
    }

    public static int GetSupportTargetPos(JsonObject teamInfo)
    {
        foreach (var (key, val) in teamInfo)
        {
            if (string.Equals(key, "SUPPORT", StringComparison.OrdinalIgnoreCase) && val is JsonObject supObj)
            {
                var p = ReadPosInt(supObj["position"]);
                if (p is >= 1 and <= 6)
                    return p;
            }
        }

        var pos = 1;
        foreach (var (key, _) in teamInfo)
        {
            if (key is "LEADER" or "community")
                continue;
            if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kInt) && kInt is >= 2 and <= 6)
            {
                pos = Math.Max(pos + 1, kInt);
                continue;
            }
            pos++;
            if (string.Equals(key, "SUPPORT", StringComparison.OrdinalIgnoreCase))
                return Math.Clamp(pos, 2, 6);
        }
        return 6;
    }

    public static Dictionary<int, string> BuildTargetRoleMap(JsonObject teamInfo, int supportPosHint)
    {
        var roleMap = new Dictionary<int, string>();
        if (teamInfo["LEADER"] is JsonObject leaderObj && !string.IsNullOrWhiteSpace(ReadString(leaderObj["name"])))
            roleMap[1] = "LEADER";
        roleMap[supportPosHint] = "SUPPORT";

        var seqPos = 1;
        foreach (var (key, val) in teamInfo)
        {
            if (key is "LEADER" or "community" || string.Equals(key, "SUPPORT", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(key, "SUPPORT", StringComparison.OrdinalIgnoreCase))
                    seqPos = Math.Max(seqPos + 1, supportPosHint);
                continue;
            }
            if (val is not JsonObject charObj || string.IsNullOrWhiteSpace(ReadString(charObj["name"])))
                continue;

            var keyStr = key.Trim();
            int targetPos;
            if (int.TryParse(keyStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kInt) && kInt is >= 2 and <= 6)
            {
                targetPos = kInt;
                seqPos = Math.Max(seqPos + 1, targetPos);
            }
            else
            {
                seqPos++;
                while (roleMap.ContainsKey(seqPos) && seqPos < 6)
                    seqPos++;
                targetPos = Math.Min(6, seqPos);
            }
            roleMap[targetPos] = keyStr;
        }
        return roleMap;
    }

    public static Dictionary<int, (int FinalPos, string RoleKey)> BuildCombatRolePlan(
        IReadOnlyDictionary<int, string> targetMap,
        int? supportSource,
        int supportTarget,
        int totalSlots)
    {
        int RuntimePosToFinalPos(int pos)
        {
            if (!supportSource.HasValue || supportSource.Value == supportTarget)
                return pos;
            var src = supportSource.Value;
            if (src < supportTarget)
                return pos > src && pos <= supportTarget ? pos - 1 : pos;
            return pos >= supportTarget && pos < src ? pos + 1 : pos;
        }

        var plan = new Dictionary<int, (int FinalPos, string RoleKey)>();
        for (var pos = 1; pos <= totalSlots; pos++)
        {
            if (supportSource.HasValue && pos == supportSource.Value)
                continue;
            var finalPos = RuntimePosToFinalPos(pos);
            if (!targetMap.TryGetValue(finalPos, out var roleKey) ||
                string.IsNullOrEmpty(roleKey) ||
                string.Equals(roleKey, "SUPPORT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            plan[pos] = (finalPos, roleKey);
        }
        return plan;
    }

    /// <summary>
    /// Team selection modal empty slots have a light grey-white background (mean >= 195, std < 24).
    /// </summary>
    public static bool IsModalSlotBlankWhite(MaaBgrFrame? frame, int x0, int y0, int w = TeamModalSlotW, int h = TeamModalSlotH)
    {
        if (frame is null || frame.Channels < 3)
            return false;
        var (mean, std, count) = ComputeRegionStats(frame, x0, y0, w, h);
        return count > 0 && mean >= 195.0 && std < 24.0;
    }

    public static (int Current, int Max)? TryReadTeamCostTiny(
        MaaBgrFrame? frame,
        ITinyOcrEngine? engine,
        float minConf = 0.70f)
    {
        if (frame is null || !frame.IsStandard720pBgr || engine is null || !engine.IsAvailable)
            return null;
        try
        {
            var crop = TinyOcrBridge.SliceFrameRoi(frame, TeamCostRoi);
            string? text = null;
            var conf = 0f;
            if (engine is IHaaTextOcrEngine { IsMultiHead: true } multi)
            {
                var read = multi.ReadLineBgr(in crop, HaaTextLanguage.Any, HaaTextMode.Digits);
                if (read.Accepted)
                {
                    text = read.Text;
                    conf = read.Confidence;
                }
            }
            else
            {
                var res = engine.RecognizeBatchBgr([crop], targetWidth: 96, digitOnly: false);
                if (res.Count > 0)
                {
                    text = res[0].Text;
                    conf = res[0].Confidence;
                }
            }

            if (conf >= minConf && !string.IsNullOrEmpty(text))
            {
                var cost = ParseTeamCostText(text);
                if (cost.HasValue && cost.Value.Max > 0)
                    return cost;
            }
        }
        catch
        {
            // Fall through to UtilsOCR.
        }
        return null;
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        try
        {
            if (_timeoutGuard.CheckTimeout(param.NodeName))
            {
                SafeGoBackHome(context);
                return false;
            }

            var ok = RunImpl(context, param);
            if (!ok)
                SafeGoBackHome(context);
            return ok;
        }
        finally
        {
            _timeoutGuard.StopMonitoring(param.NodeName);
        }
    }

    private bool RunImpl(IMaaActionContext context, MaaActionParam param)
    {
        if (context.TryCaptureScreenPooled(out var initLease))
            initLease.Dispose();
        var targetName = NormalizeParam(param.CustomActionParam);
        if (string.IsNullOrEmpty(targetName))
        {
            _log?.Invoke("[Formation] no team preset specified; keeping current team.");
            return true;
        }

        var rawData = AutoCombatAction.FindCombatConfig(_workspaceRoot, targetName, _assetsDirectory);
        if (rawData is null)
        {
            _log?.Invoke($"[Formation] combat config not found: {targetName}");
            return false;
        }

        if (rawData["team"] is not JsonObject teamData || teamData.Count == 0)
        {
            _log?.Invoke("[Formation] no team section in config; skipping formation.");
            return true;
        }

        var hasOwnRoles = false;
        foreach (var (key, val) in teamData)
        {
            if (key == "community" || string.Equals(key, "SUPPORT", StringComparison.OrdinalIgnoreCase))
                continue;
            if (val is JsonObject charObj && !string.IsNullOrWhiteSpace(ReadString(charObj["name"])))
            {
                hasOwnRoles = true;
                break;
            }
        }
        if (!hasOwnRoles)
        {
            _log?.Invoke("[Formation] preset contains only support rule; keeping current team.");
            return true;
        }

        var metadata = _metadataProvider();
        var (ready, preCost) = WaitForFormationReady(context, param.NodeName);
        if (!ready)
            return false;

        if (IsCurrentTeamMatching(context, param.NodeName, teamData, preCost, metadata))
        {
            _log?.Invoke($"[Formation] current team matches preset ({targetName}); skipping disband and rebuild.");
            EnsureAutoCombatDisabled(context);
            return true;
        }

        var lang = DetectLangOnce(context, new MaaRect(1087, 88, 191, 633));
        if (!DisbandMarkers.TryGetValue(lang, out var markers))
        {
            _log?.Invoke($"[Formation] unable to determine formation language: '{lang}'.");
            return false;
        }

        (int Current, int Max)? initialTeamCost = null;
        if (preCost.HasValue && preCost.Value.Current == 0)
        {
            initialTeamCost = preCost;
        }
        else
        {
            if (!DisbandCurrentTeam(context, markers, out initialTeamCost))
                return false;
        }

        initialTeamCost ??= ReadTeamCost(context, retries: 3);
        if (!initialTeamCost.HasValue)
        {
            _log?.Invoke("[Formation] unable to read dynamic TOTAL COST limit; aborting formation.");
            return false;
        }

        if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var titleLease))
            return false;

        MaaRecognitionDetail? rawTitle;
        using (titleLease)
        {
            var titleFrame = titleLease.Frame;
            if (titleFrame is null)
                return false;

            rawTitle = context.RunRecognition("UtilsOCR", titleFrame, Wave2ActionHelpers.BuildUtilsOcrOverride(TitleRoi));
        }
        if (rawTitle is null)
        {
            _log?.Invoke("[Formation] failed to recognize formation slot titles.");
            return false;
        }

        var supportTargetPos = GetSupportTargetPos(teamData);
        var targetRoleMap = BuildTargetRoleMap(teamData, supportTargetPos);
        var maxRequiredSlot = 1;
        foreach (var slotKey in targetRoleMap.Keys)
            if (slotKey > maxRequiredSlot) maxRequiredSlot = slotKey;

        var rawTitleItems = rawTitle.FilteredResults.Count > 0 ? rawTitle.FilteredResults : rawTitle.AllResults;
        var titleResults = NormalizeTitleBoxes(rawTitleItems, minSlots: maxRequiredSlot);

        int? supportSourcePos = null;
        for (var i = 0; i < titleResults.Count; i++)
        {
            if (FuzzyContainsToken(titleResults[i].Text, "SUPPORT"))
            {
                supportSourcePos = i + 1;
                break;
            }
        }
        if (!supportSourcePos.HasValue)
        {
            _log?.Invoke("[Formation] SUPPORT slot title not found; aborting formation.");
            return false;
        }

        var combatRolePlan = BuildCombatRolePlan(targetRoleMap, supportSourcePos, supportTargetPos, titleResults.Count);
        var expectedCombatRoles = 0;
        foreach (var v in targetRoleMap.Values)
            if (!string.Equals(v, "SUPPORT", StringComparison.OrdinalIgnoreCase)) expectedCombatRoles++;
        if (combatRolePlan.Count != expectedCombatRoles)
        {
            _log?.Invoke($"[Formation] incomplete slot recognition ({titleResults.Count} titles, planned {combatRolePlan.Count}/{expectedCombatRoles}).");
            return false;
        }

        var arAssignments = new List<(int FinalPos, string ArName)>();
        for (var idx = 0; idx < titleResults.Count; idx++)
        {
            if (context.IsStopping || _timeoutGuard.CheckTimeout(param.NodeName))
                return false;

            var title = titleResults[idx];
            var currentPos = idx + 1;
            if (FuzzyContainsToken(title.Text, "SUPPORT"))
                continue;

            if (!combatRolePlan.TryGetValue(currentPos, out var planned))
                continue;

            var currentChar = (planned.RoleKey == "LEADER" ? teamData["LEADER"] : teamData[planned.RoleKey]) as JsonObject;
            if (currentChar is null)
                continue;

            var slotClick = new MaaRect(Math.Max(0, title.Box.X - 35), title.Box.Y + 105, 120, 120);
            Wave2ActionHelpers.ClickBox(context, slotClick);

            var charName = ReadString(currentChar["name"]);
            var charAr = ReadString(currentChar["AR"]);
            var charId = NormalizeCharacterId(currentChar["id"]);
            var lowstarElement = ReadString(currentChar["element"]).ToLowerInvariant();
            var charInfo = ResolveCharacterInfo(currentChar, metadata);

            if (!ChooseFilter(context, metadata, charInfo.Element, charInfo.Rarity, charInfo.Weapon, arMode: false))
            {
                _log?.Invoke($"[Formation] filter selection failed for character '{charName}'.");
                return false;
            }

            MaaRect? targetBox = null;
            const int maxCharPages = 3;
            for (var pageIdx = 0; pageIdx < maxCharPages; pageIdx++)
            {
                if (context.IsStopping || _timeoutGuard.CheckTimeout(param.NodeName))
                    return false;

                if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var gridLease))
                    break;

                MaaRecognitionDetail? reco;
                using (gridLease)
                {
                    var gridFrame = gridLease.Frame;
                    if (gridFrame is null)
                        break;

                    reco = context.RunRecognition(
                        "TraverseMatch",
                        gridFrame,
                        BuildTraverseCharOverride(charName, charId, lowstarElement, CharacterGridRoi, singleTarget: true));
                }

                if (TryExtractSingleValidBox(reco, out var foundBox))
                {
                    targetBox = foundBox;
                    break;
                }

                if (pageIdx + 1 < maxCharPages)
                {
                    var swiped = context.RunAction(
                        "UtilsSwipe",
                        CharacterGridRoi,
                        "",
                        Wave2ActionHelpers.BuildUtilsSwipeOverride(
                            new MaaRect(530, 560, 10, 10),
                            new MaaRect(530, 180, 10, 10),
                            durationMs: 280,
                            endHoldMs: 220,
                            includeActionType: true,
                            disablePreWaitFreezes: true));
                    if (!swiped)
                        break;
                    Wave2ActionHelpers.SleepStoppableMs(context, 120);
                }
            }

            if (!targetBox.HasValue)
            {
                _log?.Invoke($"[Formation] character '{charName}' not found in roster grid.");
                return false;
            }

            Wave2ActionHelpers.ClickBox(context, targetBox.Value);

            var updatedCost = ReadTeamCost(context, retries: 3);
            if (DismissCostError(context))
            {
                _log?.Invoke($"[Formation] TOTAL COST overload popup triggered while adding '{charName}'.");
                return false;
            }

            if (updatedCost.HasValue && updatedCost.Value.Current > updatedCost.Value.Max)
            {
                DismissCostError(context);
                _log?.Invoke($"[Formation] TOTAL COST exceeded ({updatedCost.Value.Current}/{updatedCost.Value.Max}) after adding '{charName}'.");
                return false;
            }

            if (!updatedCost.HasValue)
            {
                _log?.Invoke($"[Formation] failed to return to formation screen after selecting '{charName}'.");
                return false;
            }

            if (!string.IsNullOrEmpty(charAr))
                arAssignments.Add((planned.FinalPos, charAr));
        }

        // Reposition SUPPORT slot if needed
        if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var postLease))
            return false;

        MaaRecognitionDetail? supportTitle;
        using (postLease)
        {
            var postFrame = postLease.Frame;
            if (postFrame is null)
                return false;

            supportTitle = context.RunRecognition("UtilsOCR", postFrame, Wave2ActionHelpers.BuildUtilsOcrOverride(TitleRoi));
        }
        var postItems = supportTitle is null
            ? []
            : (supportTitle.FilteredResults.Count > 0 ? supportTitle.FilteredResults : supportTitle.AllResults);
        var supportResults = NormalizeTitleBoxes(postItems, minSlots: Math.Max(supportTargetPos, titleResults.Count));
        if (supportResults.Count == 0)
            return false;

        int? curSupPos = null;
        MaaRect? curSupBox = null;
        for (var i = 0; i < supportResults.Count; i++)
        {
            if (FuzzyContainsToken(supportResults[i].Text, "SUPPORT"))
            {
                curSupPos = i + 1;
                curSupBox = supportResults[i].Box;
                break;
            }
        }
        if (!curSupPos.HasValue || !curSupBox.HasValue)
            return false;

        if (curSupPos.Value != supportTargetPos && supportTargetPos >= 1 && supportTargetPos <= supportResults.Count)
        {
            var destBox = supportResults[supportTargetPos - 1].Box;
            context.RunAction(
                "UtilsSwipe",
                TitleRoi,
                "",
                Wave2ActionHelpers.BuildUtilsSwipeOverride(curSupBox.Value, destBox, includeActionType: true));
        }

        var teamCommunity = ReadString(teamData["community"]);
        if (!string.IsNullOrEmpty(teamCommunity) && !SelectCommunity(context, metadata, teamCommunity))
            return false;

        if (arAssignments.Count > 0)
        {
            var resolvedArList = new List<(int SlotX, int FinalPos, string ArName)>(arAssignments.Count);
            foreach (var (finalPos, arName) in arAssignments)
            {
                if (finalPos < 1 || finalPos > supportResults.Count)
                {
                    _log?.Invoke($"[Formation] post-shift AR slot {finalPos} out of range (slots={supportResults.Count}, ar='{arName}').");
                    return false;
                }
                resolvedArList.Add((supportResults[finalPos - 1].Box.X, finalPos, arName));
            }
            if (!SelectArCards(context, param.NodeName, metadata, resolvedArList))
                return false;
        }

        EnsureAutoCombatDisabled(context);
        _log?.Invoke($"[Formation] formation completed ({targetName}).");
        return true;
    }

    private bool IsCurrentTeamMatching(
        IMaaActionContext context,
        string nodeName,
        JsonObject teamData,
        (int Current, int Max)? preCost,
        TraverseMetadataCatalog metadata)
    {
        if (preCost.HasValue && preCost.Value.Current == 0)
            return false;

        if (!context.TryGetCachedImagePooled(out var currentLease))
            return false;
        bool isRealCurrent;
        using (currentLease)
            isRealCurrent = IsRealNonBlankImage(currentLease.Frame);
        if (!isRealCurrent)
            return false;

        var supportTargetPos = GetSupportTargetPos(teamData);
        var targetRoleMap = BuildTargetRoleMap(teamData, supportTargetPos);
        var ownSlots = new List<(int Pos, string RoleKey)>();
        foreach (var (k, v) in targetRoleMap)
        {
            if (!string.Equals(v, "SUPPORT", StringComparison.OrdinalIgnoreCase))
                ownSlots.Add((k, v));
        }
        ownSlots.Sort((a, b) => a.Pos.CompareTo(b.Pos));

        if (ownSlots.Count == 0 || ownSlots.Count > TeamModalSlotX.Length)
            return false;

        var expectedChars = new List<(int Pos, JsonObject CharObj)>(ownSlots.Count);
        foreach (var (pos, roleKey) in ownSlots)
        {
            var cObj = (roleKey == "LEADER" ? teamData["LEADER"] : teamData[roleKey]) as JsonObject;
            if (cObj is null)
                return false;
            expectedChars.Add((pos, cObj));
        }

        if (!OpenTeamModalForCheck(context))
            return false;

        var lang = _sessions.Read(context.SessionKey, s => Wave2ActionHelpers.NormalizeLanguageCode(s.CurrentLang));
        if (string.IsNullOrEmpty(lang)) lang = "cn";

        var modalMatched = false;
        bool closedOk;
        try
        {
            MaaRect? activeBtnBox = null;
            PooledFrameLease modalLease = default;
            try
            {
                const int maxPages = 4;
                for (var pageIdx = 0; pageIdx < maxPages; pageIdx++)
                {
                    if (context.IsStopping || _timeoutGuard.CheckTimeout(nodeName))
                        return false;

                    modalLease.Dispose();
                    if (!context.TryCaptureScreenPooled(out modalLease) || !IsRealNonBlankImage(modalLease.Frame))
                        return false;

                    activeBtnBox = FindActiveModalRowBox(context, modalLease.Frame!, lang);
                    if (activeBtnBox.HasValue)
                        break;

                    modalLease.Dispose();
                    if (pageIdx + 1 < maxPages)
                    {
                        context.RunAction(
                            "UtilsSwipe",
                            TeamModalStatusRoi,
                            "",
                            Wave2ActionHelpers.BuildUtilsSwipeOverride(
                                new MaaRect(450, 560, 10, 10),
                                new MaaRect(450, 220, 10, 10),
                                durationMs: 280,
                                endHoldMs: 220,
                                includeActionType: true,
                                disablePreWaitFreezes: true));
                        if (!Wave2ActionHelpers.SleepProbe(context, 0, FastWaitScheduleMs))
                            return false;
                    }
                }

                var modalImage = modalLease.Frame;
                if (!activeBtnBox.HasValue || modalImage is null)
                    return false;

                var rowCy = activeBtnBox.Value.Y + activeBtnBox.Value.Height / 2;
                var rowY0 = Math.Clamp(rowCy - 44, 0, Math.Max(0, modalImage.Height - TeamModalSlotH));

                for (var i = 0; i < expectedChars.Count; i++)
                {
                    var x0 = TeamModalSlotX[i];
                    if (!VerifyModalSlotCharacter(context, modalImage, x0, rowY0, expectedChars[i].CharObj))
                        return false;
                }

                for (var extraIdx = expectedChars.Count; extraIdx < TeamModalSlotX.Length; extraIdx++)
                {
                    var x0 = TeamModalSlotX[extraIdx];
                    if (CheckModalSlotHasExtraMember(modalImage, x0, rowY0))
                        return false;
                }

                modalMatched = true;
            }
            finally
            {
                modalLease.Dispose();
            }
        }
        finally
        {
            closedOk = CloseTeamModalForCheck(context);
        }

        if (!modalMatched || !closedOk)
            return false;

        var teamCommunity = ReadString(teamData["community"]);
        var arSlots = new List<(int Pos, string Ar)>();
        foreach (var (pos, charObj) in expectedChars)
        {
            var arName = ReadString(charObj["AR"]);
            if (!string.IsNullOrEmpty(arName))
                arSlots.Add((pos, arName));
        }

        if (!context.TryCaptureScreenPooled(out var formLease))
            return false;

        using (formLease)
        {
            var formImage = formLease.Frame;
            if (!IsRealNonBlankImage(formImage) || formImage is null)
                return false;

            if (!string.IsNullOrEmpty(teamCommunity))
            {
                var commPath = ResolveCommunityTemplate(metadata, teamCommunity);
                var commRes = context.RunRecognition(
                    "UtilsFeatureMatch",
                    formImage,
                    BuildFeatureMatchOverride(commPath, CommunitySlotRoi));
                if (!Wave2ActionHelpers.IsRecognitionHit(commRes))
                    return false;
            }

            var rawTitle = context.RunRecognition("UtilsOCR", formImage, Wave2ActionHelpers.BuildUtilsOcrOverride(TitleRoi));
            var rawItems = rawTitle is null
                ? []
                : (rawTitle.FilteredResults.Count > 0 ? rawTitle.FilteredResults : rawTitle.AllResults);
            var titleResults = NormalizeTitleBoxes(rawItems, minSlots: 6);
            if (titleResults.Count < 6)
                return false;

            int? supPos = null;
            for (var i = 0; i < titleResults.Count; i++)
            {
                if (FuzzyContainsToken(titleResults[i].Text, "SUPPORT"))
                {
                    supPos = i + 1;
                    break;
                }
            }
            if (supPos != supportTargetPos)
                return false;

            if (arSlots.Count > 0)
            {
                foreach (var (pos, arName) in arSlots)
                {
                    var title = titleResults[pos - 1];
                    var cx = title.Box.X + title.Box.Width / 2;
                    var colX = Math.Max(0, cx - 82);
                    var colW = Math.Min(formImage.Width - colX, 164);
                    if (!VerifySlotAr(context, formImage, colX, colW, arName, metadata))
                        return false;
                }
            }

            return true;
        }
    }

    private bool VerifyModalSlotCharacter(
        IMaaActionContext context,
        MaaBgrFrame image,
        int x0,
        int y0,
        JsonObject character)
    {
        var expectedName = ReadString(character["name"]).ToLowerInvariant();
        if (string.IsNullOrEmpty(expectedName))
            return false;
        var expectedId = NormalizeCharacterId(character["id"]);
        var expectedIdInt = int.TryParse(expectedId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) ? parsedId : 0;
        var expectedElem = ReadString(character["element"]).ToLowerInvariant();

        if (IsModalSlotBlankWhite(image, x0, y0))
            return false;

        var avatarIndex = _avatarIndexProvider();
        if (avatarIndex is not null && avatarIndex.CharCount > 0)
        {
            var patches = new[]
            {
                new MaaRect(x0 + 2, y0 + 2, TeamModalSlotW - 4, TeamModalSlotH - 4),
                new MaaRect(x0, y0, TeamModalSlotW, TeamModalSlotH)
            };
            foreach (var patch in patches)
            {
                var hit = AvatarIdentifierV2.IdentifyAvatarRegion(image, patch, avatarIndex);
                if (!hit.Matched)
                    continue;
                var gotName = (hit.CharacterName ?? "").Trim().ToLowerInvariant();
                if (!string.Equals(gotName, expectedName, StringComparison.Ordinal))
                    continue;
                if (expectedIdInt > 0 && (hit.CharacterId == 0 || hit.CharacterId != expectedIdInt))
                    continue;
                if (!string.IsNullOrEmpty(expectedElem) &&
                    (hit.ElementUnknown || !string.Equals((hit.Element ?? "").Trim().ToLowerInvariant(), expectedElem, StringComparison.Ordinal)))
                {
                    continue;
                }
                return true;
            }
        }

        var slotRoi = new MaaRect(Math.Max(1, x0), Math.Max(1, y0), TeamModalSlotW, TeamModalSlotH);
        var reco = context.RunRecognition(
            "TraverseMatch",
            image,
            BuildTraverseCharOverride(expectedName, expectedId, expectedElem, slotRoi, singleTarget: true));
        return TryExtractSingleValidBox(reco, out _);
    }

    private bool CheckModalSlotHasExtraMember(MaaBgrFrame image, int x0, int y0)
    {
        if (!IsRealNonBlankImage(image))
            return false;
        var (mean, std, count) = ComputeRegionStats(image, x0, y0, TeamModalSlotW, TeamModalSlotH);
        if (count == 0 || (mean >= 195.0 && std < 24.0) || std < 20.0)
            return false;

        var avatarIndex = _avatarIndexProvider();
        if (avatarIndex is not null && avatarIndex.CharCount > 0)
        {
            var patch = new MaaRect(x0 + 2, y0 + 2, TeamModalSlotW - 4, TeamModalSlotH - 4);
            var hit = AvatarIdentifierV2.IdentifyAvatarRegion(image, patch, avatarIndex);
            if (hit.Matched && hit.Score >= 0.88f)
                return true;
        }
        return std >= 35.0 && mean < 195.0;
    }

    private bool VerifySlotAr(
        IMaaActionContext context,
        MaaBgrFrame image,
        int colX,
        int colW,
        string arName,
        TraverseMetadataCatalog metadata)
    {
        var avatarIndex = _avatarIndexProvider();
        if (avatarIndex is not null && avatarIndex.ArCount > 0 && IsRealNonBlankImage(image))
        {
            var x0 = Math.Max(0, colX + 15);
            var x1 = Math.Min(image.Width, colX + Math.Max(40, colW - 15));
            var y0 = 585;
            var y1 = Math.Min(image.Height, 681);
            if (x1 - x0 >= 32 && y1 - y0 >= 32)
            {
                var arHit = AvatarIdentifierV2.IdentifyArRegion(image, new MaaRect(x0, y0, x1 - x0, y1 - y0), avatarIndex);
                if (arHit.Matched)
                    return string.Equals(arHit.ArKey, arName, StringComparison.Ordinal);
            }
        }

        if (!metadata.ArPaths.TryGetValue(arName, out var arPath) || string.IsNullOrWhiteSpace(arPath))
            return false;

        var res = context.RunRecognition(
            "UtilsFeatureMatch",
            image,
            BuildFeatureMatchOverride(NormalizeTemplatePath(arPath), new MaaRect(colX, 585, colW, 96)));
        return Wave2ActionHelpers.IsRecognitionHit(res);
    }

    private static bool ContainsActiveModalMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var norm = text.Normalize(NormalizationForm.FormKC).Trim();
        return norm.Contains("选择中", StringComparison.Ordinal) ||
               norm.Contains("選擇中", StringComparison.Ordinal) ||
               norm.Contains("選択中", StringComparison.Ordinal) ||
               norm.Contains("selected", StringComparison.OrdinalIgnoreCase);
    }

    internal MaaRect? FindActiveModalRowBox(IMaaActionContext context, MaaBgrFrame image, string lang)
    {
        if (image.IsStandard720pBgr && IsRealNonBlankImage(image))
        {
            var tinyOcr = _tinyOcrProvider?.Invoke();
            if (tinyOcr is IHaaTextOcrEngine { IsAvailable: true, IsMultiHead: true } multi)
            {
                try
                {
                    var mappedLang = HaaTextOcrBridge.MapLanguage(lang);
                    var crops = new TinyOcrCrop[TeamModalRowBtnRois.Length];
                    for (var i = 0; i < TeamModalRowBtnRois.Length; i++)
                        crops[i] = TinyOcrBridge.SliceFrameRoi(image, TeamModalRowBtnRois[i]);

                    var autoResults = multi.ReadBatchBgr(crops, mappedLang, HaaTextMode.Auto);
                    var autoCount = Math.Min(TeamModalRowBtnRois.Length, autoResults.Count);
                    for (var i = 0; i < autoCount; i++)
                    {
                        if (autoResults[i].Accepted && autoResults[i].Confidence >= 0.70f && ContainsActiveModalMarker(autoResults[i].Text))
                            return TeamModalRowBtnRois[i];
                    }

                    var wideResults = multi.ReadBatchBgr(crops, mappedLang, HaaTextMode.Wide);
                    var wideCount = Math.Min(TeamModalRowBtnRois.Length, wideResults.Count);
                    for (var i = 0; i < wideCount; i++)
                    {
                        if (wideResults[i].Accepted && wideResults[i].Confidence >= 0.70f && ContainsActiveModalMarker(wideResults[i].Text))
                            return TeamModalRowBtnRois[i];
                    }
                }
                catch
                {
                    // Fall back to narrow UtilsOCR.
                }
            }
            else if (string.Equals(lang, "cn", StringComparison.OrdinalIgnoreCase) && tinyOcr is { IsAvailable: true })
            {
                try
                {
                    var crops = new TinyOcrCrop[TeamModalRowBtnRois.Length];
                    for (var i = 0; i < TeamModalRowBtnRois.Length; i++)
                        crops[i] = TinyOcrBridge.SliceFrameRoi(image, TeamModalRowBtnRois[i]);
                    var results = tinyOcr.RecognizeBatchBgr(crops, targetWidth: 160, digitOnly: false);
                    var count = Math.Min(TeamModalRowBtnRois.Length, results.Count);
                    for (var i = 0; i < count; i++)
                    {
                        if (results[i].Confidence >= 0.70f &&
                            (results[i].Text ?? "").Contains("选择中", StringComparison.Ordinal))
                        {
                            return TeamModalRowBtnRois[i];
                        }
                    }
                }
                catch
                {
                    // Fall back to narrow UtilsOCR.
                }
            }
        }

        var statusRes = context.RunRecognition(
            "UtilsOCR",
            image,
            Wave2ActionHelpers.BuildUtilsOcrOverride(TeamModalStatusRoi, TeamModalActiveExpected));
        var box = Wave2ActionHelpers.ExtractHitBox(statusRes);
        return Wave2ActionHelpers.IsPositiveRect(box) ? box : null;
    }

    private bool OpenTeamModalForCheck(IMaaActionContext context)
    {
        if (IsTeamModalOpen(context, out _))
            return true;

        var opened = context.RunTask(
            "UtilsOCR",
            Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(TeamBtnRoi, TeamBtnExpected, timeoutMs: 4000));
        if (!opened)
            return false;

        for (var i = 0; i < 4; i++)
        {
            if (!Wave2ActionHelpers.SleepProbe(context, i, ModalPollScheduleMs))
                return false;
            if (IsTeamModalOpen(context, out _))
                return true;
        }
        return false;
    }

    private bool CloseTeamModalForCheck(IMaaActionContext context)
    {
        var clicks = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (context.IsStopping)
                return false;

            if (!IsTeamModalOpen(context, out var closeBox))
                return true;

            if (clicks >= 3)
                break;

            if (!Wave2ActionHelpers.ClickBox(context, closeBox))
                return false;
            clicks++;
            if (!Wave2ActionHelpers.SleepProbe(context, attempt, FastWaitScheduleMs))
                return false;
        }
        return false;
    }

    private static bool IsTeamModalOpen(IMaaActionContext context, out MaaRect closeBox)
    {
        closeBox = default;
        if (!context.TryCaptureScreenPooled(out var imageLease))
            return false;

        using (imageLease)
        {
            var image = imageLease.Frame;
            if (image is null)
                return false;

            var closeRes = context.RunRecognition("Global.TeamSelectClose", image);
            if (Wave2ActionHelpers.IsRecognitionHit(closeRes))
            {
                closeBox = Wave2ActionHelpers.ExtractHitBox(closeRes);
                return true;
            }

            var xRes = context.RunRecognition(
                "UtilsTemplateMatch",
                image,
                Wave2ActionHelpers.BuildUtilsTemplateMatchOverride("fight/team_exist.png", 0.8, TeamCloseRoi));
            if (Wave2ActionHelpers.IsRecognitionHit(xRes))
            {
                closeBox = Wave2ActionHelpers.ExtractHitBox(xRes);
                return true;
            }

            return false;
        }
    }

    private (bool Ready, (int Current, int Max)? PreCost) WaitForFormationReady(IMaaActionContext context, string nodeName)
    {
        var preCost = ReadTeamCost(context, retries: 2);
        if (preCost.HasValue)
            return (true, preCost);

        var supportSeen = 0;
        for (var probe = 0; probe < 6; probe++)
        {
            if (context.IsStopping || _timeoutGuard.CheckTimeout(nodeName))
                return (false, null);

            if (!context.TryCaptureScreenPooled(out var frameLease))
                return (false, null);

            bool isLoading;
            bool hasTitle = false;
            bool isSupportRank = false;
            using (frameLease)
            {
                var frame = frameLease.Frame;
                if (frame is null)
                    return (false, null);

                var loadRes = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(LoadingRoi, ["LOADING"]));
                isLoading = Wave2ActionHelpers.IsRecognitionHit(loadRes);
                if (!isLoading)
                {
                    hasTitle = HasFormationTitle(context, frame);
                    if (!hasTitle)
                    {
                        var rankRes = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(SupportRankRoi, ["RANK", "Rank"]));
                        isSupportRank = Wave2ActionHelpers.IsRecognitionHit(rankRes);
                    }
                }
            }

            if (isLoading)
            {
                if (!Wave2ActionHelpers.SleepProbe(context, probe))
                    return (false, null);
                preCost = ReadTeamCost(context, retries: 1);
                if (preCost.HasValue)
                    return (true, preCost);
                continue;
            }

            if (hasTitle)
                return (true, null);

            if (isSupportRank)
            {
                supportSeen++;
                if (supportSeen >= 2)
                {
                    _log?.Invoke("[Formation] still on support selection screen; aborting formation.");
                    return (false, null);
                }
                if (!Wave2ActionHelpers.SleepProbe(context, probe, FastWaitScheduleMs))
                    return (false, null);
                preCost = ReadTeamCost(context, retries: 1);
                if (preCost.HasValue)
                    return (true, preCost);
                continue;
            }

            if (probe + 1 < 6)
            {
                if (!Wave2ActionHelpers.SleepProbe(context, probe, ModalPollScheduleMs))
                    return (false, null);
                preCost = ReadTeamCost(context, retries: 1);
                if (preCost.HasValue)
                    return (true, preCost);
            }
        }

        _log?.Invoke("[Formation] formation screen not detected; aborting.");
        return (false, null);
    }

    private static bool HasFormationTitle(IMaaActionContext context, MaaBgrFrame frame)
    {
        var res = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(TitleRoi, [""]));
        if (res is null) return false;
        var items = res.AllResults.Count > 0 ? res.AllResults : res.FilteredResults;
        foreach (var item in items)
        {
            var txt = (item.Text ?? "").Trim().ToUpperInvariant();
            if (txt.Contains("LEADER", StringComparison.Ordinal) ||
                txt.Contains("SUPPORT", StringComparison.Ordinal) ||
                txt.Contains("MEMBER", StringComparison.Ordinal) ||
                txt.Contains("SUB", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private (int Current, int Max)? ReadTeamCost(IMaaActionContext context, int retries = 3)
    {
        for (var attempt = 1; attempt <= retries; attempt++)
        {
            if (!context.TryCaptureScreenPooled(out var frameLease))
                return null;

            using (frameLease)
            {
                var frame = frameLease.Frame;
                if (frame is null)
                    return null;

                if (frame.IsStandard720pBgr)
                {
                    var tinyCost = TryReadTeamCostTiny(frame, _tinyOcrProvider?.Invoke());
                    if (tinyCost.HasValue)
                        return tinyCost;
                }

                var res = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(TeamCostRoi, [""]));
                if (res is not null)
                {
                    var candidates = res.AllResults.Count > 0 ? res.AllResults : res.FilteredResults;
                    foreach (var c in candidates)
                    {
                        var parsed = ParseTeamCostText(c.Text);
                        if (parsed.HasValue)
                            return parsed;
                    }
                }
            }

            if (attempt < retries && !Wave2ActionHelpers.SleepProbe(context, attempt - 1))
                break;
        }
        return null;
    }

    private bool DismissCostError(IMaaActionContext context)
    {
        if (!context.TryCaptureScreenPooled(out var frameLease))
            return false;

        using (frameLease)
        {
            var frame = frameLease.Frame;
            if (frame is null)
                return false;

            var msgRes = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(CostErrorRoi, [""]));
            if (msgRes is null)
                return false;

            var msgItems = msgRes.AllResults.Count > 0 ? msgRes.AllResults : msgRes.FilteredResults;
            var sb = new StringBuilder();
            foreach (var item in msgItems)
            {
                if (!string.IsNullOrWhiteSpace(item.Text))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(item.Text);
                }
            }

            if (!IsCostErrorText(sb.ToString()))
                return false;

            var confirmRes = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(CostConfirmRoi, [""]));
            if (confirmRes is not null)
            {
                var confirmItems = confirmRes.AllResults.Count > 0 ? confirmRes.AllResults : confirmRes.FilteredResults;
                foreach (var item in confirmItems)
                {
                    if (IsConfirmText(item.Text) && Wave2ActionHelpers.IsPositiveRect(item.Box))
                    {
                        Wave2ActionHelpers.ClickBox(context, item.Box);
                        _log?.Invoke("[Formation] dismissed TOTAL COST overload dialog.");
                        return true;
                    }
                }
            }

            _log?.Invoke("[Formation] detected TOTAL COST overload dialog without confirm button.");
            return true;
        }
    }

    private bool DisbandCurrentTeam(
        IMaaActionContext context,
        (string[] Disband, string Ok1, string Ok2) markers,
        out (int Current, int Max)? initialCost)
    {
        initialCost = null;
        var step1 = context.RunTask("UtilsOCR", Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(DisbandRoi, markers.Disband, 5000));
        if (!step1)
        {
            var recheck = ReadTeamCost(context, retries: 1);
            if (recheck.HasValue && recheck.Value.Current == 0)
            {
                initialCost = recheck;
                return true;
            }
            _log?.Invoke("[Formation] failed to click Disband button.");
            return false;
        }

        var confirmRoi = new MaaRect(261, 401, 748, 218);
        var step2 = context.RunTask("UtilsOCR", Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(confirmRoi, [markers.Ok1], 8000));
        if (!step2)
        {
            var recheck = ReadTeamCost(context, retries: 1);
            if (recheck.HasValue && recheck.Value.Current == 0)
            {
                initialCost = recheck;
                return true;
            }
            _log?.Invoke("[Formation] failed to confirm Disband step 1.");
            return false;
        }

        var step3 = context.RunTask("UtilsOCR", Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(confirmRoi, [markers.Ok2], 8000));
        if (!step3)
        {
            _log?.Invoke("[Formation] failed to confirm Disband step 2.");
            return false;
        }

        return true;
    }

    private bool ChooseFilter(
        IMaaActionContext context,
        TraverseMetadataCatalog metadata,
        string element,
        int rarity,
        string weapon,
        bool arMode)
    {
        var langRoi = arMode ? new MaaRect(603, 14, 676, 65) : new MaaRect(126, 22, 508, 91);
        var lang = DetectLangOnce(context, langRoi);
        if (!FilterMarkers.TryGetValue(lang, out var m))
            return false;

        if (!context.RunTask("UtilsOCR", Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(new MaaRect(640, 0, 340, 135), [m.Filter], 20000)))
            return false;
        if (!context.RunTask("UtilsOCR", Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(new MaaRect(22, 537, 375, 181), [m.Reset], 20000)))
            return false;

        var elemPath = !string.IsNullOrEmpty(element)
            ? ResolveUiOrDefault(metadata, "element", element, $"fight/element/element_{element}.png")
            : "";
        var weaponPath = !string.IsNullOrEmpty(weapon)
            ? ResolveUiOrDefault(metadata, "weapon", weapon, $"fight/weapon/weapon_{weapon}.png")
            : "";
        var rarityPath = rarity > 0
            ? ResolveUiOrDefault(metadata, "rarity", rarity.ToString(CultureInfo.InvariantCulture), $"fight/rarity/rarity_{rarity}.png")
            : "";

        if (arMode)
        {
            if (!context.RunTask("UtilsOCR", Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(new MaaRect(53, 208, 563, 144), [m.EquippableOnly], 10000)))
                return false;
            if (!string.IsNullOrEmpty(rarityPath) &&
                !context.RunTask("UtilsTemplateMatch", BuildTemplateClickTaskOverride(rarityPath, new MaaRect(667, 215, 553, 114))))
            {
                return false;
            }
        }
        else
        {
            var filters = new (string Path, MaaRect Roi)[]
            {
                (elemPath, new MaaRect(59, 216, 353, 262)),
                (weaponPath, new MaaRect(467, 215, 347, 340)),
                (rarityPath, new MaaRect(869, 216, 349, 229))
            };
            foreach (var (path, roi) in filters)
            {
                if (string.IsNullOrEmpty(path))
                    continue;
                if (!context.RunTask("UtilsTemplateMatch", BuildTemplateClickTaskOverride(path, roi)))
                    return false;
            }
        }

        return context.RunTask("UtilsOCR", Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(new MaaRect(0, 0, 1280, 720), [m.Confirm], 10000));
    }

    private bool SelectCommunity(IMaaActionContext context, TraverseMetadataCatalog metadata, string communityName)
    {
        var commPath = ResolveCommunityTemplate(metadata, communityName);
        if (string.IsNullOrEmpty(commPath))
            return false;

        if (!context.RunTask("UtilsFeatureMatch", BuildFeatureClickTaskOverride("fight/community/community_empty.png", CommunitySlotRoi)))
            return false;

        var swipes = new (MaaRect Begin, MaaRect End, int Timeout)[]
        {
            (new MaaRect(970, 642, 70, 27), new MaaRect(961, 39, 88, 22), 10000),
            (new MaaRect(966, 100, 68, 24), new MaaRect(970, 642, 70, 27), 0)
        };

        for (var round = 0; round < 6; round++)
        {
            foreach (var (begin, end, timeout) in swipes)
            {
                if (context.IsStopping)
                    return false;

                if (context.RunTask("UtilsFeatureMatch", BuildFeatureClickTaskOverride(commPath, null, timeout)))
                {
                    var lang = DetectLangOnce(context, new MaaRect(199, 23, 540, 51));
                    var marker = lang switch
                    {
                        "jp" or "tw" => "設定",
                        "cn" => "设定",
                        "en" => "Activate",
                        _ => ""
                    };
                    if (string.IsNullOrEmpty(marker))
                        return false;
                    return context.RunTask("UtilsOCR", Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(new MaaRect(403, 624, 348, 96), [marker], 10000));
                }

                if (!context.RunAction("UtilsSwipe", new MaaRect(961, 100, 88, 540), "", Wave2ActionHelpers.BuildUtilsSwipeOverride(begin, end, includeActionType: true)))
                    return false;
            }
        }
        return false;
    }

    private bool SelectArCards(
        IMaaActionContext context,
        string nodeName,
        TraverseMetadataCatalog metadata,
        List<(int SlotX, int FinalPos, string ArName)> arList)
    {
        if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var frameLease))
            return false;

        MaaRecognitionDetail? arSelect;
        using (frameLease)
        {
            var frame = frameLease.Frame;
            if (frame is null)
                return false;

            arSelect = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(ArBarRoi, ["AR"]));
        }
        var arResults = arSelect is null
            ? []
            : (arSelect.FilteredResults.Count > 0 ? arSelect.FilteredResults : arSelect.AllResults);
        var used = new HashSet<int>();

        foreach (var (slotX, finalPos, arName) in arList)
        {
            if (string.IsNullOrEmpty(arName))
                continue;

            var bestIdx = -1;
            var bestDist = int.MaxValue;
            for (var i = 0; i < arResults.Count; i++)
            {
                if (used.Contains(i))
                    continue;
                var dist = Math.Abs(arResults[i].Box.X - slotX);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0 || bestDist > 90)
            {
                _log?.Invoke($"[Formation] failed to match AR button for final slot {finalPos} (ar='{arName}', expectedX={slotX}, bestDist={bestDist}).");
                return false;
            }
            used.Add(bestIdx);

            if (!metadata.ArEntries.TryGetValue(arName, out var arEntry) || string.IsNullOrWhiteSpace(arEntry.Path))
                continue;

            Wave2ActionHelpers.ClickBox(context, arResults[bestIdx].Box);
            if (!ChooseFilter(context, metadata, "", arEntry.Rarity, "", arMode: true))
                return false;

            var arPath = NormalizeTemplatePath(arEntry.Path);
            for (var retries = 0; retries < 20; retries++)
            {
                if (context.IsStopping || _timeoutGuard.CheckTimeout(nodeName))
                    return false;

                if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var arLease))
                    return false;

                MaaRecognitionDetail? arReco;
                using (arLease)
                {
                    var arFrame = arLease.Frame;
                    if (arFrame is null)
                        return false;

                    arReco = context.RunRecognition("UtilsFeatureMatch", arFrame, BuildFeatureMatchOverride(arPath, ArGridRoi));
                }
                if (Wave2ActionHelpers.IsRecognitionHit(arReco))
                {
                    var box = Wave2ActionHelpers.ExtractHitBox(arReco);
                    if (Wave2ActionHelpers.IsPositiveRect(box))
                    {
                        for (var clickIdx = 0; clickIdx < 2; clickIdx++)
                        {
                            Wave2ActionHelpers.ClickBox(context, box);
                            if (!Wave2ActionHelpers.SleepProbe(context, clickIdx))
                                return false;
                        }
                    }
                    break;
                }

                context.RunAction(
                    "UtilsSwipe",
                    new MaaRect(783, 74, 140, 500),
                    "",
                    Wave2ActionHelpers.BuildUtilsSwipeOverride(
                        new MaaRect(803, 418, 10, 10),
                        new MaaRect(803, 74, 10, 10),
                        durationMs: 280,
                        endHoldMs: 220,
                        includeActionType: true,
                        disablePreWaitFreezes: true));
                Wave2ActionHelpers.SleepStoppableMs(context, 120);

                if (retries == 19)
                {
                    // AR not owned: close AR selection screen and continue
                    Wave2ActionHelpers.ClickBox(context, new MaaRect(30, 30, 40, 40));
                }
            }
        }

        return true;
    }

    private void EnsureAutoCombatDisabled(IMaaActionContext context)
    {
        if (Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var frameLease))
        {
            using (frameLease)
            {
                var frame = frameLease.Frame;
                if (frame is not null)
                {
                    var autoRes = context.RunRecognition("UtilsOCR", frame, Wave2ActionHelpers.BuildUtilsOcrOverride(AutoCombatToggleRoi, ["ON"]));
                    if (Wave2ActionHelpers.IsRecognitionHit(autoRes))
                    {
                        var box = Wave2ActionHelpers.ExtractHitBox(autoRes);
                        if (Wave2ActionHelpers.IsPositiveRect(box))
                            Wave2ActionHelpers.ClickBox(context, box);
                    }
                }
            }
        }
        _sessions.Update(context.SessionKey, s => s.AutoCombatMode = false);
    }

    private string DetectLangOnce(IMaaActionContext context, MaaRect roi)
    {
        var cached = _sessions.Read(context.SessionKey, s => Wave2ActionHelpers.NormalizeLanguageCode(s.CurrentLang));
        if (DisbandMarkers.ContainsKey(cached))
            return cached;
        return Wave2ActionHelpers.DetectLanguage(context, roi, _sessions);
    }

    private static (string Element, int Rarity, string Weapon) ResolveCharacterInfo(
        JsonObject character,
        TraverseMetadataCatalog metadata)
    {
        var name = ReadString(character["name"]).ToLowerInvariant();
        var elem = ReadString(character["element"]).ToLowerInvariant();
        if (!string.IsNullOrEmpty(elem))
        {
            if (metadata.LowstarEntries.TryGetValue(name, out var byElem) &&
                byElem.TryGetValue(elem, out var entry))
            {
                return (elem, entry.Rarity, entry.Weapon);
            }
            return (elem, 0, "");
        }

        var cid = NormalizeCharacterId(character["id"]);
        if (metadata.CharacterEntries.TryGetValue(name, out var byId) &&
            byId.TryGetValue(cid, out var cEntry))
        {
            return (cEntry.Element, cEntry.Rarity, cEntry.Weapon);
        }
        return ("", 0, "");
    }

    private static string ResolveUiOrDefault(TraverseMetadataCatalog metadata, string section, string key, string fallback)
    {
        var fromUi = metadata.GetUiTemplate(section, key);
        return NormalizeTemplatePath(string.IsNullOrEmpty(fromUi) ? fallback : fromUi);
    }

    private static string ResolveCommunityTemplate(TraverseMetadataCatalog metadata, string community)
        => ResolveUiOrDefault(metadata, "community", community, $"fight/community/community_{community}.png");

    private static string NormalizeTemplatePath(string raw)
    {
        var s = (raw ?? "").Replace('\\', '/').Trim();
        while (s.StartsWith("./", StringComparison.Ordinal))
            s = s[2..];
        foreach (var prefix in new[] { "assets/resource/base/image/", "resource/base/image/", "assets/resource/image/", "resource/image/" })
        {
            if (s.StartsWith(prefix, StringComparison.Ordinal))
                return s[prefix.Length..];
        }
        return s;
    }

    private static bool TryExtractSingleValidBox(MaaRecognitionDetail? reco, out MaaRect box)
    {
        box = default;
        if (reco is null)
            return false;

        if (reco.FilteredResults.Count == 1)
        {
            var b = reco.FilteredResults[0].Box;
            if (IsValidCharacterBox(b))
            {
                box = b;
                return true;
            }
            return false;
        }

        if (reco.FilteredResults.Count == 0 && reco.Hit && reco.Box.HasValue && IsValidCharacterBox(reco.Box.Value))
        {
            box = reco.Box.Value;
            return true;
        }
        return false;
    }

    private static bool IsValidCharacterBox(MaaRect b)
        => b.Width >= 20 && b.Height >= 20 && !(b.X == 0 && b.Y == 0 && b.Width == 1 && b.Height == 1);

    private static bool IsRealNonBlankImage(MaaBgrFrame? frame)
    {
        if (frame is null || frame.Width < 32 || frame.Height < 32 || frame.Channels < 3)
            return false;
        var (_, std, count) = ComputeRegionStats(frame, 0, 0, frame.Width, frame.Height, step: 8);
        return count > 0 && std >= 1.0;
    }

    private static (double Mean, double Std, int Count) ComputeRegionStats(
        MaaBgrFrame frame,
        int x0,
        int y0,
        int w,
        int h,
        int step = 1)
    {
        var rx0 = Math.Clamp(x0, 0, frame.Width);
        var ry0 = Math.Clamp(y0, 0, frame.Height);
        var rx1 = Math.Clamp(x0 + w, rx0, frame.Width);
        var ry1 = Math.Clamp(y0 + h, ry0, frame.Height);
        if (rx1 <= rx0 || ry1 <= ry0)
            return (0.0, 0.0, 0);

        double sum = 0.0;
        double sumSq = 0.0;
        var count = 0;
        var data = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;
        var inc = Math.Max(1, step);

        for (var y = ry0; y < ry1; y += inc)
        {
            var rowOff = y * stride;
            for (var x = rx0; x < rx1; x += inc)
            {
                var off = rowOff + x * ch;
                for (var c = 0; c < 3; c++)
                {
                    var v = data[off + c];
                    sum += v;
                    sumSq += v * v;
                    count++;
                }
            }
        }
        if (count == 0)
            return (0.0, 0.0, 0);
        var mean = sum / count;
        var variance = Math.Max(0.0, sumSq / count - mean * mean);
        return (mean, Math.Sqrt(variance), count);
    }

    private static bool FuzzyContainsToken(string? text, string target)
    {
        var norm = (text ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(norm))
            return false;
        if (norm.Contains(target, StringComparison.Ordinal))
            return true;
        // Tolerance for single-character OCR noise on "SUPPORT" (e.g. "SUPP0RT", "SUPORT")
        if (target == "SUPPORT" && norm.Length is >= 5 and <= 9)
        {
            var matches = 0;
            var j = 0;
            foreach (var ch in norm)
            {
                var idx = target.IndexOf(ch, j);
                if (idx >= 0)
                {
                    matches++;
                    j = idx + 1;
                }
            }
            return (2.0 * matches) / (norm.Length + target.Length) >= 0.8;
        }
        return false;
    }

    private static string NormalizeOcrText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var sb = new StringBuilder(text.Length);
        foreach (var rawCh in text.ToLowerInvariant())
        {
            var ch = rawCh switch
            {
                '編' => '编',
                '隊' => '队',
                '組' => '组',
                '請' => '请',
                '減' => '减',
                '確' => '确',
                '認' => '认',
                '過' => '过',
                '値' => '值',
                _ => rawCh
            };
            if (char.IsWhiteSpace(ch) || ch is '\u3000' or '，' or '。' or ',' or '.' or '！' or '？' or '!' or '：' or ':' or '；' or ';' or '（' or '）' or '(' or ')' or '"' or '\'' or '“' or '”' or '‘' or '’')
                continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static void SafeGoBackHome(IMaaActionContext context)
    {
        try
        {
            if (!context.IsStopping)
                context.RunTask("Global.GoBackToHomePage");
        }
        catch
        {
            // Never propagate cleanup errors.
        }
    }

    private static string BuildTraverseCharOverride(string name, string id, string element, MaaRect roi, bool singleTarget)
    {
        var cp = new JsonObject
        {
            ["name"] = name,
            ["id"] = id,
            ["element"] = element,
            ["roi"] = Wave2ActionHelpers.ToRectArray(roi),
            ["single_target"] = singleTarget
        };
        var root = new JsonObject
        {
            ["TraverseMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["type"] = "Custom",
                    ["param"] = new JsonObject
                    {
                        ["custom_recognition"] = "TraverseMatch",
                        ["custom_recognition_param"] = cp
                    }
                }
            }
        };
        return root.ToJsonString();
    }

    private static string BuildFeatureMatchOverride(string template, MaaRect? roi)
    {
        var paramObj = new JsonObject { ["template"] = template };
        if (roi.HasValue)
            paramObj["roi"] = Wave2ActionHelpers.ToRectArray(roi.Value);
        return new JsonObject
        {
            ["UtilsFeatureMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject { ["param"] = paramObj }
            }
        }.ToJsonString();
    }

    private static string BuildFeatureClickTaskOverride(string template, MaaRect? roi, int? timeoutMs = null)
    {
        var paramObj = new JsonObject { ["template"] = template };
        if (roi.HasValue)
            paramObj["roi"] = Wave2ActionHelpers.ToRectArray(roi.Value);
        var node = new JsonObject
        {
            ["recognition"] = new JsonObject { ["param"] = paramObj },
            ["action"] = new JsonObject { ["type"] = "Click" }
        };
        if (timeoutMs.HasValue)
            node["timeout"] = timeoutMs.Value;
        return new JsonObject { ["UtilsFeatureMatch"] = node }.ToJsonString();
    }

    private static string BuildTemplateClickTaskOverride(string template, MaaRect roi)
    {
        return new JsonObject
        {
            ["UtilsTemplateMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["param"] = new JsonObject
                    {
                        ["roi"] = Wave2ActionHelpers.ToRectArray(roi),
                        ["template"] = template,
                        ["order_by"] = "Score"
                    }
                },
                ["action"] = new JsonObject { ["type"] = "Click" }
            }
        }.ToJsonString();
    }

    private static string ReadString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
            ? jv.GetValue<string>().Trim()
            : "";

    private static int ReadPosInt(JsonNode? node)
    {
        if (node is not JsonValue jv)
            return 0;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return 0;
    }
}
