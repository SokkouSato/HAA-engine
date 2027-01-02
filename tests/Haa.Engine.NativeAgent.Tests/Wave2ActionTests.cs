using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;

namespace Haa.Engine.NativeAgent.Tests;

internal sealed class ScriptedRecognitionEntry(
    string Entry,
    int? RoiX,
    bool Hit,
    MaaRect? Box,
    IReadOnlyList<MaaOcrItem> FilteredResults,
    IReadOnlyList<MaaOcrItem> AllResults,
    bool Sticky = false)
{
    public string Entry { get; } = Entry;
    public int? RoiX { get; } = RoiX;
    public bool Hit { get; } = Hit;
    public MaaRect? Box { get; } = Box;
    public IReadOnlyList<MaaOcrItem> FilteredResults { get; } = FilteredResults;
    public IReadOnlyList<MaaOcrItem> AllResults { get; } = AllResults;
    public bool Sticky { get; } = Sticky;
    public bool Consumed { get; set; }
}

internal sealed class ScriptedWave2ActionContext : IMaaActionContext
{
    public string SessionKey { get; set; } = "wave2-test-session";
    public bool IsStopping { get; set; }
    public List<MaaBgrFrame> Frames { get; } = [];
    public int FrameCursor { get; private set; }
    public MaaBgrFrame? LastFrame { get; private set; }
    public Dictionary<string, string> NodeData { get; } = new(StringComparer.Ordinal);
    public List<ScriptedRecognitionEntry> ScriptedRecognitions { get; } = [];
    public Dictionary<string, bool> ActionResults { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, bool> TaskResults { get; } = new(StringComparer.Ordinal);
    public List<MaaRect> ClickedBoxes { get; } = [];
    public List<(int X, int Y)> ClickedPoints { get; } = [];
    public List<string> ExecutedActions { get; } = [];
    public List<string> ExecutedTasks { get; } = [];
    public List<(string Entry, string OverrideJson)> ExecutedTaskCalls { get; } = [];
    public List<int> Sleeps { get; } = [];
    public Func<string, MaaBgrFrame, string, MaaRecognitionDetail?>? OnRunRecognition { get; set; }
    public Action<string>? OnRunAction { get; set; }

    public static MaaBgrFrame CreateFrame(string preset)
    {
        return preset switch
        {
            "small" => new MaaBgrFrame(new byte[3], 1, 1, 3),
            "homepage_yellow" => CreateHomepageYellowFrame(),
            "blank_720p" => new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3),
            "bright_menu_720p" => Wave3ActionTests.CreateBrightMenuFrame(),
            "dim_menu_720p" => Wave3ActionTests.CreateDimMenuFrame(),
            "settlement_720p" => Wave3ActionTests.CreateSettlementFrameWithLootPixels(),
            _ => throw new ArgumentException($"Unknown frame preset '{preset}'.", nameof(preset))
        };
    }

    public static MaaBgrFrame CreateHomepageYellowFrame()
    {
        var data = new byte[1280 * 720 * 3];
        // Fill a 30x30 patch inside HOMEPAGE_ICON_ROI (757..849, 604..687) with BGR=(0, 240, 250)
        for (var y = 620; y < 650; y++)
        {
            for (var x = 780; x < 810; x++)
            {
                var idx = (y * 1280 + x) * 3;
                data[idx] = 0;       // B
                data[idx + 1] = 240; // G
                data[idx + 2] = 250; // R
            }
        }
        return new MaaBgrFrame(data, 1280, 720, 3);
    }

    public bool RunTask(string entry, string pipelineOverrideJson = "{}")
    {
        ExecutedTasks.Add(entry);
        ExecutedTaskCalls.Add((entry, pipelineOverrideJson));
        return TaskResults.TryGetValue(entry, out var result) ? result : true;
    }

