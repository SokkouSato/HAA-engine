using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;

namespace Haa.Engine.NativeAgent.Tests;

internal static class Wave3ActionTests
{
    public static MaaBgrFrame CreateBrightMenuFrame()
    {
        var data = new byte[1280 * 720 * 3];
        // Fill top-left MENU toolbar region [0..160, 0..66] with bright BGR=(210, 210, 210)
        for (var y = 0; y < 66; y++)
        {
            for (var x = 0; x < 160; x++)
            {
                var idx = (y * 1280 + x) * 3;
                data[idx] = 210;
                data[idx + 1] = 210;
                data[idx + 2] = 210;
            }
        }
        return new MaaBgrFrame(data, 1280, 720, 3);
    }

    public static MaaBgrFrame CreateDimMenuFrame()
    {
        var data = new byte[1280 * 720 * 3];
        // Darkened defeat/revive overlay around MENU region: BGR=(50, 50, 50) -> mean=50 < 115, p90=50 < 175
        for (var y = 0; y < 66; y++)
        {
            for (var x = 0; x < 160; x++)
            {
                var idx = (y * 1280 + x) * 3;
                data[idx] = 50;
                data[idx + 1] = 50;
                data[idx + 2] = 50;
            }
        }
        return new MaaBgrFrame(data, 1280, 720, 3);
    }

    public static MaaBgrFrame CreateSettlementFrameWithLootPixels()
    {
        var data = new byte[1280 * 720 * 3];
        // Give the frame realistic non-zero variance (std >= 5.0)
        for (var y = 0; y < 720; y++)
        {
            for (var x = 0; x < 1280; x++)
            {
                var idx = (y * 1280 + x) * 3;
                var v = (byte)(((x + y) & 1) == 0 ? 30 : 60);
                data[idx] = v;
                data[idx + 1] = v;
                data[idx + 2] = v;
            }
        }
        // Paint bright white text pixels inside item cell 0 (329, 325, 123, 50) so CellHasBrightCountText triggers
        for (var y = 340; y < 355; y++)
        {
            for (var x = 345; x < 385; x++)
            {
                var idx = (y * 1280 + x) * 3;
                data[idx] = 250;
                data[idx + 1] = 250;
                data[idx + 2] = 250;
            }
        }
        return new MaaBgrFrame(data, 1280, 720, 3);
    }

