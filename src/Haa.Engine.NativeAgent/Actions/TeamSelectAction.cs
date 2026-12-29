using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 2A native parity for Python CloseTeamSelect (src/agent/custom/action/team_select.py).
/// Closes the team selection modal safely and waits until the underlying back button is visible.
/// </summary>
public sealed class CloseTeamSelectAction : IMaaCustomAction, IMaaCustomHandlerDependencyProvider
{
    public const string HandlerName = "CloseTeamSelect";
    public string Name => HandlerName;

    public static readonly MaaHandlerDependencyMetadata HandlerDependencies = new(
        RunRecognitionTargets: ["Global.TeamSelectClose", "Global.GoBackToHomePage"]);

    public MaaHandlerDependencyMetadata Dependencies => HandlerDependencies;

    private static readonly int[] ClosePollScheduleMs = [500];

    private readonly NativeTimeoutGuard _timeoutGuard;

    public CloseTeamSelectAction(NativeTimeoutGuard? timeoutGuard = null)
    {
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard();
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

        var succeeded = ExecuteClose(context, param.NodeName, _timeoutGuard, out var timedOut);
        if (succeeded || timedOut)
            _timeoutGuard.StopMonitoring(param.NodeName);
        return succeeded;
    }

    internal static bool ExecuteClose(
        IMaaActionContext context,
        string nodeName,
        NativeTimeoutGuard timeoutGuard,
        out bool timedOut)
    {
        timedOut = false;
        var clicks = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (context.IsStopping)
                return false;
            if (timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return false;
            }

            if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
                return false;

            MaaRecognitionDetail? close;
            bool backHit = false;
            using (imageLease)
            {
                var image = imageLease.Frame;
                if (image is null)
                    return false;

                close = context.RunRecognition("Global.TeamSelectClose", image);
                if (close is null)
                    return false;

                if (!close.Hit)
                {
                    var back = context.RunRecognition("Global.GoBackToHomePage", image);
                    backHit = Wave2ActionHelpers.GetBestResult(back) is not null;
                }
            }

            if (close.Hit)
            {
                if (clicks >= 3)
                    break;
                var box = Wave2ActionHelpers.ExtractHitBox(close);
                if (!Wave2ActionHelpers.ClickBox(context, box))
                    return false;
                clicks++;
            }
            else if (backHit)
            {
                return true;
            }

            if (!Wave2ActionHelpers.SleepProbe(context, attempt, ClosePollScheduleMs))
                return false;
        }

        return false;
    }
}

/// <summary>
/// Wave 2A native parity for Python TeamSelect (src/agent/custom/action/team_select.py).
/// Opens the team modal, scrolls smartly to locate Team N (1..15), selects it, and closes the modal.
/// </summary>
public sealed class TeamSelectAction : IMaaCustomAction, IMaaCustomHandlerDependencyProvider
{
    public const string HandlerName = "TeamSelect";
    public string Name => HandlerName;

    public static readonly MaaHandlerDependencyMetadata HandlerDependencies = new(
        RunTaskTargets: ["Global.GoBackToHomePage"],
        RunRecognitionTargets: ["Global.TeamSelectClose"]);

    public MaaHandlerDependencyMetadata Dependencies => HandlerDependencies;

    public static readonly MaaRect TeamListRoi = new(45, 185, 220, 480);
    public static readonly MaaRect TeamCloseRoi = new(998, 4, 277, 196);
    public static readonly MaaRect TeamBtnRoi = new(298, 0, 145, 85);
    public static readonly MaaRect LoadingRoi = new(9, 572, 522, 148);
    public static readonly MaaRect SupportRankRoi = new(40, 165, 110, 545);

    private static readonly string[] TeamRowExpected = [@"Team\s*\d+", @"TEAM\s*\d+"];
    private static readonly string[] TeamBtnExpected =
    [
        "选择队伍", "队伍选择", "^选择$", "^队伍$",
        "Select Team", "^Select$", "^Team$",
        "選擇隊伍", "^選擇$", "^隊伍$",
        "チーム選択", "チーム", "^選択$", "^チーム$"
    ];
    private static readonly string[] SupportRankExpected = ["RANK", "Rank"];
    private static readonly int[] OpenRetryScheduleMs = [350];
    private static readonly int[] OpenPollScheduleMs = [350, 350, 400];
    private static readonly int[] SwipeSettleScheduleMs = [350];

    private static bool TryParseTeamNumberLabel(ReadOnlySpan<char> text, out int num)
    {
        num = 0;
        for (var i = 0; i <= text.Length - 4; i++)
        {
            if ((text[i] is 't' or 'T') &&
                (text[i + 1] is 'e' or 'E') &&
                (text[i + 2] is 'a' or 'A') &&
                (text[i + 3] is 'm' or 'M'))
            {
                var j = i + 4;
                while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                if (j < text.Length && char.IsAsciiDigit(text[j]))
                {
                    var end = j;
                    while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
                    return int.TryParse(text[j..end], out num);
                }
            }
        }
        return false;
    }

    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Action<string>? _log;

