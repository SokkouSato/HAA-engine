using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 2A native parity for Python GoBack (src/agent/custom/action/go_back.py).
/// Drives a deterministic state machine to return safely to the homepage while guarding
/// against homepage announcement clicks and Transient Stone revive prompts.
/// </summary>
public sealed class GoBackAction : IMaaCustomAction, IMaaCustomHandlerDependencyProvider
{
    public const string HandlerName = "GoBack";
    public string Name => HandlerName;

    public static readonly MaaHandlerDependencyMetadata HandlerDependencies = new(
        OptionalRunTargets:
        [
            "Global.LoginReward.Ok",
            "Global.LoginReward",
            "Global.LoginReward.Header",
            "Global.AnnouncementShutdown",
            "Global.AnnouncementWebClose",
            "Global.AnnouncementListCollapse",
            "Global.NetworkError",
            "Global.GetRidOfNetworkError",
            "Global.GoHomePage",
            "Global.AutoCombat.FirstClearBonus",
            "Global.AutoCombat.FirstClearExit",
            "Global.AutoCombat.BackSupport"
        ]);

    public MaaHandlerDependencyMetadata Dependencies => HandlerDependencies;

    public static readonly MaaRect BackRoi = new(4, 12, 185, 88);
    public static readonly MaaRect LoadingRoi = new(9, 572, 522, 148);
    public static readonly MaaRect HomepageIconRoi = new(757, 604, 92, 83);

    public const int HomepageYellowMinPixels = 100;
    public const int MaxBackClicks = 15;
    public const int MaxModalDismissAttempts = 8;
    public const int MaxSettleRechecks = 2;
    public const int PostClickSettleMs = 600;
    public const int ReconfirmSettleMs = 250;
    public const int BlankTransitionRecheckMs = 350;

    private static readonly string[] AnnouncementKeywords = ["公告", "お知らせ", "notice", "news"];
    private static readonly string[] ReviveGuardKeywords = ["复活", "復活", "转光石", "轉光石", "転光石", "transient", "stone"];

    private static readonly string[] DefeatPromptExpected =
    [
        "全队已被打倒", "全隊已被打倒", "已被打倒", "全滅しました",
        @"GAME\s*OVER", "DEFEAT", "转光石", "轉光石", "転光石",
        @"Transient\s*Stone", "复活", "復活"
    ];

    private static readonly string[] DefeatRetreatExpected =
    [
        @"撤退.*", @"放弃.*", @"放棄.*", @"リタイア.*",
        @"あきらめる.*", @"Give\s*Up.*", @"Retire.*", @"Quit.*"
    ];

    private static readonly string[] SettlementReturnExpected =
    [
        "回任务画面", "回任務畫面", "返回任务画面", "クエスト画面",
        "クエスト一覧へ", @"Return\s*to\s*Quests?", @"To\s*Quests?"
    ];

    private static readonly string[] TouchScreenExpected =
    [
        "TOUCH SCREEN", "TOUCHSCREEN", "TOUCH"
    ];

    private static readonly string[] GenericDismissExpected =
    [
        "^关闭$", "^關閉$", "^閉じる$", "^CLOSE$", "^Close$",
        "^取消$", "^Cancel$", "^继续$", "^繼續$", "^Continue$"
    ];

    private static readonly string[] ModalRecoveryNodes =
    [
        "Global.LoginReward.Ok",
        "Global.LoginReward",
        "Global.LoginReward.Header",
        "Global.AnnouncementShutdown",
        "Global.AnnouncementWebClose",
        "Global.AnnouncementListCollapse",
        "Global.NetworkError",
        "Global.GoHomePage"
    ];

    private static readonly string[] CombatExitRecoveryNodes =
    [
        "Global.AutoCombat.FirstClearBonus",
        "Global.AutoCombat.FirstClearExit",
        "Global.AutoCombat.BackSupport"
    ];