    public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}")
    {
        if (OnRunRecognition is not null)
            return OnRunRecognition(entry, frame, pipelineOverrideJson);

        var roiX = TryExtractRoiX(pipelineOverrideJson);
        foreach (var item in ScriptedRecognitions)
        {
            if (item.Consumed && !item.Sticky)
                continue;
            if (!string.Equals(item.Entry, entry, StringComparison.Ordinal))
                continue;
            if (item.RoiX.HasValue && roiX.HasValue && item.RoiX.Value != roiX.Value)
                continue;
            if (item.RoiX.HasValue && !roiX.HasValue)
                continue;

            item.Consumed = true;
            var all = item.AllResults.Count > 0 ? item.AllResults : item.FilteredResults;
            var box = item.Box ?? (item.FilteredResults.Count > 0 ? item.FilteredResults[0].Box : (MaaRect?)null);
            return new MaaRecognitionDetail(1, entry, "OCR", item.Hit, box, "{}", item.FilteredResults, all);
        }

        return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
    }

    public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}")
    {
        ExecutedActions.Add(entry);
        if (string.Equals(entry, "UtilsClick", StringComparison.Ordinal))
            ClickedBoxes.Add(box);
        OnRunAction?.Invoke(entry);
        return ActionResults.TryGetValue(entry, out var result) ? result : true;
    }

    public string? GetNodeDataJson(string nodeName) => NodeData.TryGetValue(nodeName, out var json) ? json : null;

    public MaaBgrFrame? GetCachedImage()
    {
        if (LastFrame is not null)
            return LastFrame;
        return Frames.Count > 0 ? Frames[0] : null;
    }

    public MaaBgrFrame? CaptureScreen()
    {
        if (Frames.Count == 0)
            return LastFrame;
        var idx = Math.Min(FrameCursor, Frames.Count - 1);
        FrameCursor++;
        LastFrame = Frames[idx];
        return LastFrame;
    }

    public bool Click(int x, int y, int contact = 0, int pressure = 1)
    {
        ClickedPoints.Add((x, y));
        return true;
    }
    public bool TouchDown(int contact, int x, int y, int pressure = 1) => true;
    public bool TouchMove(int contact, int x, int y, int pressure = 1) => true;
    public bool TouchUp(int contact) => true;
    public MaaRecognitionDetail? GetRecognitionDetail(long recoId) => null;
    public void SleepMs(int milliseconds) => Sleeps.Add(milliseconds);

    private static int? TryExtractRoiX(string? overrideJson)
    {
        if (string.IsNullOrWhiteSpace(overrideJson))
            return null;
        try
        {
            if (JsonNode.Parse(overrideJson) is not JsonObject root)
                return null;
            foreach (var (_, node) in root)
            {
                if (node is JsonObject nodeObj &&
                    nodeObj["recognition"] is JsonObject recoObj &&
                    recoObj["param"] is JsonObject paramObj &&
                    paramObj["roi"] is JsonArray roiArr &&
                    roiArr.Count >= 1 &&
                    roiArr[0] is JsonValue xVal &&
                    xVal.TryGetValue<int>(out var x))
                {
                    return x;
                }
            }
        }
        catch
        {
            // Ignore non-JSON overrides.
        }
        return null;
    }
}

internal static class Wave2ActionTests
{
    public static Task TestGoBackActionAsync()
    {
        var action = new GoBackAction();
        Assert.Equal("GoBack", action.Name);

        // 1. Homepage yellow icon detection (1280x720) succeeds immediately with 0 clicks
        var homeFrame = ScriptedWave2ActionContext.CreateHomepageYellowFrame();
        Assert.True(GoBackAction.IsHomepageFrame(homeFrame));
        Assert.False(GoBackAction.IsHomepageFrame(new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3)));

        var ctxHome = new ScriptedWave2ActionContext();
        ctxHome.Frames.Add(homeFrame);
        Assert.True(action.Run(ctxHome, new MaaActionParam(1, "Global.GoBackToHomePage", "GoBack", "\"返回\"", 0, default)));
        Assert.Equal(0, ctxHome.ClickedBoxes.Count);

        // 2. Announcement banner keyword in top-left ROI MUST be rejected by IsValidBackHit
        var announceDetail = new MaaRecognitionDetail(1, "UtilsOCR", "OCR", true, new MaaRect(10, 20, 120, 40), "{}",
            [new MaaOcrItem("最新公告", new MaaRect(10, 20, 120, 40), 0.99)], []);
        Assert.False(GoBackAction.IsValidBackHit(announceDetail));

        var validBackDetail = new MaaRecognitionDetail(1, "UtilsOCR", "OCR", true, new MaaRect(15, 20, 90, 40), "{}",
            [new MaaOcrItem("返回", new MaaRect(15, 20, 90, 40), 0.97)], []);
        Assert.True(GoBackAction.IsValidBackHit(validBackDetail));