    public TeamSelectAction(NativeTimeoutGuard? timeoutGuard = null, Action<string>? log = null)
    {
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard();
        _log = log;
    }

    public static int ParseTeamNumber(string? rawParam)
    {
        if (string.IsNullOrWhiteSpace(rawParam))
            return 0;

        try
        {
            var node = JsonNode.Parse(rawParam);
            if (node is JsonValue jv)
            {
                if (jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                    return 0;
                if (jv.TryGetValue<int>(out var iv))
                    return iv;
                if (jv.TryGetValue<double>(out var dv))
                    return (int)dv;
                if (jv.TryGetValue<string>(out var sv) && int.TryParse(sv.Trim(), out var parsed))
                    return parsed;
            }
        }
        catch
        {
            if (int.TryParse(rawParam.Trim(), out var iv))
                return iv;
        }

        return 0;
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        if (_timeoutGuard.CheckTimeout(param.NodeName))
        {
            _timeoutGuard.StopMonitoring(param.NodeName);
            SafeGoBackHome(context);
            return false;
        }

        var teamNum = ParseTeamNumber(param.CustomActionParam);
        if (teamNum <= 0 || teamNum > 15)
        {
            _timeoutGuard.StopMonitoring(param.NodeName);
            return true;
        }

        if (!OpenTeamModal(context, param.NodeName, _timeoutGuard, out var openTimedOut))
        {
            if (openTimedOut)
                _timeoutGuard.StopMonitoring(param.NodeName);
            _log?.Invoke($"[TeamSelect] failed to open team modal for Team {teamNum}");
            SafeGoBackHome(context);
            return false;
        }

        const int maxAttempts = 10;
        var seenWindows = new HashSet<string>(StringComparer.Ordinal);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (context.IsStopping)
                return false;
            if (_timeoutGuard.CheckTimeout(param.NodeName))
            {
                _timeoutGuard.StopMonitoring(param.NodeName);
                SafeGoBackHome(context);
                return false;
            }

            if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var frameLease))
            {
                SafeGoBackHome(context);
                return false;
            }

            MaaRecognitionDetail? teamList;
            using (frameLease)
            {
                var frame = frameLease.Frame;
                if (frame is null)
                {
                    SafeGoBackHome(context);
                    return false;
                }

                teamList = context.RunRecognition(
                    "UtilsOCR",
                    frame,
                    Wave2ActionHelpers.BuildUtilsOcrOverride(TeamListRoi, TeamRowExpected));
            }

            var visibleNums = new List<int>();
            MaaOcrItem? targetRow = null;

            foreach (var row in teamList?.FilteredResults ?? [])
            {
                if (!TryParseTeamNumberLabel((row.Text ?? "").Trim(), out var num))
                    continue;

                visibleNums.Add(num);
                if (num == teamNum)
                {
                    targetRow = row;
                    break;
                }
            }

            if (targetRow is not null && Wave2ActionHelpers.IsPositiveRect(targetRow.Box))
            {
                var tx = Math.Min(1180, targetRow.Box.X + 1000);
                var ty = targetRow.Box.Y + Math.Max(10, targetRow.Box.Height / 2);
                var clickBox = new MaaRect(tx, ty, 60, 30);

                if (!Wave2ActionHelpers.ClickBox(context, clickBox))
                {
                    SafeGoBackHome(context);
                    return false;
                }

                if (!CloseTeamSelectAction.ExecuteClose(context, param.NodeName, _timeoutGuard, out var closeTimedOut))
                {
                    if (closeTimedOut || _timeoutGuard.CheckTimeout(param.NodeName))
                        _timeoutGuard.StopMonitoring(param.NodeName);
                    SafeGoBackHome(context);
                    return false;
                }

                _timeoutGuard.StopMonitoring(param.NodeName);
                return true;
            }

            var sortedUnique = visibleNums.Distinct().OrderBy(n => n).ToList();
            var windowSig = string.Join(",", sortedUnique);
            var scrollUp = sortedUnique.Count > 0 && sortedUnique[0] > teamNum;

            if (!string.IsNullOrEmpty(windowSig) && seenWindows.Contains(windowSig) && seenWindows.Count >= 2)
                break;
            if (!string.IsNullOrEmpty(windowSig))
                seenWindows.Add(windowSig);

            var begin = scrollUp ? new MaaRect(450, 220, 10, 10) : new MaaRect(450, 560, 10, 10);
            var end = scrollUp ? new MaaRect(450, 560, 10, 10) : new MaaRect(450, 220, 10, 10);

            context.RunAction(
                "UtilsSwipe",
                TeamListRoi,
                "",
                Wave2ActionHelpers.BuildUtilsSwipeOverride(begin, end, includeActionType: true));