    private enum GoBackState
    {
        CaptureAndInspect,
        WaitLoading,
        ReconfirmAndClickBack,
        DismissModal,
        SettleRecheck,
        Succeeded,
        Failed
    }

    private readonly NativeTimeoutGuard _timeoutGuard;
    private readonly Action<string>? _log;

    public GoBackAction(NativeTimeoutGuard? timeoutGuard = null, Action<string>? log = null)
    {
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard();
        _log = log;
    }

    public static bool IsRealImage(MaaBgrFrame? frame)
        => frame is not null && frame.Width >= 100 && frame.Height >= 100 && frame.Channels >= 3;

    public static bool IsHomepageFrame(MaaBgrFrame? frame)
    {
        if (!IsRealImage(frame) || frame is null)
            return false;

        var imgW = frame.Width;
        var imgH = frame.Height;
        var x1 = Math.Max(0, HomepageIconRoi.X * imgW / 1280);
        var y1 = Math.Max(0, HomepageIconRoi.Y * imgH / 720);
        var x2 = Math.Min(imgW, (HomepageIconRoi.X + HomepageIconRoi.Width) * imgW / 1280);
        var y2 = Math.Min(imgH, (HomepageIconRoi.Y + HomepageIconRoi.Height) * imgH / 720);
        if (x2 <= x1 || y2 <= y1)
            return false;

        var minPixels = Math.Max(40, (int)((long)HomepageYellowMinPixels * imgW * imgH / (1280L * 720L)));
        var data = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;
        var count = 0;

        for (var y = y1; y < y2; y++)
        {
            var row = y * stride;
            for (var x = x1; x < x2; x++)
            {
                var idx = row + x * ch;
                var b = data[idx];
                var g = data[idx + 1];
                var r = data[idx + 2];
                if (r >= 240 && g >= 230 && b <= 20)
                {
                    count++;
                    if (count >= minPixels)
                        return true;
                }
            }
        }

        return false;
    }

    public static bool IsValidBackHit(MaaRecognitionDetail? backRes)
    {
        var best = Wave2ActionHelpers.GetBestResult(backRes);
        if (best is null)
            return false;

        var box = best.Box;
        if (box.Width <= 0 || box.Height <= 0)
            return false;

        var cx = box.X + box.Width / 2.0;
        var cy = box.Y + box.Height / 2.0;
        if (cx < 0.0 || cx > 200.0 || cy < 0.0 || cy > 110.0)
            return false;

        if (!string.IsNullOrWhiteSpace(best.Text))
        {
            var low = best.Text.Trim().ToLowerInvariant();
            foreach (var kw in AnnouncementKeywords)
            {
                if (low.Contains(kw, StringComparison.Ordinal))
                    return false;
            }
        }

        return true;
    }