        // 3. Defeat / Transient Stone revive prompt WITHOUT retreat button MUST refuse to click (0 stone spend!)
        var ctxRevive = new ScriptedWave2ActionContext();
        ctxRevive.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        ctxRevive.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 120, true, new MaaRect(400, 150, 240, 50),
            [new MaaOcrItem("使用转光石复活", new MaaRect(400, 150, 240, 50), 0.96)], [], Sticky: true));
        Assert.False(action.Run(ctxRevive, new MaaActionParam(2, "Global.GoBackToHomePage", "GoBack", "\"返回\"", 0, default)));
        Assert.Equal(0, ctxRevive.ClickedBoxes.Count);

        // 4. TOCTOU reconfirm: initial frame shows Back, confirm frame reaches homepage -> succeeds without clicking!
        var ctxToctou = new ScriptedWave2ActionContext();
        ctxToctou.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        ctxToctou.Frames.Add(homeFrame);
        ctxToctou.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 4, true, new MaaRect(20, 20, 80, 40),
            [new MaaOcrItem("返回", new MaaRect(20, 20, 80, 40), 0.96)], []));
        Assert.True(action.Run(ctxToctou, new MaaActionParam(3, "Global.GoBackToHomePage", "GoBack", "\"返回\"", 0, default)));
        Assert.Equal(0, ctxToctou.ClickedBoxes.Count);
        Assert.True(ctxToctou.Sleeps.Contains(GoBackAction.ReconfirmSettleMs));

        // 5. Global.NetworkError modal recovery invokes Global.GetRidOfNetworkError
        var ctxNet = new ScriptedWave2ActionContext();
        ctxNet.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        ctxNet.Frames.Add(homeFrame);
        ctxNet.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "Global.NetworkError", null, true, new MaaRect(300, 200, 200, 80), [], []));
        ctxNet.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "Global.GetRidOfNetworkError", null, true, new MaaRect(500, 450, 120, 40), [], []));
        Assert.True(action.Run(ctxNet, new MaaActionParam(4, "Global.GoBackToHomePage", "GoBack", "\"返回\"", 0, default)));
        Assert.True(ctxNet.ExecutedActions.Contains("Global.GetRidOfNetworkError"));

        return Task.CompletedTask;
    }

    public static Task TestWeeklyMissionActionAsync()
    {
        using var tmp = new TempDir();
        var sessions = new NativeSessionStore();
        var sessionPath = Path.Combine(tmp.Root, "wm.session.json");
        sessions.BeginRun("sess-wm", sessionPath);
        var stateStore = new AtomicStateStore(tmp.Root);
        var action = new WeeklyMissionAction(sessions, stateStore);
        Assert.Equal("WeeklyMission", action.Name);

        // 1. Auto-detect JP language, record multi-page swipe + stable fingerprint, persist to state.json & session file
        var ctx = new ScriptedWave2ActionContext { SessionKey = "sess-wm" };
        ctx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        // Language detection OCR on LangDetectRoi (x=481)
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 481, true, null,
            [new MaaOcrItem("ウィークリーミッション", new MaaRect(520, 60, 220, 32), 0.98)], []));
        // Page 1 on MissionRoi (x=516)
        var page1 = new List<MaaOcrItem>
        {
            new("サポート編成画面を表示する", new MaaRect(540, 200, 260, 30), 0.96),
            new("1/1", new MaaRect(720, 255, 60, 24), 0.95)
        };
        // Page 2 (new fingerprint)
        var page2 = new List<MaaOcrItem>
        {
            new("ダンジョンを3回クリアする", new MaaRect(540, 200, 260, 30), 0.96),
            new("3/3", new MaaRect(720, 255, 60, 24), 0.95)
        };
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 516, true, null, [], page1));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 516, true, null, [], page2));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 516, true, null, [], page2));

        Assert.True(action.Run(ctx, new MaaActionParam(1, "CheckWeeklyMissions.Record", "WeeklyMission", "", 0, default)));

        // Verify persisted session reloaded from disk
        var reloaded = sessions.GetOrCreate("sess-wm");
        Assert.Equal("jp", reloaded.CurrentLang);
        Assert.True(reloaded.ShowSupport);

        // Verify persisted state.json weekly_missions
        var saved = stateStore.ReadAppStateObject("weekly_missions");
        Assert.NotNull(saved);
        Assert.Equal(10, saved!.Count);
        Assert.True(saved["サポート編成画面を表示する"]!["completed"]!.GetValue<bool>());
        Assert.Equal(3, saved["ダンジョンを3回クリアする"]!["current"]!.GetValue<int>());
        Assert.True(saved["ダンジョンを3回クリアする"]!["completed"]!.GetValue<bool>());

        // 2. Three consecutive empty OCR scans fail closed and preserve existing state.json
        var emptyCtx = new ScriptedWave2ActionContext { SessionKey = "sess-wm" };
        emptyCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        Assert.False(action.Run(emptyCtx, new MaaActionParam(2, "CheckWeeklyMissions.Record", "WeeklyMission", "", 0, default)));
        var stillSaved = stateStore.ReadAppStateObject("weekly_missions");
        Assert.True(stillSaved!["ダンジョンを3回クリアする"]!["completed"]!.GetValue<bool>());

        // 3. Cross-language migration (JP -> TW) preserves completed progress by canonical index
        reloaded.CurrentLang = "tw";
        sessions.Save("sess-wm");
        var twCtx = new ScriptedWave2ActionContext { SessionKey = "sess-wm" };
        twCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        var twPage = new List<MaaOcrItem>
        {
            new("完成5次任務", new MaaRect(540, 200, 200, 30), 0.96),
            new("4/5", new MaaRect(720, 255, 60, 24), 0.94)
        };
        twCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 516, true, null, [], twPage));
        twCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 516, true, null, [], twPage));
        Assert.True(action.Run(twCtx, new MaaActionParam(3, "CheckWeeklyMissions.Record", "WeeklyMission", "", 0, default)));
        var twSaved = stateStore.ReadAppStateObject("weekly_missions")!;
        Assert.True(twSaved["顯示協助者編組畫面"]!["completed"]!.GetValue<bool>(), "Cross-language migration must preserve index 0 progress.");
        Assert.Equal(4, twSaved["完成5次任務"]!["current"]!.GetValue<int>());

        sessions.EndRun("sess-wm");
        return Task.CompletedTask;
    }

    public static Task TestTeamSelectAndCloseActionsAsync()
    {
        var selectAction = new TeamSelectAction();
        var closeAction = new CloseTeamSelectAction();
        Assert.Equal("TeamSelect", selectAction.Name);
        Assert.Equal("CloseTeamSelect", closeAction.Name);

        // 1. Out-of-range team number returns true immediately
        var noopCtx = new ScriptedWave2ActionContext();
        Assert.True(selectAction.Run(noopCtx, new MaaActionParam(1, "Combat.TeamSelect", "TeamSelect", "16", 0, default)));
        Assert.Equal(0, noopCtx.ClickedBoxes.Count);

        // 2. Scroll UP when visible teams are above target (e.g. visible 6,7 -> target 2), then select & close
        var scrollCtx = new ScriptedWave2ActionContext();
        scrollCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        // Open check hits Global.TeamSelectClose
        scrollCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, true, new MaaRect(1100, 40, 40, 40), [], []));
        // Attempt 1 sees Team 6, Team 7 -> swipes up
        scrollCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 45, true, null,
            [new MaaOcrItem("Team 6", new MaaRect(60, 200, 110, 40), 0.96), new MaaOcrItem("Team 7", new MaaRect(60, 320, 110, 40), 0.95)], []));
        // Attempt 2 sees Team 2 -> clicks row
        scrollCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 45, true, null,
            [new MaaOcrItem("Team 2", new MaaRect(60, 260, 110, 40), 0.97)], []));
        // CloseTeamSelect clicks close once, then confirms GoBackToHomePage
        scrollCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, true, new MaaRect(1100, 40, 40, 40), [], []));
        scrollCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, false, null, [], []));
        scrollCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.GoBackToHomePage", null, true, null,
            [new MaaOcrItem("返回", new MaaRect(15, 20, 80, 40), 0.95)], []));

        Assert.True(selectAction.Run(scrollCtx, new MaaActionParam(2, "Combat.TeamSelect", "TeamSelect", "2", 0, default)));
        Assert.True(scrollCtx.ExecutedActions.Contains("UtilsSwipe"));
        Assert.Equal(2, scrollCtx.ClickedBoxes.Count);
        Assert.Equal(new MaaRect(1060, 280, 60, 30), scrollCtx.ClickedBoxes[0]);

        // 3. Support screen RANK detected when opening modal fails -> calls Global.GoBackToHomePage and returns false
        var rankCtx = new ScriptedWave2ActionContext();
        rankCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        rankCtx.TaskResults["UtilsOCR"] = false;
        rankCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null,
            [new MaaOcrItem("RANK 120", new MaaRect(45, 180, 90, 30), 0.95)], []));
        Assert.False(selectAction.Run(rankCtx, new MaaActionParam(3, "Combat.TeamSelect", "TeamSelect", "4", 0, default)));
        Assert.True(rankCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"));

        // 4. CloseTeamSelect standalone test
        var closeCtx = new ScriptedWave2ActionContext();
        closeCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        closeCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, false, null, [], []));
        closeCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.GoBackToHomePage", null, true, null,
            [new MaaOcrItem("Back", new MaaRect(10, 15, 70, 35), 0.95)], []));
        Assert.True(closeAction.Run(closeCtx, new MaaActionParam(4, "Global.CloseTeamSelect", "CloseTeamSelect", "", 0, default)));

        return Task.CompletedTask;
    }

    public static Task TestQuestSelectActionAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 12, 25, 14, 35, 0, TimeSpan.Zero);
        var sessions = new NativeSessionStore();
        var sessionPath = Path.Combine(tmp.Root, "qs.session.json");
        sessions.BeginRun("sess-qs", sessionPath);
        var stateStore = new AtomicStateStore(tmp.Root);
        stateStore.UpdateResources(new HomepageResourceUpdate(ApValue: 88, ApUpperLimit: 120), now.AddMinutes(-2));

        var tinyOcr = new FakeTinyOcrEngine(true, [new TinyOcrItemResult("消耗体力 30", 0.92f)]);
        var action = new QuestSelectAction(sessions, stateStore, tinyOcr, clock: () => now);
        Assert.Equal("QuestSelect", action.Name);

        // 1. Variant expansion covers simplified/traditional/bracket pairs
        var variants = QuestSelectAction.ExpandTextVariants("火之试炼（3）");
        Assert.True(variants.Contains("火之試煉(3)"));
        Assert.True(variants.Contains("火之试炼(3)"));

        // 2. Zero-budget consume_ap guard (target=0) blocks entry immediately before any capture/click
        var st = sessions.GetOrCreate("sess-qs");
        st.ChallengeGoalMode = CounterAction.GoalModeConsumeAp;
        st.ChallengeGoalValue = 0;
        sessions.Save("sess-qs");
        var zeroCtx = new ScriptedWave2ActionContext { SessionKey = "sess-qs" };
        Assert.False(action.Run(zeroCtx, new MaaActionParam(1, "Quest.Select", "QuestSelect", """{"name":"火之试炼","difficulty":"N3"}""", 0, default)));
        Assert.Equal(0, zeroCtx.ClickedBoxes.Count);

        // 3. Split same-row OCR fragments ("火之试炼" + "(3)") + TinyOCR AP cost + session persistence across reload
        st.ChallengeGoalValue = 100;
        st.ConsumedAp = 0;
        st.CurrentLang = "cn";
        sessions.Save("sess-qs");

        var splitCtx = new ScriptedWave2ActionContext { SessionKey = "sess-qs" };
        splitCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        splitCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 494, true, null,
            FilteredResults: [new MaaOcrItem("火之试炼", new MaaRect(540, 220, 140, 40), 0.96)],
            AllResults:
            [
                new MaaOcrItem("火之试炼", new MaaRect(540, 220, 140, 40), 0.96),
                new MaaOcrItem("(3)", new MaaRect(690, 222, 48, 36), 0.95)
            ]));

        Assert.True(action.Run(splitCtx, new MaaActionParam(2, "Quest.Select", "QuestSelect", """{"name":"火之试炼","difficulty":"N3"}""", 0, default)));
        Assert.Equal(1, splitCtx.ClickedBoxes.Count);
        Assert.Equal(new MaaRect(540, 220, 140, 40), splitCtx.ClickedBoxes[0]);
        Assert.True(tinyOcr.CallCount > 0, "Expected TinyOCR row AP fallback to run.");

        var reloaded = sessions.GetOrCreate("sess-qs");
        Assert.Equal(30, reloaded.StageApCost);
        Assert.Equal(88, reloaded.RemainingAp);
        Assert.Equal(120, reloaded.ApUpperLimit);
        Assert.Contains("火之试炼", reloaded.CurrentQuestName);

        // 4. Tile mode (no difficulty) matches best_result and clicks it
        st.ChallengeGoalMode = "";
        sessions.Save("sess-qs");
        var tileCtx = new ScriptedWave2ActionContext { SessionKey = "sess-qs" };
        tileCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        tileCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 494, true, null,
            [new MaaOcrItem("每日活动本", new MaaRect(560, 300, 220, 44), 0.97)], []));
        Assert.True(action.Run(tileCtx, new MaaActionParam(3, "Quest.Tile", "QuestSelect", """{"name":"每日活动本"}""", 0, default)));
        Assert.Equal(1, tileCtx.ClickedBoxes.Count);

        sessions.EndRun("sess-qs");
        return Task.CompletedTask;
    }

    public static Task TestWave2ModuleRegistrationAndCatalogAsync()
    {
        using var tmp = new TempDir();
        var (autoMode, autoSelected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("auto");
        Assert.Equal("auto", autoMode);
        Assert.Equal(17, autoSelected.Count);

        var (_, wave1Selected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("wave1");
        Assert.Equal(6, wave1Selected.Count);

        var (_, wave2Selected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("wave2");
        Assert.Equal(5, wave2Selected.Count);
        Assert.True(wave2Selected.Contains("GoBack"));
        Assert.True(wave2Selected.Contains("WeeklyMission"));
        Assert.True(wave2Selected.Contains("TeamSelect"));
        Assert.True(wave2Selected.Contains("CloseTeamSelect"));
        Assert.True(wave2Selected.Contains("QuestSelect"));

        var reg = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "auto");
        Assert.Equal(15, reg.RegisteredActionNames.Count);
        Assert.Equal(2, reg.RegisteredRecognitionNames.Count);
        var diag = NativeAgentCatalog.Default.BuildDiagnosticCheck(reg, "auto", tmp.Root);
        Assert.Equal("ok", diag.Status);
        Assert.Contains("modules=wave1,wave2,wave2b,wave3", diag.Message);
        Assert.Contains("QuestSelect", diag.Message);

        AssertNoUnpooledActionCaptures();
        AssertPooledCaptureHelperFallbacks();

        return Task.CompletedTask;
    }

    private static void AssertNoUnpooledActionCaptures()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Haa.Engine.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var actionsDir = Path.Combine(dir!.FullName, "src", "Haa.Engine.NativeAgent", "Actions");
        Assert.True(Directory.Exists(actionsDir), $"Expected Actions directory at {actionsDir}");

        var actionFiles = Directory.GetFiles(actionsDir, "*.cs", SearchOption.TopDirectoryOnly);
        Assert.True(actionFiles.Length >= 10, $"Expected at least 10 action files, found {actionFiles.Length}");

        var violations = new List<string>();
        foreach (var file in actionFiles)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var commentIdx = line.IndexOf("//", StringComparison.Ordinal);
                var code = commentIdx >= 0 ? line[..commentIdx] : line;
                if (code.Contains(".CaptureScreen(", StringComparison.Ordinal) ||
                    code.Contains(".GetCachedImage(", StringComparison.Ordinal))
                {
                    violations.Add($"{Path.GetFileName(file)}:{i + 1}: {line.Trim()}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Unpooled frame capture calls found in NativeAgent Actions:\n{string.Join('\n', violations)}");
    }

    private static void AssertPooledCaptureHelperFallbacks()
    {
        var homepageFrame = ScriptedWave2ActionContext.CreateHomepageYellowFrame();
        var guard = new NativeTimeoutGuard();
        var goBack = new GoBackAction(guard);
        var param = new MaaActionParam(1, "GoBackPooledTest", "GoBack", "{}", 1, new MaaRect(0, 0, 1280, 720));

        // 1. Primary pooled capture succeeds; unpooled CaptureScreen/GetCachedImage must never be invoked
        var ctx1 = new PooledFallbackTestContext(homepageFrame, null);
        Assert.True(goBack.Run(ctx1, param));
        Assert.Equal(1, ctx1.CaptureCalls);
        Assert.Equal(0, ctx1.CachedCalls);

        // 2. Primary pooled capture returns false -> falls back to TryGetCachedImagePooled
        var ctx2 = new PooledFallbackTestContext(null, homepageFrame);
        Assert.True(goBack.Run(ctx2, param));
        Assert.Equal(1, ctx2.CaptureCalls);
        Assert.Equal(1, ctx2.CachedCalls);
    }

    private sealed class PooledFallbackTestContext(MaaBgrFrame? captureFrame, MaaBgrFrame? cachedFrame) : IMaaActionContext
    {
        public int CaptureCalls { get; private set; }
        public int CachedCalls { get; private set; }
        public string SessionKey => "pooled-fallback-test";
        public bool IsStopping => false;
        public bool RunTask(string entry, string pipelineOverrideJson = "{}") => true;
        public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}") => null;
        public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}") => true;
        public string? GetNodeDataJson(string nodeName) => null;
        public MaaBgrFrame? GetCachedImage() => throw new InvalidOperationException("Unpooled GetCachedImage() must not be called.");
        public MaaBgrFrame? CaptureScreen() => throw new InvalidOperationException("Unpooled CaptureScreen() must not be called.");
        public bool TryGetCachedImagePooled(out PooledFrameLease lease)
        {
            CachedCalls++;
            lease = cachedFrame is not null ? new PooledFrameLease(cachedFrame) : default;
            return lease.HasFrame;
        }
        public bool TryCaptureScreenPooled(out PooledFrameLease lease)
        {
            CaptureCalls++;
            lease = captureFrame is not null ? new PooledFrameLease(captureFrame) : default;
            return lease.HasFrame;
        }
        public bool Click(int x, int y, int contact = 0, int pressure = 1) => true;
        public bool TouchDown(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchMove(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchUp(int contact) => true;
        public MaaRecognitionDetail? GetRecognitionDetail(long recoId) => null;
        public void SleepMs(int milliseconds) { }
    }

    public static Task TestWave2TimeoutGuardInLoopAndCrossRetryAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var guard = new NativeTimeoutGuard(clock: () => now);
        var sessions = new NativeSessionStore();
        sessions.BeginRun("tg-w2", Path.Combine(tmp.Root, "session_tg_w2.json"));
        sessions.Update("tg-w2", s => s.CurrentLang = "cn");
        var stateStore = new AtomicStateStore(Path.Combine(tmp.Root, "state_tg_w2.json"));

        // 1. WeeklyMissionAction: in-loop timeout abort inside CatchMissionData swipe loop
        var weekly = new WeeklyMissionAction(sessions, stateStore, guard);
        var wmCtx = new ClockAdvancingWave2Context(
            sessionKey: "tg-w2",
            onAction: () => now = now.AddSeconds(200));
        wmCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        // Return changing fingerprints so it keeps swiping until timeout fires on iter 2
        wmCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 516, true, null,
            [new MaaOcrItem("显示支援者组队画面", new MaaRect(540, 200, 200, 30), 0.95)],
            [new MaaOcrItem("显示支援者组队画面", new MaaRect(540, 200, 200, 30), 0.95)]));
        wmCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 516, true, null,
            [new MaaOcrItem("完成攻略3次地城", new MaaRect(540, 200, 200, 30), 0.95)],
            [new MaaOcrItem("完成攻略3次地城", new MaaRect(540, 200, 200, 30), 0.95)]));
        wmCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 516, true, null,
            [new MaaOcrItem("累计消耗100点体力", new MaaRect(540, 200, 200, 30), 0.95)],
            [new MaaOcrItem("累计消耗100点体力", new MaaRect(540, 200, 200, 30), 0.95)]));

        Assert.False(weekly.Run(wmCtx, new MaaActionParam(1, "CheckWeeklyMissions.Record", "WeeklyMission", """{"mode":"record"}""", 0, default)));
        Assert.Equal(2, wmCtx.ActionCallCount); // aborted in-loop after 2 swipes (400s > 300s), not 30

        // 2. QuestSelectAction: cross-retry persistence + in-loop timeout abort in ScrollToTopSmart / search loop
        var quest = new QuestSelectAction(sessions, stateStore, timeoutGuard: guard);
        var qsParam = new MaaActionParam(2, "Quest.Select", "QuestSelect", """{"name":"不存在的关卡","difficulty":"N3"}""", 0, default);
        var qsCtx = new ClockAdvancingWave2Context(
            sessionKey: "tg-w2",
            onAction: () => now = now.AddSeconds(200));
        qsCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        Assert.False(quest.Run(qsCtx, qsParam));
        Assert.True(qsCtx.ActionCallCount <= 3, $"Expected QuestSelect in-loop timeout abort within <=3 swipes, got {qsCtx.ActionCallCount}.");

        // 3. TeamSelectAction: in-loop timeout abort inside attempt loop + cross-retry persistence
        var team = new TeamSelectAction(guard);
        var tsParam = new MaaActionParam(3, "Team.Select", "TeamSelect", "5", 0, default);
        var tsCtx = new ClockAdvancingWave2Context(
            sessionKey: "tg-w2",
            onAction: () => now = now.AddSeconds(200));
        tsCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        // Modal is open (Global.TeamSelectClose hits), team list shows Team 1..3 repeatedly
        tsCtx.AlwaysHitClose = true;
        tsCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 45, true, null,
            [new MaaOcrItem("Team 1", new MaaRect(60, 200, 120, 30), 0.95)], []));
        tsCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 45, true, null,
            [new MaaOcrItem("Team 2", new MaaRect(60, 200, 120, 30), 0.95)], []));
        tsCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 45, true, null,
            [new MaaOcrItem("Team 3", new MaaRect(60, 200, 120, 30), 0.95)], []));

        Assert.False(team.Run(tsCtx, tsParam));
        Assert.Equal(2, tsCtx.ActionCallCount); // aborted in-loop after 2 swipes (400s > 300s), not 10

        // 4. TeamSelectAction.OpenTeamModal in-loop timeout check aborts modal open retries immediately
        var tsOpenParam = new MaaActionParam(4, "Team.OpenTimeout", "TeamSelect", "3", 0, default);
        var tsOpenCtx = new ClockAdvancingWave2Context(
            sessionKey: "tg-w2",
            onAction: () => { },
            onTask: () => now = now.AddSeconds(350));
        tsOpenCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        Assert.False(team.Run(tsOpenCtx, tsOpenParam));
        Assert.Equal(2, tsOpenCtx.TaskCallCount); // 1 UtilsOCR open click + 1 SafeGoBackHome, aborted before 2nd open try

        // 5. CloseTeamSelectAction: non-timeout failure preserves monitoring across retries until timeout trips & resets
        var close = new CloseTeamSelectAction(guard);
        var closeParam = new MaaActionParam(5, "Team.CloseRetry", "CloseTeamSelect", "", 0, default);
        var closeFailCtx = new ScriptedWave2ActionContext(); // no frames -> immediate non-timeout failure
        Assert.False(close.Run(closeFailCtx, closeParam));
        now = now.AddSeconds(350);
        var closeSuccessCtx = new ScriptedWave2ActionContext();
        closeSuccessCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        closeSuccessCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, false, null, [], []));
        closeSuccessCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.GoBackToHomePage", null, true, null,
            [new MaaOcrItem("返回", new MaaRect(10, 15, 70, 35), 0.95)], []));
        // Should trip timeout from prior retry and reset monitoring window
        Assert.False(close.Run(closeSuccessCtx, closeParam));
        // Now fresh window succeeds
        Assert.True(close.Run(closeSuccessCtx, closeParam));

        // 6. GoBackAction: non-timeout failure preserves monitoring across retries, trips & resets on timeout, and declares Global.* optional probe dependencies
        var goBack = new GoBackAction(guard);
        var goBackDeps = ((IMaaCustomHandlerDependencyProvider)goBack).Dependencies;
        Assert.Equal(0, goBackDeps.EffectiveRunTaskTargets.Count);
        Assert.Equal(0, goBackDeps.EffectiveRunRecognitionTargets.Count);
        Assert.Equal(0, goBackDeps.EffectiveRunActionTargets.Count);
        Assert.Equal(12, goBackDeps.EffectiveOptionalRunTargets.Count);
        Assert.True(goBackDeps.EffectiveOptionalRunTargets.Contains("Global.GetRidOfNetworkError"));
        Assert.True(goBackDeps.EffectiveOptionalRunTargets.Contains("Global.LoginReward"));
        Assert.True(goBackDeps.EffectiveOptionalRunTargets.Contains("Global.AnnouncementShutdown"));
        Assert.True(goBackDeps.EffectiveOptionalRunTargets.Contains("Global.NetworkError"));
        Assert.True(goBackDeps.EffectiveOptionalRunTargets.Contains("Global.AutoCombat.FirstClearBonus"));

        var gbParam = new MaaActionParam(6, "GoBack.RetryTimeout", "GoBack", "\"返回\"", 0, default);
        var gbFailCtx = new ScriptedWave2ActionContext();
        gbFailCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        Assert.False(goBack.Run(gbFailCtx, gbParam)); // settleRechecks exhausted without timeout
        now = now.AddSeconds(350);
        var gbHomeCtx = new ScriptedWave2ActionContext();
        gbHomeCtx.Frames.Add(ScriptedWave2ActionContext.CreateHomepageYellowFrame());
        // Trips timeout from previous attempt and resets window
        Assert.False(goBack.Run(gbHomeCtx, gbParam));
        // Fresh window immediately succeeds on homepage frame
        Assert.True(goBack.Run(gbHomeCtx, gbParam));

        sessions.EndRun("tg-w2");
        return Task.CompletedTask;
    }

    private sealed class ClockAdvancingWave2Context : IMaaActionContext
    {
        private readonly Action _onAction;
        private readonly Action? _onTask;
        private int _recoIndex;

        public ClockAdvancingWave2Context(string sessionKey, Action onAction, Action? onTask = null)
        {
            SessionKey = sessionKey;
            _onAction = onAction;
            _onTask = onTask;
        }

        public string SessionKey { get; }
        public bool IsStopping { get; set; }
        public bool AlwaysHitClose { get; set; }
        public int ActionCallCount { get; private set; }
        public int TaskCallCount { get; private set; }
        public List<MaaBgrFrame> Frames { get; } = [];
        public List<ScriptedRecognitionEntry> ScriptedRecognitions { get; } = [];

        public bool RunTask(string entry, string pipelineOverrideJson = "{}")
        {
            TaskCallCount++;
            _onTask?.Invoke();
            return true;
        }

        public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}")
        {
            if (AlwaysHitClose && string.Equals(entry, "Global.TeamSelectClose", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "TemplateMatch", true, new MaaRect(1000, 20, 50, 50), "{}", [], []);

            if (_recoIndex < ScriptedRecognitions.Count)
            {
                var e = ScriptedRecognitions[_recoIndex++];
                return new MaaRecognitionDetail(1, entry, "OCR", e.Hit, e.Box, "{}", e.AllResults ?? [], e.FilteredResults ?? []);
            }
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        }

        public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}")
        {
            ActionCallCount++;
            _onAction();
            return true;
        }

        public string? GetNodeDataJson(string nodeName) => null;
        public MaaBgrFrame? GetCachedImage() => Frames.Count > 0 ? Frames[0] : null;
        public MaaBgrFrame? CaptureScreen() => Frames.Count > 0 ? Frames[0] : null;
        public bool Click(int x, int y, int contact = 0, int pressure = 1) => true;
        public bool TouchDown(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchMove(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchUp(int contact) => true;
        public MaaRecognitionDetail? GetRecognitionDetail(long recoId) => null;
        public void SleepMs(int milliseconds) { }
    }
}