    public static Task TestCombatDrinkActionAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 12, 26, 6, 0, 0, TimeSpan.Zero);
        var sessions = new NativeSessionStore();
        var sessionPath = Path.Combine(tmp.Root, "cd.session.json");
        var guard = new NativeTimeoutGuard(() => now);
        var logs = new List<string>();

        // 1. Half-potion ceil(MaxAp / 2) math parity
        Assert.Equal(51, CombatDrinkAction.ComputeHalfPotionRestoreAp(101));
        Assert.Equal(65, CombatDrinkAction.ComputeHalfPotionRestoreAp(130));
        Assert.Equal(36, CombatDrinkAction.ComputeHalfPotionRestoreAp(72));
        Assert.Equal(1, CombatDrinkAction.ComputeHalfPotionRestoreAp(1));
        Assert.Equal(36, CombatDrinkAction.ComputeHalfPotionRestoreAp(0));

        // 2. Row-merge OCR + hard stone refusal + ceil(MaxAp / 2) fallback
        var splitOcr = new List<MaaOcrItem>
        {
            new("转光石", new MaaRect(470, 236, 110, 32), 0.99),
            new("+101 剩余 99", new MaaRect(600, 238, 160, 30), 0.99),
            new("Transient Stone", new MaaRect(470, 265, 220, 24), 0.99),
            new("微体力药", new MaaRect(470, 324, 120, 32), 0.97),
            new("+10 剩余 3", new MaaRect(610, 326, 160, 30), 0.96),
            new("半体力药", new MaaRect(470, 412, 120, 32), 0.97),
            new("剩余 2", new MaaRect(610, 414, 140, 30), 0.96),
            new("全体力药", new MaaRect(470, 500, 120, 32), 0.97),
            new("+101 剩余 1", new MaaRect(610, 502, 170, 30), 0.96)
        };
        var parsedInv = CombatDrinkAction.ParseStaminaDialog(splitOcr);
        Assert.True(parsedInv["Mini"].Present);
        Assert.Equal(10, parsedInv["Mini"].RestoreAp);
        Assert.Equal(3, parsedInv["Mini"].Remaining);
        Assert.True(parsedInv["Half"].Present);
        Assert.Equal(51, parsedInv["Half"].RestoreAp); // ceil(101 / 2) = 51
        Assert.Equal(2, parsedInv["Half"].Remaining);
        Assert.True(parsedInv["All"].Present);
        Assert.Equal(101, parsedInv["All"].RestoreAp);
        Assert.Equal(1, parsedInv["All"].Remaining);
        Assert.True(CombatDrinkAction.IsStoneRowText("使用转光石恢复"));
        Assert.True(CombatDrinkAction.IsStoneRowText("Use 1 Transient Stone"));
        Assert.Equal((string?)null, CombatDrinkAction.ClassifyPotionRow("Transient Stone +101"));

        // 3. CN TinyOCR 4-row fast path + fallback on low confidence
        var frame720 = ScriptedWave2ActionContext.CreateFrame("blank_720p");
        var tinyOk = new FakeTinyOcrEngine(true,
        [
            new TinyOcrItemResult("转光石 +120 剩余 50", 0.95f),
            new TinyOcrItemResult("微体力 +10 剩余 8", 0.94f),
            new TinyOcrItemResult("半体力 +60 剩余 5", 0.93f),
            new TinyOcrItemResult("全体力 +120 剩余 2", 0.92f)
        ]);
        var tinyInv = CombatDrinkAction.TryScanStaminaDialogTiny(frame720, "cn", tinyOk);
        Assert.NotNull(tinyInv);
        Assert.Equal(8, tinyInv!["Mini"].Remaining);
        Assert.Equal(60, tinyInv["Half"].RestoreAp);
        Assert.Equal(120, tinyInv["All"].RestoreAp);

        var tinyLowConf = new FakeTinyOcrEngine(true,
        [
            new TinyOcrItemResult("转光石 +120 剩余 50", 0.95f),
            new TinyOcrItemResult("微体力 +10 剩余 8", 0.40f),
            new TinyOcrItemResult("半体力 +60 剩余 5", 0.93f),
            new TinyOcrItemResult("全体力 +120 剩余 2", 0.92f)
        ]);
        Assert.Equal((Dictionary<string, StaminaPotionInventoryEntry>?)null,
            CombatDrinkAction.TryScanStaminaDialogTiny(frame720, "cn", tinyLowConf));

        // 4. BudgetV1Document enforcement: caps Mini=0, allows Half=1, enforces MaxSpentAp, persists drink_times & remaining_ap
        var budget = new BudgetV1Document("budget.v1", "cd-1", "dig", false, 80, 3, 0, 1, 0, true, false, now);
        sessions.BeginRun("cd-1", sessionPath, budget);
        sessions.Update("cd-1", s =>
        {
            s.CurrentLang = "cn";
            s.StageApCost = 25;
            s.ConsumedAp = 0;
            s.RemainingAp = 12;
            s.ApUpperLimit = 101;
        });

        var action = new CombatDrinkAction(sessions, tinyOk, guard, () => now, msg => logs.Add(msg));
        Assert.Equal("CombatDrink", action.Name);
        var deps = ((IMaaCustomHandlerDependencyProvider)action).Dependencies;
        Assert.True(deps.EffectiveRunTaskTargets.Contains("Global.GoBackToHomePage"));

        var ctx = new ScriptedWave2ActionContext { SessionKey = "cd-1" };
        ctx.Frames.Add(frame720);
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 282, true, null,
            [new MaaOcrItem("确定", new MaaRect(540, 460, 120, 44), 0.98)], []));

        // First call drinks 1 Half (+60 from tinyOk) because Mini cap is 0
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"consume_ap","challenge_goal_value":75}""", 0, default)));

        var snapAfter = sessions.GetSnapshot("cd-1");
        Assert.Equal(0, snapAfter.DrinkTimes["Mini"]);
        Assert.Equal(1, snapAfter.DrinkTimes["Half"]);
        Assert.Equal(60, snapAfter.DrinkTimes[CombatDrinkAction.RestoredApKey]);
        Assert.Equal((int?)72, snapAfter.RemainingAp);

        // Second call MUST refuse because MaxHalfPotions=1 is exhausted (and Mini=0, All=0)
        var ctx2 = new ScriptedWave2ActionContext { SessionKey = "cd-1" };
        ctx2.Frames.Add(frame720);
        Assert.False(action.Run(ctx2, new MaaActionParam(2, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"consume_ap","challenge_goal_value":75}""", 0, default)));
        Assert.Equal(1, sessions.GetSnapshot("cd-1").DrinkTimes["Half"]);

        // 5. Auto Ranpoil (DP) empty check refuses on "剩余 0" without misclassifying "DP: 0"
        var dpCtx = new ScriptedWave2ActionContext { SessionKey = "cd-1" };
        dpCtx.Frames.Add(frame720);
        dpCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 328, true, null,
            [new MaaOcrItem("DP 剩余: 0", new MaaRect(400, 190, 200, 40), 0.97)], []));
        Assert.False(action.Run(dpCtx, new MaaActionParam(3, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"auto_use_ranpoil":true,"fail_on_ranpoil_empty":true}""", 0, default)));
        Assert.Equal(0, sessions.GetSnapshot("cd-1").DrinkTimes["Ranpoil"]);

        // 6. Timeout guard persists across non-timeout failures and resets on timeout abort
        var tgParam = new MaaActionParam(4, "CombatDrink.TimeoutTest", "CombatDrink",
            """{"challenge_goal_mode":"consume_ap","challenge_goal_value":0}""", 0, default);
        var tgCtx = new ScriptedWave2ActionContext { SessionKey = "cd-1" };
        tgCtx.Frames.Add(frame720);
        Assert.False(action.Run(tgCtx, tgParam)); // non-timeout failure keeps guard running
        now = now.AddSeconds(350);
        Assert.False(action.Run(tgCtx, tgParam)); // trips timeout & resets window

        sessions.EndRun("cd-1");
        return Task.CompletedTask;
    }

    public static Task TestAutoCombatActionAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 12, 26, 6, 30, 0, TimeSpan.Zero);
        var sessions = new NativeSessionStore();
        var sessionPath = Path.Combine(tmp.Root, "ac.session.json");
        sessions.BeginRun("ac-1", sessionPath);
        var stateStore = new AtomicStateStore(tmp.Root);
        var guard = new NativeTimeoutGuard(() => now);
        var logs = new List<string>();

        // 1. U/D/L/R/S drag simulation & ally swapping
        var endpoints = AutoCombatAction.BuildMoveEndPoints(["U", "R", "D", "L", "S"], [500, 500], (_, _) => 25);
        Assert.Equal(5, endpoints.Count);
        Assert.Equal(4, endpoints[0].Length);
        Assert.Equal(492, endpoints[0][0]); // 500 - 8
        Assert.Equal(382, endpoints[0][1]); // 500 - 110 - 8
        Assert.Equal(602, endpoints[1][0]); // 500 + 110 - 8
        Assert.Equal(2, endpoints[4].Length); // S produces 2-int point
        var dx = endpoints[4][0] - 500;
        var dy = endpoints[4][1] - 500;
        Assert.True(dx * dx + dy * dy is >= 1250 and <= 1300);

        var gridPos = new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["1"] = [0, 0],
            ["2"] = [1, 0],
            ["3"] = [1, 1]
        };
        var afterGrid = AutoCombatAction.SimulateGridPositions(gridPos, "1", ["R", "D"]);
        Assert.Equal(1, afterGrid["1"][0]);
        Assert.Equal(1, afterGrid["1"][1]);
        Assert.Equal(0, afterGrid["2"][0]); // swapped with 1 on R
        Assert.Equal(0, afterGrid["2"][1]);
        Assert.Equal(1, afterGrid["3"][0]); // swapped with 1 on D
        Assert.Equal(0, afterGrid["3"][1]);

        // 2. MENU brightness overlay discrimination
        var brightFrame = CreateBrightMenuFrame();
        var dimFrame = CreateDimMenuFrame();
        Assert.True(AutoCombatAction.IsMenuRegionBright(brightFrame, new MaaRect(20, 12, 80, 32)));
        Assert.False(AutoCombatAction.IsMenuRegionBright(dimFrame, new MaaRect(20, 12, 80, 32)));

        // 3. FindCombatConfig rejects path traversal and loads safe data/auto_combat file
        var acDir = Path.Combine(tmp.Root, "data", "auto_combat");
        Directory.CreateDirectory(acDir);
        File.WriteAllText(Path.Combine(acDir, "quest_script.json"), """
        {
          "combat": { "auto_skill": false, "speed_4x": false, "mode": "script" },
          "fight": {
            "pos": { "1": [0, 0] },
            "action": { "0": { "char": "1", "action": ["U"] } }
          }
        }
        """);
        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(tmp.Root, "../escape.json"));
        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(tmp.Root, @"C:\Windows\win.ini"));
        Assert.NotNull(AutoCombatAction.FindCombatConfig(tmp.Root, "quest_script.json"));

        // 4. TinyOCR settlement loot extraction & clean summary log (zero middle dots, zero emojis)
        var settleFrame = CreateSettlementFrameWithLootPixels();
        var tinyLoot = new SequentialFakeTinyOcrEngine(
            [
                [new TinyOcrItemResult("+8,500", 0.94f)],
                [new TinyOcrItemResult("x3", 0.91f)]
            ]);
        var lootStr = AutoCombatAction.ExtractSettlementLoot(null, settleFrame, tinyLoot, allowOcrFallback: false);
        Assert.Equal("金币 +8500，掉落 1 项 (x3)", lootStr);
        var formatted = AutoCombatAction.FormatBattleRunLog(
            runIndex: 2, targetRuns: 5, stageCost: 25, consumedAp: 50, targetAp: 100,
            remainingAp: 70, apUpperLimit: 120, lootSummary: lootStr);
        Assert.Contains("第 2/5 次连战完成", formatted);
        Assert.Contains("本次消耗 25 体力，累计消耗 50/100 体力", formatted);
        Assert.Contains("剩余体力 70/120", formatted);
        Assert.Contains("获得战利品：金币 +8500，掉落 1 项 (x3)", formatted);
        Assert.False(formatted.Contains('\u00b7'), "Battle run log must contain zero middle dots.");

        // 5. Full AutoCombat official run + dynamic dependency declaration + defeat safe retreat
        var action = new AutoCombatAction(tmp.Root, sessions, stateStore, tinyLoot, guard, () => now, msg => logs.Add(msg));
        Assert.Equal("AutoCombat", action.Name);
        var deps = ((IMaaCustomHandlerDependencyProvider)action).Dependencies;
        Assert.True(deps.EffectiveRunTaskTargets.Contains("Global.AutoCombat.Enable"));

        // Defeat retreat MUST NEVER click revive prompt
        sessions.Update("ac-1", s =>
        {
            s.CombatSet = true;
            s.AutoCombatMode = true;
            s.CompletedRuns = 0;
            s.StageApCost = 25;
            s.ConsumedAp = 0;
        });
        var defeatCtx = new ScriptedWave2ActionContext { SessionKey = "ac-1" };
        defeatCtx.Frames.Add(dimFrame);
        defeatCtx.Frames.Add(dimFrame);
        defeatCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 0, true, null,
            [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.95)], []));
        defeatCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 120, true, null,
            [new MaaOcrItem("Transient Stone Revive", new MaaRect(400, 180, 260, 40), 0.97)], []));
        // Only a revive button exists during retreat -> MUST refuse to click it
        defeatCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 160, true, null,
            [new MaaOcrItem("使用转光石复活", new MaaRect(500, 460, 180, 44), 0.97)], [], Sticky: true));
        Assert.False(action.Run(defeatCtx, new MaaActionParam(1, "Global.AutoCombat", "AutoCombat", "", 0, default)));
        Assert.Equal(0, defeatCtx.ClickedBoxes.Count);
        Assert.Equal(0, sessions.GetSnapshot("ac-1").CompletedRuns);

        // Pre-entry budget max_runs guard blocks battle entry immediately
        var cappedBudget = new BudgetV1Document("budget.v1", "ac-cap", "dig", false, 50, 1, 0, 0, 0, true, false, now);
        sessions.BeginRun("ac-cap", Path.Combine(tmp.Root, "ac_cap.session.json"), cappedBudget);
        sessions.Update("ac-cap", s => { s.CompletedRuns = 1; s.CombatSet = true; });
        var capCtx = new ScriptedWave2ActionContext { SessionKey = "ac-cap" };
        Assert.False(action.Run(capCtx, new MaaActionParam(2, "Global.AutoCombat", "AutoCombat", "", 0, default)));
        Assert.Equal(0, capCtx.ExecutedTasks.Count);

        sessions.EndRun("ac-cap");
        sessions.EndRun("ac-1");
        return Task.CompletedTask;
    }

    public static Task TestWave3ModuleAnd15HandlerCatalogAsync()
    {
        using var tmp = new TempDir();
        var (autoMode, autoSelected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("auto");
        Assert.Equal("auto", autoMode);
        Assert.Equal(15, autoSelected.Count);
        Assert.True(autoSelected.Contains("AutoCombat"));
        Assert.True(autoSelected.Contains("CombatDrink"));

        var (_, wave3Selected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("wave3");
        Assert.Equal(2, wave3Selected.Count);
        Assert.Equal("AutoCombat", wave3Selected[0]);
        Assert.Equal("CombatDrink", wave3Selected[1]);

        var reg = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "auto");
        Assert.Equal(15, reg.Count);
        Assert.Equal(13, reg.RegisteredActionNames.Count);
        Assert.Equal(2, reg.RegisteredRecognitionNames.Count);

        Assert.True(reg.TryGetActionDependencies(CombatDrinkAction.HandlerName, out var cdDeps));
        Assert.True(cdDeps!.EffectiveRunTaskTargets.Contains("Global.GoBackToHomePage"));
        Assert.True(reg.TryGetActionDependencies(AutoCombatAction.HandlerName, out var acDeps));
        Assert.True(acDeps!.EffectiveRunTaskTargets.Contains("Global.AutoCombat.Enable"));

        var diag = NativeAgentCatalog.Default.BuildDiagnosticCheck(reg, "auto", tmp.Root);
        Assert.Equal("ok", diag.Status);
        Assert.Contains("modules=wave1,wave2,wave2b,wave3", diag.Message);
        Assert.Contains("AutoCombat", diag.Message);
        Assert.Contains("CombatDrink", diag.Message);
        return Task.CompletedTask;
    }

    private sealed class SequentialFakeTinyOcrEngine(IReadOnlyList<IReadOnlyList<TinyOcrItemResult>> batches) : ITinyOcrEngine
    {
        private int _idx;
        public bool IsAvailable => true;
        public string StatusDetail => "seq-fake-tiny-ok";

        public IReadOnlyList<TinyOcrItemResult> RecognizeBatchBgr(
            IReadOnlyList<TinyOcrCrop> crops,
            int targetWidth = 160,
            bool digitOnly = false)
        {
            if (_idx >= batches.Count)
                return [];
            return batches[_idx++];
        }

        public void Dispose() { }
    }
}