    public static bool ContainsReviveKeyword(string? text)
    {
        var low = (text ?? "").Trim().ToLowerInvariant();
        foreach (var kw in ReviveGuardKeywords)
        {
            if (low.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static IReadOnlyList<string> ParseExpected(string? rawParam)
    {
        if (string.IsNullOrWhiteSpace(rawParam))
            return ["返回"];

        try
        {
            var parsed = JsonNode.Parse(rawParam);
            if (parsed is JsonArray arr)
            {
                var list = new List<string>();
                foreach (var el in arr)
                {
                    if (el is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
                    {
                        var s = jv.GetValue<string>();
                        if (!string.IsNullOrEmpty(s))
                            list.Add(s);
                    }
                }
                return list.Count > 0 ? list : ["返回"];
            }
            if (parsed is JsonValue strVal && strVal.GetValueKind() == JsonValueKind.String)
            {
                var s = strVal.GetValue<string>();
                return string.IsNullOrWhiteSpace(s) ? ["返回"] : [s];
            }
        }
        catch
        {
            // Fallback to raw trimmed text.
        }

        var trimmed = rawParam.Trim().Trim('"');
        return string.IsNullOrEmpty(trimmed) ? ["返回"] : [trimmed];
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

        var expected = ParseExpected(param.CustomActionParam);
        var state = GoBackState.CaptureAndInspect;
        var clicks = 0;
        var probeAttempt = 0;
        var modalAttempts = 0;
        var settleRechecks = 0;
        var timedOut = false;
        var realImg = false;
        MaaRecognitionDetail? pendingBackRes = null;
        PooledFrameLease currentLease = default;

        try
        {
            while (state is not (GoBackState.Succeeded or GoBackState.Failed))
            {
                if (state == GoBackState.CaptureAndInspect)
                {
                    currentLease.Dispose();

                    if (clicks >= MaxBackClicks)
                    {
                        _log?.Invoke("[GoBack] exceeded max back clicks");
                        state = GoBackState.Failed;
                        continue;
                    }
                    if (context.IsStopping)
                    {
                        state = GoBackState.Failed;
                        continue;
                    }
                    if (_timeoutGuard.CheckTimeout(param.NodeName))
                    {
                        timedOut = true;
                        state = GoBackState.Failed;
                        continue;
                    }

                    Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out currentLease);
                    var currentImage = currentLease.Frame;
                    realImg = IsRealImage(currentImage);

                    if (realImg)
                    {
                        if (IsHomepageFrame(currentImage))
                        {
                            currentLease.Dispose();
                            state = GoBackState.Succeeded;
                            continue;
                        }

                        var loadingRes = RecognizeLoading(context, currentImage!);
                        if (Wave2ActionHelpers.GetBestResult(loadingRes) is not null)
                        {
                            currentLease.Dispose();
                            state = GoBackState.WaitLoading;
                            continue;
                        }

                        var backRes = RecognizeBack(context, currentImage!, expected);
                        if (IsValidBackHit(backRes))
                        {
                            currentLease.Dispose();
                            pendingBackRes = backRes;
                            state = GoBackState.ReconfirmAndClickBack;
                            continue;
                        }

                        if (modalAttempts < MaxModalDismissAttempts)
                        {
                            state = GoBackState.DismissModal;
                        }
                        else
                        {
                            currentLease.Dispose();
                            state = GoBackState.SettleRecheck;
                        }
                        continue;
                    }

                    // Synthetic / small-frame path (unit test compatibility matching go_back.py)
                    var syntheticFrame = currentImage ?? new MaaBgrFrame(new byte[3], 1, 1, 3);
                    var synthBack = RecognizeBack(context, syntheticFrame, expected);
                    if (IsValidBackHit(synthBack))
                    {
                        currentLease.Dispose();
                        pendingBackRes = synthBack;
                        state = GoBackState.ReconfirmAndClickBack;
                        continue;
                    }

                    var synthLoading = RecognizeLoading(context, syntheticFrame);
                    currentLease.Dispose();
                    if (Wave2ActionHelpers.GetBestResult(synthLoading) is not null)
                    {
                        state = GoBackState.WaitLoading;
                        continue;
                    }

                    state = GoBackState.Succeeded;
                    continue;
                }

                if (state == GoBackState.WaitLoading)
                {
                    if (!Wave2ActionHelpers.SleepProbe(context, probeAttempt))
                    {
                        state = GoBackState.Failed;
                        continue;
                    }
                    probeAttempt++;
                    settleRechecks = 0;
                    state = GoBackState.CaptureAndInspect;
                    continue;
                }

                if (state == GoBackState.ReconfirmAndClickBack)
                {
                    var backRes = pendingBackRes;
                    pendingBackRes = null;

                    if (realImg)
                    {
                        if (!Wave2ActionHelpers.SleepStoppableMs(context, ReconfirmSettleMs))
                        {
                            state = GoBackState.Failed;
                            continue;
                        }
                        Wave2ActionHelpers.TryCaptureScreenOrCachedPooled(context, out var confirmLease);
                        using (confirmLease)
                        {
                            var confirmImage = confirmLease.Frame;
                            if (IsHomepageFrame(confirmImage))
                            {
                                state = GoBackState.Succeeded;
                                continue;
                            }
                            if (confirmImage is not null)
                            {
                                var confirmLoading = RecognizeLoading(context, confirmImage);
                                if (Wave2ActionHelpers.GetBestResult(confirmLoading) is not null)
                                {
                                    state = GoBackState.WaitLoading;
                                    continue;
                                }
                                var confirmBack = RecognizeBack(context, confirmImage, expected);
                                if (!IsValidBackHit(confirmBack))
                                {
                                    settleRechecks = 0;
                                    state = GoBackState.CaptureAndInspect;
                                    continue;
                                }
                                backRes = confirmBack;
                            }
                        }
                    }

                    var clickBox = Wave2ActionHelpers.ExtractHitBox(backRes);
                    if (!Wave2ActionHelpers.ClickBox(context, clickBox))
                    {
                        state = GoBackState.Failed;
                        continue;
                    }

                    clicks++;
                    probeAttempt = 0;
                    settleRechecks = 0;
                    if (realImg && !Wave2ActionHelpers.SleepStoppableMs(context, PostClickSettleMs))
                    {
                        state = GoBackState.Failed;
                        continue;
                    }
                    state = GoBackState.CaptureAndInspect;
                    continue;
                }

                if (state == GoBackState.DismissModal)
                {
                    var (matchedNode, dismissed) = DismissKnownModal(context, currentLease.Frame!);
                    currentLease.Dispose();
                    if (matchedNode is not null)
                    {
                        modalAttempts++;
                        if (dismissed)
                        {
                            probeAttempt = 0;
                            settleRechecks = 0;
                            if (!Wave2ActionHelpers.SleepStoppableMs(context, PostClickSettleMs))
                            {
                                state = GoBackState.Failed;
                                continue;
                            }
                            state = GoBackState.CaptureAndInspect;
                            continue;
                        }
                    }
                    state = GoBackState.SettleRecheck;
                    continue;
                }

                if (state == GoBackState.SettleRecheck)
                {
                    if (settleRechecks < MaxSettleRechecks)
                    {
                        settleRechecks++;
                        if (!Wave2ActionHelpers.SleepStoppableMs(context, BlankTransitionRecheckMs))
                        {
                            state = GoBackState.Failed;
                            continue;
                        }
                        state = GoBackState.CaptureAndInspect;
                    }
                    else
                    {
                        state = GoBackState.Failed;
                    }
                }
            }
        }
        finally
        {
            currentLease.Dispose();
        }

        var succeeded = state == GoBackState.Succeeded;
        if (succeeded || timedOut)
            _timeoutGuard.StopMonitoring(param.NodeName);
        return succeeded;
    }

    private static MaaRecognitionDetail? RecognizeBack(IMaaActionContext context, MaaBgrFrame image, IReadOnlyList<string> expected)
        => context.RunRecognition("UtilsOCR", image, Wave2ActionHelpers.BuildUtilsOcrOverride(BackRoi, expected));

    private static MaaRecognitionDetail? RecognizeLoading(IMaaActionContext context, MaaBgrFrame image)
        => context.RunRecognition("UtilsOCR", image, Wave2ActionHelpers.BuildUtilsOcrOverride(LoadingRoi, ["LOADING"]));

    private static MaaRecognitionDetail? OcrBox(IMaaActionContext context, MaaBgrFrame image, MaaRect roi, IReadOnlyList<string> expected)
        => context.RunRecognition("UtilsOCR", image, Wave2ActionHelpers.BuildUtilsOcrOverride(roi, expected));

    private (string? Node, bool Dismissed) DismissKnownModal(IMaaActionContext context, MaaBgrFrame image)
    {
        foreach (var nodeName in ModalRecoveryNodes)
        {
            if (context.IsStopping)
                return (null, false);

            var rec = context.RunRecognition(nodeName, image);
            if (!Wave2ActionHelpers.IsRecognitionHit(rec))
                continue;

            if (string.Equals(nodeName, "Global.NetworkError", StringComparison.Ordinal))
            {
                var closeRes = context.RunRecognition("Global.GetRidOfNetworkError", image);
                if (Wave2ActionHelpers.IsRecognitionHit(closeRes))
                {
                    var ok = context.RunAction("Global.GetRidOfNetworkError", Wave2ActionHelpers.ExtractHitBox(closeRes));
                    return (nodeName, ok);
                }
                return (nodeName, context.RunTask("Global.GetRidOfNetworkError"));
            }

            var actOk = context.RunAction(nodeName, Wave2ActionHelpers.ExtractHitBox(rec));
            return (nodeName, actOk);
        }

        return RecoverNonHomePage(context, image);
    }

    private (string? Node, bool Dismissed) RecoverNonHomePage(IMaaActionContext context, MaaBgrFrame image)
    {
        // 1. Defeat / Transient Stone revive prompt: NEVER spend stones, only click safe retreat.
        var defeatPrompt = OcrBox(context, image, new MaaRect(120, 80, 1040, 420), DefeatPromptExpected);
        if (Wave2ActionHelpers.GetBestResult(defeatPrompt) is not null)
        {
            var retreatRes = OcrBox(context, image, new MaaRect(160, 280, 960, 400), DefeatRetreatExpected);
            var bestRetreat = Wave2ActionHelpers.GetBestResult(retreatRes);
            if (bestRetreat is not null && Wave2ActionHelpers.IsPositiveRect(bestRetreat.Box) && !ContainsReviveKeyword(bestRetreat.Text))
            {
                _log?.Invoke($"[GoBack] defeat prompt detected, clicking safe retreat: {bestRetreat.Text}");
                return ("GoBack.DefeatRetreat", Wave2ActionHelpers.ClickBox(context, bestRetreat.Box));
            }
            _log?.Invoke("[GoBack] revive prompt detected without safe retreat button; refusing to click");
            return (null, false);
        }

        // 2. Settlement return button (never click rematch)
        var settlementRes = OcrBox(context, image, new MaaRect(960, 540, 320, 180), SettlementReturnExpected);
        var bestSettle = Wave2ActionHelpers.GetBestResult(settlementRes);
        if (bestSettle is not null && Wave2ActionHelpers.IsPositiveRect(bestSettle.Box))
            return ("GoBack.SettlementReturn", Wave2ActionHelpers.ClickBox(context, bestSettle.Box));

        // 3. TOUCH SCREEN transition
        var touchRes = OcrBox(context, image, new MaaRect(380, 610, 520, 110), TouchScreenExpected);
        var bestTouch = Wave2ActionHelpers.GetBestResult(touchRes);
        if (bestTouch is not null && Wave2ActionHelpers.IsPositiveRect(bestTouch.Box))
            return ("GoBack.TouchScreen", Wave2ActionHelpers.ClickBox(context, bestTouch.Box));

        // 4. First-clear / friend-request combat exit nodes
        foreach (var nodeName in CombatExitRecoveryNodes)
        {
            if (context.IsStopping)
                return (null, false);
            var rec = context.RunRecognition(nodeName, image);
            if (!Wave2ActionHelpers.IsRecognitionHit(rec))
                continue;
            return (nodeName, context.RunAction(nodeName, Wave2ActionHelpers.ExtractHitBox(rec)));
        }

        // 5. Generic close/cancel/continue modal (after revive guard)
        var dismissRes = OcrBox(context, image, new MaaRect(160, 340, 960, 340), GenericDismissExpected);
        var bestDismiss = Wave2ActionHelpers.GetBestResult(dismissRes);
        if (bestDismiss is not null && Wave2ActionHelpers.IsPositiveRect(bestDismiss.Box) && !ContainsReviveKeyword(bestDismiss.Text))
            return ("GoBack.GenericDismiss", Wave2ActionHelpers.ClickBox(context, bestDismiss.Box));

        return (null, false);
    }
}