            if (!Wave2ActionHelpers.SleepProbe(context, 0, SwipeSettleScheduleMs))
                return false;
        }

        _log?.Invoke($"[TeamSelect] Team {teamNum} not found after {maxAttempts} attempts");
        SafeGoBackHome(context);
        return false;
    }

    private static (bool Open, PooledFrameLease FrameLease) IsTeamModalOpen(IMaaActionContext context)
    {
        if (!Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var imageLease))
            return (false, default);

        try
        {
            var image = imageLease.Frame;
            if (image is null)
            {
                imageLease.Dispose();
                return (false, default);
            }

            var closeRes = context.RunRecognition("Global.TeamSelectClose", image);
            if (closeRes is not null && closeRes.Hit)
                return (true, imageLease);

            var xRes = context.RunRecognition(
                "UtilsTemplateMatch",
                image,
                Wave2ActionHelpers.BuildUtilsTemplateMatchOverride("fight/team_exist.png", 0.8, TeamCloseRoi));
            if (Wave2ActionHelpers.IsRecognitionHit(xRes))
                return (true, imageLease);

            var rowRes = context.RunRecognition(
                "UtilsOCR",
                image,
                Wave2ActionHelpers.BuildUtilsOcrOverride(TeamListRoi, TeamRowExpected));
            if (rowRes is not null)
            {
                foreach (var r in rowRes.FilteredResults)
                {
                    if (TryParseTeamNumberLabel(r.Text ?? "", out _))
                        return (true, imageLease);
                }
            }

            return (false, imageLease);
        }
        catch
        {
            imageLease.Dispose();
            throw;
        }
    }

    private static bool OpenTeamModal(
        IMaaActionContext context,
        string nodeName,
        NativeTimeoutGuard timeoutGuard,
        out bool timedOut)
    {
        timedOut = false;
        if (timeoutGuard.CheckTimeout(nodeName))
        {
            timedOut = true;
            return false;
        }

        var (alreadyOpen, imageLease) = IsTeamModalOpen(context);
        bool hadRealImage;
        try
        {
            if (alreadyOpen)
                return true;

            hadRealImage = Wave2ActionHelpers.IsRealImage(imageLease.Frame);
            if (hadRealImage)
            {
                for (var waitIdx = 0; waitIdx < 4; waitIdx++)
                {
                    if (context.IsStopping)
                        return false;
                    if (timeoutGuard.CheckTimeout(nodeName))
                    {
                        timedOut = true;
                        return false;
                    }

                    var loadRes = context.RunRecognition(
                        "UtilsOCR",
                        imageLease.Frame!,
                        Wave2ActionHelpers.BuildUtilsOcrOverride(LoadingRoi, ["LOADING"]));
                    if (Wave2ActionHelpers.GetBestResult(loadRes) is null)
                        break;
                    imageLease.Dispose();
                    if (!Wave2ActionHelpers.SleepProbe(context, waitIdx))
                        return false;
                    (alreadyOpen, imageLease) = IsTeamModalOpen(context);
                    hadRealImage = Wave2ActionHelpers.IsRealImage(imageLease.Frame);
                    if (alreadyOpen)
                        return true;
                    if (!hadRealImage)
                        break;
                }
            }
        }
        finally
        {
            imageLease.Dispose();
        }

        for (var clickTry = 0; clickTry < 2; clickTry++)
        {
            if (context.IsStopping)
                return false;
            if (timeoutGuard.CheckTimeout(nodeName))
            {
                timedOut = true;
                return false;
            }

            var openedBtn = context.RunTask(
                "UtilsOCR",
                Wave2ActionHelpers.BuildUtilsOcrClickTaskOverride(TeamBtnRoi, TeamBtnExpected, timeoutMs: 8000));

            if (!openedBtn)
            {
                if (hadRealImage)
                {
                    if (Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var curLease))
                    {
                        using (curLease)
                        {
                            var curImg = curLease.Frame;
                            if (curImg is not null)
                            {
                                var rankRes = context.RunRecognition(
                                    "UtilsOCR",
                                    curImg,
                                    Wave2ActionHelpers.BuildUtilsOcrOverride(SupportRankRoi, SupportRankExpected));
                                if (Wave2ActionHelpers.GetBestResult(rankRes) is not null)
                                    return false;
                            }
                        }
                    }
                }
                if (!Wave2ActionHelpers.SleepProbe(context, clickTry, OpenRetryScheduleMs))
                    return false;
                continue;
            }

            for (var pollIdx = 0; pollIdx < 5; pollIdx++)
            {
                if (context.IsStopping)
                    return false;
                if (timeoutGuard.CheckTimeout(nodeName))
                {
                    timedOut = true;
                    return false;
                }
                if (!Wave2ActionHelpers.SleepProbe(context, pollIdx, OpenPollScheduleMs))
                    return false;
                var (opened, pollLease) = IsTeamModalOpen(context);
                pollLease.Dispose();
                if (opened)
                    return true;
            }
        }

        return false;
    }

    private static void SafeGoBackHome(IMaaActionContext context)
    {
        try
        {
            if (context.IsStopping)
                return;
            context.RunTask("Global.GoBackToHomePage");
        }
        catch
        {
            // Never let cleanup errors mask primary failure.
        }
    }
}
