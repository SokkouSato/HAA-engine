using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Rules;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Tests;

internal static class Wave3ActionTests
{
    public static MaaBgrFrame CreateBrightMenuFrame(int width = 1280, int height = 720, bool includeDarkGlyphs = true)
    {
        var data = new byte[width * height * 3];
        var boxW = Math.Min(160, width);
        var boxH = Math.Min(66, height);
        // Fill top-left MENU toolbar region [0..160, 0..66] with bright BGR=(210, 210, 210)
        for (var y = 0; y < boxH; y++)
        {
            for (var x = 0; x < boxW; x++)
            {
                var idx = (y * width + x) * 3;
                data[idx] = 210;
                data[idx + 1] = 210;
                data[idx + 2] = 210;
            }
        }
        if (includeDarkGlyphs && width >= 100 && height >= 44)
        {
            // Paint crisp dark "MENU" glyph strokes inside (20, 12, 80, 32) -> 256 dark pixels (~10% of box)
            // so mean ~191 >= 115, p90 = 210 >= 175, and dark-glyph contrast = 190 >= 40.
            for (var y = 22; y < 26; y++)
            {
                for (var x = 28; x < 92; x++)
                {
                    var idx = (y * width + x) * 3;
                    data[idx] = 20;
                    data[idx + 1] = 20;
                    data[idx + 2] = 20;
                }
            }
        }
        return new MaaBgrFrame(data, width, height, 3);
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

        // 7. Drink MUST ignore markers.Back in confirmation dialog and never debit DrinkTimes or RestoredAP
        sessions.BeginRun("cd-back", Path.Combine(tmp.Root, "cd_back.session.json"));
        sessions.Update("cd-back", s =>
        {
            s.CurrentLang = "cn";
            s.StageApCost = 25;
            s.ConsumedAp = 0;
            s.RemainingAp = 10;
            s.ApUpperLimit = 101;
        });
        var backCtx = new ScriptedWave2ActionContext { SessionKey = "cd-back" };
        backCtx.Frames.Add(frame720);
        backCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 282, true, null,
            [new MaaOcrItem("返回", new MaaRect(320, 460, 120, 44), 0.98)], [], Sticky: true));
        Assert.False(action.Run(backCtx, new MaaActionParam(5, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"consume_ap","challenge_goal_value":50}""", 0, default)));
        var backSnap = sessions.GetSnapshot("cd-back");
        Assert.Equal(0, backSnap.DrinkTimes["Mini"]);
        Assert.Equal(0, backSnap.DrinkTimes["Half"]);
        Assert.Equal(0, backSnap.DrinkTimes["All"]);
        Assert.Equal(0, backSnap.DrinkTimes.TryGetValue(CombatDrinkAction.RestoredApKey, out var backRestored) ? backRestored : 0);
        Assert.Equal((int?)10, backSnap.RemainingAp);
        Assert.False(backCtx.ClickedBoxes.Contains(new MaaRect(320, 460, 120, 44)), "Must never click Back as confirm.");

        // 8. RunAutoRanpoil with challenge_goal_mode=challenge_count and challenge_goal_value=0 stops without spending Ranpoil
        var zeroRanpoilCtx = new ScriptedWave2ActionContext { SessionKey = "cd-back" };
        zeroRanpoilCtx.Frames.Add(frame720);
        zeroRanpoilCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 328, true, new MaaRect(400, 190, 200, 40),
            [new MaaOcrItem("DP 剩余: 5", new MaaRect(400, 190, 200, 40), 0.98)], []));
        Assert.False(action.Run(zeroRanpoilCtx, new MaaActionParam(6, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"auto_use_ranpoil":true,"challenge_goal_mode":"challenge_count","challenge_goal_value":0}""", 0, default)));
        Assert.Equal(0, sessions.GetSnapshot("cd-back").DrinkTimes["Ranpoil"]);
        Assert.Equal(0, zeroRanpoilCtx.ClickedBoxes.Count);

        // 9. C2: Hard budget.MaxSpentAp with unknown stageApCost (0) fails closed without drinking
        sessions.BeginRun("cd-unknown-cost", Path.Combine(tmp.Root, "cd_unknown.session.json"),
            new BudgetV1Document("budget.v1", "cd-unknown-cost", "dig", false, 80, 3, 2, 2, 2, true, false, now));
        sessions.Update("cd-unknown-cost", s =>
        {
            s.CurrentLang = "cn";
            s.StageApCost = 0;
            s.ConsumedAp = 0;
            s.RemainingAp = 5;
            s.ApUpperLimit = 101;
        });
        var unknownCostCtx = new ScriptedWave2ActionContext { SessionKey = "cd-unknown-cost" };
        unknownCostCtx.Frames.Add(frame720);
        Assert.False(action.Run(unknownCostCtx, new MaaActionParam(7, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"consume_ap","challenge_goal_value":50}""", 0, default)));
        Assert.Equal(0, sessions.GetSnapshot("cd-unknown-cost").SessionDrinkTimes["Half"]);
        Assert.Equal(0, sessions.GetSnapshot("cd-unknown-cost").SessionDrinkTimes["Mini"]);

        // 10. C2: ResetBattleState preserves session-wide budget accumulators across multi-task runs
        sessions.BeginRun("cd-multitask", Path.Combine(tmp.Root, "cd_multi.session.json"),
            new BudgetV1Document("budget.v1", "cd-multitask", "dig", false, 50, 2, 0, 1, 0, true, false, now));
        sessions.Update("cd-multitask", s =>
        {
            s.CurrentLang = "cn";
            s.StageApCost = 20;
            s.CompletedRuns = 1;
            s.SessionCompletedRuns = 1;
            s.ConsumedAp = 20;
            s.SessionConsumedAp = 20;
            s.ApUpperLimit = 101;
        });
        var multiDrinkCtx = new ScriptedWave2ActionContext { SessionKey = "cd-multitask" };
        multiDrinkCtx.Frames.Add(frame720);
        multiDrinkCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 282, true, null,
            [new MaaOcrItem("确定", new MaaRect(540, 460, 120, 44), 0.98)], []));
        Assert.True(action.Run(multiDrinkCtx, new MaaActionParam(8, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"consume_ap","challenge_goal_value":40}""", 0, default)));
        sessions.Update("cd-multitask", s => s.ResetBattleState());
        var afterReset = sessions.GetSnapshot("cd-multitask");
        Assert.Equal(0, afterReset.CompletedRuns);
        Assert.Equal(0, afterReset.ConsumedAp);
        Assert.Equal(0, afterReset.DrinkTimes["Half"]);
        Assert.Equal(1, afterReset.SessionCompletedRuns);
        Assert.Equal(20, afterReset.SessionConsumedAp);
        Assert.Equal(1, afterReset.SessionDrinkTimes["Half"]);

        // Task 2 after ResetBattleState MUST still see SessionDrinkTimes["Half"] == 1 and refuse drinking a 2nd Half potion!
        sessions.Update("cd-multitask", s => { s.CurrentLang = "cn"; s.StageApCost = 20; });
        var multiDrinkCtx2 = new ScriptedWave2ActionContext { SessionKey = "cd-multitask" };
        multiDrinkCtx2.Frames.Add(frame720);
        Assert.False(action.Run(multiDrinkCtx2, new MaaActionParam(9, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"consume_ap","challenge_goal_value":40}""", 0, default)));

        // 11. challenge_count enforces optional target_ap alongside budget.MaxSpentAp and fails closed when stageApCost <= 0
        sessions.BeginRun("cd-cc-ap", Path.Combine(tmp.Root, "cd_cc_ap.session.json"),
            new BudgetV1Document("budget.v1", "cd-cc-ap", "dig", false, 100, 5, 2, 2, 2, true, false, now));
        sessions.Update("cd-cc-ap", s =>
        {
            s.CurrentLang = "cn";
            s.StageApCost = 0;
            s.ConsumedAp = 0;
            s.SessionConsumedAp = 0;
            s.ApUpperLimit = 101;
        });
        var ccUnknownCostCtx = new ScriptedWave2ActionContext { SessionKey = "cd-cc-ap" };
        ccUnknownCostCtx.Frames.Add(frame720);
        Assert.False(action.Run(ccUnknownCostCtx, new MaaActionParam(10, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"challenge_count","challenge_goal_value":5,"target_ap":50}""", 0, default)));

        // With known stageApCost=25 and SessionConsumedAp=30, target_ap=50 blocks (30 + 25 > 50) even though budget.MaxSpentAp=100 allows
        sessions.Update("cd-cc-ap", s =>
        {
            s.StageApCost = 25;
            s.ConsumedAp = 0;
            s.SessionConsumedAp = 30;
        });
        var ccCapCtx = new ScriptedWave2ActionContext { SessionKey = "cd-cc-ap" };
        ccCapCtx.Frames.Add(frame720);
        Assert.False(action.Run(ccCapCtx, new MaaActionParam(11, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"challenge_count","challenge_goal_value":5,"target_ap":50}""", 0, default)));

        // Without budget, target_ap=50 with StageApCost=25 and ConsumedAp=25 allows drinking (25 + 25 <= 50)
        sessions.BeginRun("cd-cc-nobudget", Path.Combine(tmp.Root, "cd_cc_nb.session.json"));
        sessions.Update("cd-cc-nobudget", s =>
        {
            s.CurrentLang = "cn";
            s.StageApCost = 25;
            s.ConsumedAp = 25;
            s.SessionConsumedAp = 25;
            s.ApUpperLimit = 101;
        });
        var ccAllowCtx = new ScriptedWave2ActionContext { SessionKey = "cd-cc-nobudget" };
        ccAllowCtx.Frames.Add(frame720);
        ccAllowCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 282, true, null,
            [new MaaOcrItem("确定", new MaaRect(540, 460, 120, 44), 0.98)], []));
        Assert.True(action.Run(ccAllowCtx, new MaaActionParam(12, "Global.AutoCombat.Drink1", "CombatDrink",
            """{"challenge_goal_mode":"challenge_count","challenge_goal_value":5,"target_ap":50}""", 0, default)));

        sessions.EndRun("cd-cc-nobudget");
        sessions.EndRun("cd-cc-ap");
        sessions.EndRun("cd-multitask");
        sessions.EndRun("cd-unknown-cost");
        sessions.EndRun("cd-back");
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
        // P0-3: extensionless lookup resolves data/auto_combat/<name>.json (direct & subdirectory)
        File.WriteAllText(Path.Combine(acDir, "my_team.json"), """{"combat":{"auto_skill":true}}""");
        var subAcDir = Path.Combine(acDir, "nested");
        Directory.CreateDirectory(subAcDir);
        File.WriteAllText(Path.Combine(subAcDir, "sub_team.json"), """{"combat":{"auto_skill":false}}""");
        Assert.NotNull(AutoCombatAction.FindCombatConfig(tmp.Root, "my_team.json"));
        Assert.NotNull(AutoCombatAction.FindCombatConfig(tmp.Root, "my_team"));
        Assert.NotNull(AutoCombatAction.FindCombatConfig(tmp.Root, "sub_team"));
        Assert.NotNull(AutoCombatAction.FindCombatConfig(tmp.Root, "nested/sub_team"));

        // Domain-prefixed configs (formations/, supports/, combats/)
        foreach (var (domain, body) in new[]
        {
            ("formations", """{"type":"formation","team":{"LEADER":{"name":"moritaka","id":5}}}"""),
            ("supports", """{"type":"support","team":{"SUPPORT":{"rule":{"search_level":"free"}}}}"""),
            ("combats", """{"type":"combat","combat":{"auto_skill":true,"speed_4x":true}}""")
        })
        {
            var domDir = Path.Combine(acDir, domain);
            Directory.CreateDirectory(domDir);
            File.WriteAllText(Path.Combine(domDir, "preset_a.json"), body);
            Assert.NotNull(AutoCombatAction.FindCombatConfig(tmp.Root, $"{domain}/preset_a"));
            Assert.NotNull(AutoCombatAction.FindCombatConfig(tmp.Root, $"{domain}/preset_a.json"));
        }

        // P1-4: Explicit domain paths do not fall back across unrelated domains, and wildcards/control chars are rejected
        File.WriteAllText(Path.Combine(acDir, "supports", "missing.json"), """{"type":"support"}""");
        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(tmp.Root, "formations/missing"));
        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(tmp.Root, "formations/*"));
        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(tmp.Root, "formations/preset_?"));
        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(tmp.Root, "formations/bad\nname"));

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

        // P0-1a: Unconfirmed defeat retreat (only revive button exists) MUST NOT click revive AND MUST NOT invoke Global.GoBackToHomePage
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
        Assert.False(defeatCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"),
            "Unconfirmed defeat retreat must NOT invoke Global.GoBackToHomePage (risks Startup escalation clicking OK on revive modal).");

        // P0-1b: Retreat button clicked without subsequent transition confirmation -> returns false and skips Global.GoBackToHomePage
        var stuckRetreatCtx = new ScriptedWave2ActionContext { SessionKey = "ac-1" };
        stuckRetreatCtx.Frames.Add(dimFrame);
        stuckRetreatCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 0, true, null,
            [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.95)], []));
        stuckRetreatCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 120, true, null,
            [new MaaOcrItem("全队已被打倒", new MaaRect(400, 180, 260, 40), 0.97)], []));
        stuckRetreatCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 160, true, null,
            [new MaaOcrItem("撤退", new MaaRect(300, 460, 120, 44), 0.97)], [], Sticky: true));
        Assert.False(action.Run(stuckRetreatCtx, new MaaActionParam(1, "Global.AutoCombat", "AutoCombat", "", 0, default)));
        Assert.True(stuckRetreatCtx.ClickedBoxes.Count >= 1);
        Assert.False(stuckRetreatCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"),
            "Clicking retreat without confirming exit transition must NOT invoke Global.GoBackToHomePage.");

        // P0-1c: Confirmed defeat retreat (clicks 撤退 then confirms TopBack 返回 without revive prompt) invokes Global.GoBackToHomePage WITH on_error=[] override
        var confirmedRetreatCtx = new ScriptedWave2ActionContext { SessionKey = "ac-1" };
        confirmedRetreatCtx.Frames.Add(dimFrame);
        var retreatClicked = false;
        confirmedRetreatCtx.OnRunAction = act =>
        {
            if (act == "UtilsClick")
                retreatClicked = true;
        };
        confirmedRetreatCtx.OnRunRecognition = (entry, _, ov) =>
        {
            if (entry != "UtilsOCR")
                return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
            if (!retreatClicked && ov.Contains("[120,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(400, 180, 260, 40), "{}", [new MaaOcrItem("全队已被打倒", new MaaRect(400, 180, 260, 40), 0.97)], []);
            if (!retreatClicked && ov.Contains("[160,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(300, 460, 120, 44), "{}", [new MaaOcrItem("撤退", new MaaRect(300, 460, 120, 44), 0.97)], []);
            if (retreatClicked && ov.Contains("[4,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 20, 80, 40), "{}", [new MaaOcrItem("返回", new MaaRect(20, 20, 80, 40), 0.98)], []);
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.False(action.Run(confirmedRetreatCtx, new MaaActionParam(1, "Global.AutoCombat", "AutoCombat", "", 0, default)));
        Assert.Equal(1, confirmedRetreatCtx.ClickedBoxes.Count);
        Assert.Equal(1, confirmedRetreatCtx.ExecutedTaskCalls.Count);
        Assert.Equal("Global.GoBackToHomePage", confirmedRetreatCtx.ExecutedTaskCalls[0].Entry);
        var goBackOverride = JsonNode.Parse(confirmedRetreatCtx.ExecutedTaskCalls[0].OverrideJson)!.AsObject();
        Assert.Equal(0, goBackOverride["Global.GoBackToHomePage"]!["on_error"]!.AsArray().Count);
        Assert.Equal(0, goBackOverride["Global.RecoverToHomePage"]!["on_error"]!.AsArray().Count);

        // Pre-entry budget max_runs guard blocks battle entry immediately
        var cappedBudget = new BudgetV1Document("budget.v1", "ac-cap", "dig", false, 50, 1, 0, 0, 0, true, false, now);
        sessions.BeginRun("ac-cap", Path.Combine(tmp.Root, "ac_cap.session.json"), cappedBudget);
        sessions.Update("ac-cap", s => { s.CompletedRuns = 1; s.CombatSet = true; });
        var capCtx = new ScriptedWave2ActionContext { SessionKey = "ac-cap" };
        Assert.False(action.Run(capCtx, new MaaActionParam(2, "Global.AutoCombat", "AutoCombat", "", 0, default)));
        Assert.Equal(0, capCtx.ExecutedTasks.Count);

        // Pre-entry hard budget max_spent_ap with unknown StageApCost <= 0 fails closed without battle entry
        var apBudget = new BudgetV1Document("budget.v1", "ac-ap0", "dig", false, 50, 5, 0, 0, 0, true, false, now);
        sessions.BeginRun("ac-ap0", Path.Combine(tmp.Root, "ac_ap0.session.json"), apBudget);
        sessions.Update("ac-ap0", s => { s.StageApCost = 0; s.ConsumedAp = 0; s.SessionConsumedAp = 0; s.CombatSet = true; });
        var ap0Ctx = new ScriptedWave2ActionContext { SessionKey = "ac-ap0" };
        Assert.False(action.Run(ap0Ctx, new MaaActionParam(2, "Global.AutoCombat", "AutoCombat", "", 0, default)));
        Assert.Equal(0, ap0Ctx.ExecutedTasks.Count);
        sessions.EndRun("ac-ap0");

        // 6. Default NativeTimeoutGuard uses injected clock when timeoutGuard is null
        var customNow = now;
        var clockAction = new AutoCombatAction(tmp.Root, sessions, stateStore, tinyOcr: null, timeoutGuard: null, clock: () => customNow, log: msg => logs.Add(msg));
        sessions.BeginRun("ac-clk", Path.Combine(tmp.Root, "ac_clk.session.json"));
        sessions.Update("ac-clk", s => { s.CombatSet = true; s.AutoCombatMode = true; });
        var clkCtx = new ScriptedWave2ActionContext { SessionKey = "ac-clk" };
        clkCtx.Frames.Add(brightFrame);
        var clkRecogCalls = 0;
        clkCtx.OnRunRecognition = (entry, frame, ov) =>
        {
            clkRecogCalls++;
            if (clkRecogCalls >= 2)
                customNow = customNow.AddSeconds(350); // exceed default 300s timeout guard
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.False(clockAction.Run(clkCtx, new MaaActionParam(3, "Global.AutoCombat.ClockTest", "AutoCombat", "", 0, default)));
        Assert.True(clkRecogCalls < 20, $"Expected injected clock timeout to abort promptly, got {clkRecogCalls} recognition calls.");

        // 7. LoopCombat sleeps via SleepProbe instead of busy-spinning when a loop step references a missing character key
        File.WriteAllText(Path.Combine(acDir, "missing_char_loop.json"), """
        {
          "combat": { "auto_skill": false, "speed_4x": false, "mode": "script" },
          "fight": {
            "pos": { "1": [0, 0] },
            "action": {
              "0": { "char": "missing_char", "action": ["U"], "loop": true }
            }
          }
        }
        """);
        var loopNow = now;
        var loopCtx = new ScriptedWave2ActionContext { SessionKey = "ac-clk" };
        loopCtx.Frames.Add(brightFrame);
        var loopAction = new AutoCombatAction(
            tmp.Root,
            sessions,
            stateStore,
            tinyOcr: null,
            timeoutGuard: new NativeTimeoutGuard(() => loopNow),
            clock: () => loopNow.AddMilliseconds(loopCtx.Sleeps.Sum()),
            log: msg => logs.Add(msg),
            scriptWaitMaxSec: 1.0);
        loopCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsTemplateMatch", 647, true, new MaaRect(700, 400, 30, 30),
            [new MaaOcrItem("", new MaaRect(700, 400, 30, 30), 0.95)], []));
        loopCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry(
            "UtilsOCR", 0, true, null,
            [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], [], Sticky: true));
        Assert.False(loopAction.Run(loopCtx, new MaaActionParam(4, "Global.AutoCombat.LoopTest", "AutoCombat", "missing_char_loop.json", 0, default)));
        Assert.True(loopCtx.Sleeps.Count >= 2, $"Expected LoopCombat to call SleepProbe on zero-progress iterations, got {loopCtx.Sleeps.Count} sleeps.");

        // 8. EnableOptions retries a dropped OFF switch click after cooldown elapses and completes before _optionsDeadlineSec
        File.WriteAllText(Path.Combine(acDir, "options_retry_unit.json"), """
        {
          "combat": { "auto_skill": true, "speed_4x": false, "mode": "script" },
          "fight": {
            "pos": { "1": [0, 0] },
            "action": { "0": { "char": "1", "action": ["U"] } }
          }
        }
        """);
        sessions.BeginRun("ac-opt", Path.Combine(tmp.Root, "ac_opt.session.json"));
        sessions.Update("ac-opt", s => { s.CombatSet = false; s.AutoCombatMode = false; s.Counter = 1; });
        var optCtx = new ScriptedWave2ActionContext { SessionKey = "ac-opt" };
        optCtx.Frames.Add(brightFrame);
        var optStart = now;
        var optAction = new AutoCombatAction(
            tmp.Root,
            sessions,
            stateStore,
            tinyOcr: null,
            timeoutGuard: null,
            clock: () => optStart.AddMilliseconds(optCtx.Sleeps.Sum()),
            log: msg => logs.Add(msg),
            optionsDeadlineSec: 10.0);
        var optSwitchBox = new MaaRect(180, 340, 50, 36);
        var optBackBox = new MaaRect(1080, 95, 90, 40);
        var optCompleted = false;
        optCtx.OnRunAction = act =>
        {
            if (act == "UtilsSwipe")
            {
                optCtx.Frames.Clear();
                optCtx.Frames.Add(dimFrame);
            }
        };
        optCtx.OnRunRecognition = (entry, frame, ov) =>
        {
            var switchClicks = optCtx.ClickedBoxes.Count(b => b == optSwitchBox);
            var backClicks = optCtx.ClickedBoxes.Count(b => b == optBackBox);
            if (entry == "UtilsOCR" && ov.Contains("[500,", StringComparison.Ordinal))
            {
                return backClicks == 0
                    ? new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(540, 80, 100, 40), "{}", [new MaaOcrItem("设定", new MaaRect(540, 80, 100, 40), 0.99)], [])
                    : new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
            }
            if (entry == "UtilsOCR" && ov.Contains("[1050,", StringComparison.Ordinal))
            {
                return backClicks == 0
                    ? new MaaRecognitionDetail(1, entry, "OCR", true, optBackBox, "{}", [new MaaOcrItem("返回", optBackBox, 0.99)], [])
                    : new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
            }
            if (entry == "UtilsOCR" && ov.Contains("[170,", StringComparison.Ordinal))
            {
                // First click drops; second click (after cooldown) flips switch 1 to ON
                var midText = switchClicks >= 2 ? "ON" : "OFF";
                var items = new List<MaaOcrItem>
                {
                    new("ON", new MaaRect(180, 240, 50, 36), 0.98),
                    new(midText, optSwitchBox, 0.98),
                    new("ON", new MaaRect(180, 450, 50, 36), 0.98)
                };
                return new MaaRecognitionDetail(1, entry, "OCR", true, items[0].Box, "{}", items, items);
            }
            if (entry == "UtilsTemplateMatch")
                return new MaaRecognitionDetail(1, entry, "TemplateMatch", true, new MaaRect(700, 400, 30, 30), "{}", [new MaaOcrItem("", new MaaRect(700, 400, 30, 30), 0.95)], []);
            if (entry == "UtilsOCR" && ov.Contains("[0,", StringComparison.Ordinal))
            {
                if (!optCompleted)
                {
                    if (optCtx.ExecutedActions.Contains("UtilsSwipe"))
                    {
                        optCompleted = true;
                        return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
                    }
                    return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 12, 80, 32), "{}", [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], []);
                }
                return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
            }
            if (entry == "UtilsOCR" && ov.Contains("[424,", StringComparison.Ordinal) && optCompleted)
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(500, 645, 220, 40), "{}", [new MaaOcrItem("TOUCH SCREEN", new MaaRect(500, 645, 220, 40), 0.98)], []);
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.True(optAction.Run(optCtx, new MaaActionParam(5, "Global.AutoCombat.OptRetry", "AutoCombat", "options_retry_unit.json", 0, default)));
        Assert.Equal(2, optCtx.ClickedBoxes.Count(b => b == optSwitchBox));
        Assert.True(optCtx.Sleeps.Sum() >= 1500 && optCtx.Sleeps.Sum() < 10000, $"Expected retry after ~1.5s cooldown well before 10s deadline, elapsed={optCtx.Sleeps.Sum()}ms.");
        Assert.True(sessions.GetSnapshot("ac-opt").CombatSet, "Expected CombatSet=true when settings opened and options were configured.");

        // 9. Fast MENU brightness/patch polling: skips MENU OCR on bright unchanged frames, triggers OCR immediately on dim or changed patch
        sessions.BeginRun("ac-fast", Path.Combine(tmp.Root, "ac_fast.session.json"));
        sessions.Update("ac-fast", s => { s.CombatSet = true; s.AutoCombatMode = true; s.StageApCost = 25; s.Counter = 1; });
        var fastCtx = new ScriptedWave2ActionContext { SessionKey = "ac-fast" };
        var fastTicks = 0;
        var fastMenuOcrCalls = 0;
        var fastTouchOcrCalls = 0;
        var fastAction = new AutoCombatAction(tmp.Root, sessions, stateStore, tinyOcr: null, guard, () => now, msg => logs.Add(msg));
        // Build a bright frame with different luma inside MENU box to verify pixel-patch change detection too
        var changedBrightFrame = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3);
        for (var y = 0; y < 66; y++)
        {
            for (var x = 0; x < 160; x++)
            {
                var idx = (y * 1280 + x) * 3;
                changedBrightFrame.Data[idx] = 255;
                changedBrightFrame.Data[idx + 1] = 255;
                changedBrightFrame.Data[idx + 2] = 255;
            }
        }
        // Pre-fill 24 bright unchanged frames, then 1 dim frame -> total 25 ticks
        for (var f = 0; f < 24; f++)
            fastCtx.Frames.Add(brightFrame);
        fastCtx.Frames.Add(dimFrame);
        fastCtx.OnRunRecognition = (entry, frame, ov) =>
        {
            if (entry == "UtilsOCR" && ov.Contains("[0,", StringComparison.Ordinal))
            {
                fastMenuOcrCalls++;
                fastTicks++;
                if (ReferenceEquals(frame, dimFrame))
                    return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 12, 80, 32), "{}", [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], []);
            }
            if (entry == "UtilsOCR" && ov.Contains("[424,", StringComparison.Ordinal))
            {
                fastTouchOcrCalls++;
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(500, 645, 220, 40), "{}", [new MaaOcrItem("TOUCH SCREEN", new MaaRect(500, 645, 220, 40), 0.98)], []);
            }
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.True(fastAction.Run(fastCtx, new MaaActionParam(6, "Global.AutoCombat.FastPoll", "AutoCombat", "", 0, default)));
        // 24 bright frames = tick 0 (OCR) + 20 fast hits (0 OCR) + tick 21 (OCR refresh) + 2 fast hits (0 OCR), then dim frame (OCR) = 3 MENU OCR calls total!
        Assert.Equal(3, fastMenuOcrCalls, $"Expected 3 MENU OCR calls across 24 bright frames + 1 dim frame, got {fastMenuOcrCalls}.");
        Assert.Equal(1, fastTouchOcrCalls);

        // Also verify pixel-patch change on a bright non-MENU frame (luma diff > 28) triggers OCR immediately without waiting 20 hits
        sessions.BeginRun("ac-patch", Path.Combine(tmp.Root, "ac_patch.session.json"));
        sessions.Update("ac-patch", s => { s.CombatSet = true; s.AutoCombatMode = true; s.StageApCost = 25; s.Counter = 1; });
        var patchCtx = new ScriptedWave2ActionContext { SessionKey = "ac-patch" };
        patchCtx.Frames.Add(brightFrame);
        patchCtx.Frames.Add(brightFrame);
        patchCtx.Frames.Add(changedBrightFrame);
        var patchMenuOcrCalls = 0;
        patchCtx.OnRunRecognition = (entry, frame, ov) =>
        {
            if (entry == "UtilsOCR" && ov.Contains("[0,", StringComparison.Ordinal))
            {
                patchMenuOcrCalls++;
                if (ReferenceEquals(frame, changedBrightFrame))
                    return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 12, 80, 32), "{}", [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], []);
            }
            if (entry == "UtilsOCR" && ov.Contains("[424,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(500, 645, 220, 40), "{}", [new MaaOcrItem("TOUCH SCREEN", new MaaRect(500, 645, 220, 40), 0.98)], []);
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.True(fastAction.Run(patchCtx, new MaaActionParam(7, "Global.AutoCombat.PatchDiff", "AutoCombat", "", 0, default)));
        Assert.Equal(2, patchMenuOcrCalls, $"Expected 2 MENU OCR calls (frame 0 + changed bright frame 2), got {patchMenuOcrCalls}.");

        // P2-5a: Uniform bright frame (no dark glyph contrast) MUST NOT match cached MENU patch -> falls back to OCR
        var uniformBrightFrame = CreateBrightMenuFrame(includeDarkGlyphs: false);
        sessions.BeginRun("ac-uniform", Path.Combine(tmp.Root, "ac_uniform.session.json"));
        sessions.Update("ac-uniform", s => { s.CombatSet = true; s.AutoCombatMode = true; s.StageApCost = 25; s.Counter = 1; });
        var uniformCtx = new ScriptedWave2ActionContext { SessionKey = "ac-uniform" };
        uniformCtx.Frames.Add(brightFrame);
        uniformCtx.Frames.Add(brightFrame);
        uniformCtx.Frames.Add(uniformBrightFrame);
        var uniformMenuOcrCalls = 0;
        uniformCtx.OnRunRecognition = (entry, frame, ov) =>
        {
            if (entry == "UtilsOCR" && ov.Contains("[0,", StringComparison.Ordinal))
            {
                uniformMenuOcrCalls++;
                if (ReferenceEquals(frame, uniformBrightFrame))
                    return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 12, 80, 32), "{}", [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], []);
            }
            if (entry == "UtilsOCR" && ov.Contains("[424,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(500, 645, 220, 40), "{}", [new MaaOcrItem("TOUCH SCREEN", new MaaRect(500, 645, 220, 40), 0.98)], []);
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.True(fastAction.Run(uniformCtx, new MaaActionParam(71, "Global.AutoCombat.UniformBright", "AutoCombat", "", 0, default)));
        Assert.Equal(2, uniformMenuOcrCalls, $"Expected uniform bright frame to bypass fast-path and trigger OCR, got {uniformMenuOcrCalls} calls.");

        // P2-5b: Resolution change invalidates cached MENU patch and falls back to OCR
        var smallBrightFrame = CreateBrightMenuFrame(width: 640, height: 360);
        sessions.BeginRun("ac-res", Path.Combine(tmp.Root, "ac_res.session.json"));
        sessions.Update("ac-res", s => { s.CombatSet = true; s.AutoCombatMode = true; s.StageApCost = 25; s.Counter = 1; });
        var resCtx = new ScriptedWave2ActionContext { SessionKey = "ac-res" };
        resCtx.Frames.Add(brightFrame);
        resCtx.Frames.Add(smallBrightFrame);
        var resMenuOcrCalls = 0;
        resCtx.OnRunRecognition = (entry, frame, ov) =>
        {
            if (entry == "UtilsOCR" && ov.Contains("[0,", StringComparison.Ordinal))
            {
                resMenuOcrCalls++;
                if (ReferenceEquals(frame, smallBrightFrame))
                    return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 12, 80, 32), "{}", [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], []);
            }
            if (entry == "UtilsOCR" && ov.Contains("[424,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(500, 645, 220, 40), "{}", [new MaaOcrItem("TOUCH SCREEN", new MaaRect(500, 645, 220, 40), 0.98)], []);
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.True(fastAction.Run(resCtx, new MaaActionParam(72, "Global.AutoCombat.ResChange", "AutoCombat", "", 0, default)));
        Assert.Equal(2, resMenuOcrCalls, $"Expected resolution change to invalidate MENU cache and trigger OCR, got {resMenuOcrCalls} calls.");

        // 10. EnableOptions continues battle cleanly when MENU stays visible and settings never opens after >= 4 clicks,
        //     respecting 1.5s click cooldown and NOT permanently setting CombatSet=true.
        sessions.BeginRun("ac-noopt", Path.Combine(tmp.Root, "ac_noopt.session.json"));
        sessions.Update("ac-noopt", s => { s.CombatSet = false; s.AutoCombatMode = true; s.StageApCost = 25; s.Counter = 1; });
        var noOptLogs = new List<string>();
        var noOptCtx = new ScriptedWave2ActionContext { SessionKey = "ac-noopt" };
        noOptCtx.Frames.Add(brightFrame);
        var noOptAction = new AutoCombatAction(
            tmp.Root,
            sessions,
            stateStore,
            tinyOcr: null,
            timeoutGuard: null,
            clock: () => now.AddMilliseconds(noOptCtx.Sleeps.Sum()),
            log: msg => noOptLogs.Add(msg),
            optionsDeadlineSec: 45.0);
        var battleStarted = false;
        var sleepsAtBattleStart = int.MaxValue;
        noOptCtx.OnRunRecognition = (entry, frame, ov) =>
        {
            // MENU clicks >= 4 without settings opening -> transitions to battle completion after entering main loop
            var menuClicks = noOptCtx.ClickedBoxes.Count(b => b == new MaaRect(20, 12, 80, 32));
            if (menuClicks >= 4 && !battleStarted)
            {
                battleStarted = true;
                sleepsAtBattleStart = noOptCtx.Sleeps.Count;
            }
            if (entry == "UtilsOCR" && ov.Contains("[0,", StringComparison.Ordinal))
            {
                if (battleStarted && noOptCtx.Sleeps.Count >= sleepsAtBattleStart + 2)
                    return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 12, 80, 32), "{}", [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], []);
            }
            if (entry == "UtilsOCR" && ov.Contains("[424,", StringComparison.Ordinal) && battleStarted)
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(500, 645, 220, 40), "{}", [new MaaOcrItem("TOUCH SCREEN", new MaaRect(500, 645, 220, 40), 0.98)], []);
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.True(noOptAction.Run(noOptCtx, new MaaActionParam(8, "Global.AutoCombat.NoOpt", "AutoCombat", "", 0, default)));
        Assert.Equal(4, noOptCtx.ClickedBoxes.Count(b => b == new MaaRect(20, 12, 80, 32)));
        Assert.True(noOptCtx.Sleeps.Sum() >= 4500, $"Expected 1.5s cooldown between 4 MENU clicks (>= 4500ms), got {noOptCtx.Sleeps.Sum()}ms.");
        Assert.False(sessions.GetSnapshot("ac-noopt").CombatSet,
            "Grace exit when MENU never opened must NOT permanently set CombatSet=true.");
        Assert.True(noOptLogs.Any(l => l.Contains("MENU did not open; continuing battle with current in-game options.", StringComparison.Ordinal)),
            "Expected non-fatal continuation log when MENU does not open.");

        // 10b. P1-2: EnableOptions grace exit checks DetectComplete so defeat on grace exit is NEVER swallowed
        sessions.BeginRun("ac-noopt-defeat", Path.Combine(tmp.Root, "ac_noopt_defeat.session.json"));
        sessions.Update("ac-noopt-defeat", s => { s.CombatSet = false; s.AutoCombatMode = true; });
        var noOptDefeatCtx = new ScriptedWave2ActionContext { SessionKey = "ac-noopt-defeat" };
        noOptDefeatCtx.Frames.Add(brightFrame);
        var noOptDefeatAction = new AutoCombatAction(
            tmp.Root,
            sessions,
            stateStore,
            tinyOcr: null,
            timeoutGuard: null,
            clock: () => now.AddMilliseconds(noOptDefeatCtx.Sleeps.Sum()),
            log: msg => noOptLogs.Add(msg),
            optionsDeadlineSec: 45.0);
        noOptDefeatCtx.OnRunRecognition = (entry, _, ov) =>
        {
            var menuClicks = noOptDefeatCtx.ClickedBoxes.Count(b => b == new MaaRect(20, 12, 80, 32));
            if (entry == "UtilsOCR" && ov.Contains("[0,", StringComparison.Ordinal))
            {
                if (menuClicks >= 4)
                {
                    noOptDefeatCtx.Frames.Clear();
                    noOptDefeatCtx.Frames.Add(dimFrame);
                    return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
                }
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 12, 80, 32), "{}", [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], []);
            }
            if (menuClicks >= 4 && entry == "UtilsOCR" && ov.Contains("[120,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(400, 180, 260, 40), "{}", [new MaaOcrItem("全队已被打倒", new MaaRect(400, 180, 260, 40), 0.97)], []);
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.False(noOptDefeatAction.Run(noOptDefeatCtx, new MaaActionParam(81, "Global.AutoCombat.NoOptDefeat", "AutoCombat", "", 0, default)),
            "Grace exit must fail when DetectComplete detects defeat.");
        Assert.False(sessions.GetSnapshot("ac-noopt-defeat").CombatSet);

        // 10c. P1-2: EnableOptions deadline exit ONLY returns true when MENU is still confirmed visible (not on defeat/empty/settings screen)
        sessions.BeginRun("ac-deadline-fail", Path.Combine(tmp.Root, "ac_deadline_fail.session.json"));
        sessions.Update("ac-deadline-fail", s => { s.CombatSet = false; s.AutoCombatMode = true; });
        var dlFailCtx = new ScriptedWave2ActionContext { SessionKey = "ac-deadline-fail" };
        dlFailCtx.Frames.Add(brightFrame);
        var dlAction = new AutoCombatAction(
            tmp.Root,
            sessions,
            stateStore,
            tinyOcr: null,
            timeoutGuard: null,
            clock: () => now.AddMilliseconds(dlFailCtx.Sleeps.Sum()),
            log: msg => logs.Add(msg),
            optionsDeadlineSec: 1.0);
        var sawFirstMenu = false;
        dlFailCtx.OnRunRecognition = (entry, _, ov) =>
        {
            if (entry == "UtilsOCR" && ov.Contains("[0,", StringComparison.Ordinal))
            {
                if (!sawFirstMenu)
                {
                    sawFirstMenu = true;
                    return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(20, 12, 80, 32), "{}", [new MaaOcrItem("MENU", new MaaRect(20, 12, 80, 32), 0.99)], []);
                }
                // MENU disappears before deadline -> deadline exit must return false!
                return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
            }
            return new MaaRecognitionDetail(1, entry, "OCR", false, null, "{}", [], []);
        };
        Assert.False(dlAction.Run(dlFailCtx, new MaaActionParam(82, "Global.AutoCombat.DeadlineNoMenu", "AutoCombat", "", 0, default)),
            "Deadline exit must return false when MENU is no longer confirmed visible.");

        sessions.EndRun("ac-deadline-fail");
        sessions.EndRun("ac-noopt-defeat");
        sessions.EndRun("ac-res");
        sessions.EndRun("ac-uniform");
        sessions.EndRun("ac-noopt");
        sessions.EndRun("ac-patch");
        sessions.EndRun("ac-fast");
        sessions.EndRun("ac-opt");
        sessions.EndRun("ac-clk");
        sessions.EndRun("ac-cap");
        sessions.EndRun("ac-1");
        return Task.CompletedTask;
    }

    public static Task TestFormationActionAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 12, 26, 7, 0, 0, TimeSpan.Zero);
        var sessions = new NativeSessionStore();
        sessions.BeginRun("fm-1", Path.Combine(tmp.Root, "fm.session.json"));
        sessions.Update("fm-1", s => { s.CurrentLang = "cn"; s.AutoCombatMode = true; });
        var guard = new NativeTimeoutGuard(() => now);
        var logs = new List<string>();

        // 1. Pure helpers: param, char id, cost parser, cost error, confirm text
        Assert.Equal("", FormationAction.NormalizeParam(""));
        Assert.Equal("", FormationAction.NormalizeParam("{}"));
        Assert.Equal("", FormationAction.NormalizeParam("\"null\""));
        Assert.Equal("fire_farm.json", FormationAction.NormalizeParam("\"fire_farm.json\""));
        Assert.Equal("03", FormationAction.NormalizeCharacterId(JsonValue.Create(3)));
        Assert.Equal("07", FormationAction.NormalizeCharacterId(JsonValue.Create("7")));

        var parsedCost = FormationAction.ParseTeamCostText("TOTAL COST 42 / 80");
        Assert.True(parsedCost.HasValue);
        Assert.Equal(42, parsedCost!.Value.Current);
        Assert.Equal(80, parsedCost.Value.Max);
        Assert.True(FormationAction.IsCostErrorText("编队消耗超过上限，请减少消耗"));
        Assert.True(FormationAction.IsCostErrorText("Team cost exceeds maximum limit"));
        Assert.True(FormationAction.IsConfirmText("确定"));
        Assert.True(FormationAction.IsConfirmText("OK"));

        // 2. Title normalization: split box merge preferring SUPPORT + middle gap interpolation + SUB padding
        var rawTitles = new List<MaaOcrItem>
        {
            new("LEADER", new MaaRect(80, 102, 95, 28), 0.96),
            // Gap of ~344px (missing slot 2 at ~252) -> should interpolate MEMBER
            new("MEMBER", new MaaRect(424, 102, 95, 28), 0.95),
            new("SUP", new MaaRect(590, 102, 40, 28), 0.92),
            new("SUPPORT", new MaaRect(605, 102, 100, 28), 0.97)
        };
        var normalized = FormationAction.NormalizeTitleBoxes(rawTitles, minSlots: 6);
        Assert.Equal(6, normalized.Count);
        Assert.Equal("LEADER", normalized[0].Text);
        Assert.Equal("MEMBER", normalized[1].Text);
        Assert.Equal("SUPPORT", normalized[3].Text);
        Assert.Equal("SUB", normalized[5].Text);

        // 3. Target role map & combat role plan when SUPPORT moves from slot 4 to slot 6
        var teamCfg = JsonNode.Parse("""
        {
          "LEADER": { "name": "cthugha", "id": 1 },
          "2": { "name": "leannan", "id": 1 },
          "3": { "name": "fuxi", "id": 1 },
          "SUPPORT": { "position": 6 }
        }
        """)!.AsObject();
        var supTarget = FormationAction.GetSupportTargetPos(teamCfg);
        Assert.Equal(6, supTarget);
        var roleMap = FormationAction.BuildTargetRoleMap(teamCfg, supTarget);
        var plan = FormationAction.BuildCombatRolePlan(roleMap, supportSource: 4, supportTarget: 6, totalSlots: 6);
        Assert.Equal(3, plan.Count);
        Assert.Equal("LEADER", plan[1].RoleKey);
        Assert.Equal("2", plan[2].RoleKey);
        Assert.Equal("3", plan[3].RoleKey);

        // 4. Light-background empty-slot check in 88x88 modal box
        var modalFrame = CreateModalFrameWithBlankSlot();
        Assert.False(FormationAction.IsModalSlotBlankWhite(modalFrame, FormationAction.TeamModalSlotX[0], 200));
        Assert.True(FormationAction.IsModalSlotBlankWhite(modalFrame, FormationAction.TeamModalSlotX[1], 200));

        // 5. Fast current-team modal verification skips disband/rebuild when team matches
        var acDir = Path.Combine(tmp.Root, "data", "auto_combat");
        Directory.CreateDirectory(acDir);
        File.WriteAllText(Path.Combine(acDir, "match_team.json"), """
        {
          "team": {
            "LEADER": { "name": "cthugha", "id": 1 },
            "SUPPORT": { "position": 6 }
          }
        }
        """);

        var uiMeta = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["element"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["fire"] = "fight/element/element_fire.png" },
            ["weapon"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["magic"] = "fight/weapon/weapon_magic.png" },
            ["rarity"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["5"] = "fight/rarity/rarity_5.png" }
        };
        var charEntries = new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(StringComparer.OrdinalIgnoreCase)
        {
            ["cthugha"] = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["01"] = new("cthugha", "01", "fire", 5, "magic", "character/cthugha/01")
            }
        };
        var catalog = new TraverseMetadataCatalog(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            new Dictionary<string, string>(),
            characterEntries: charEntries,
            uiMetadata: uiMeta);

        var action = new FormationAction(
            tmp.Root,
            sessions,
            tinyOcr: null,
            guard,
            avatarIndexProvider: () => null,
            metadataProvider: () => catalog,
            log: msg => logs.Add(msg));
        Assert.Equal("Formation", action.Name);
        var deps = ((IMaaCustomHandlerDependencyProvider)action).Dependencies;
        Assert.True(deps.EffectiveRunTaskTargets.Contains("Global.GoBackToHomePage"));
        Assert.True(deps.EffectiveDirectRecognitionHandlers.Contains("TraverseMatch"));

        var matchCtx = new ScriptedWave2ActionContext { SessionKey = "fm-1" };
        for (var i = 0; i < 8; i++)
            matchCtx.Frames.Add(modalFrame);
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("40/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, true, new MaaRect(1120, 40, 44, 44), [], []));
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1015, true, new MaaRect(1035, 202, 168, 82),
            [new MaaOcrItem("选择中", new MaaRect(1035, 202, 168, 82), 0.99)], []));
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(543, 200, 88, 88),
            [new MaaOcrItem("", new MaaRect(543, 200, 88, 88), 0.97)], []));
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, true, new MaaRect(1120, 40, 44, 44), [], []));
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, false, null, [], []));
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null,
        [
            new MaaOcrItem("LEADER", new MaaRect(80, 102, 95, 30), 0.98),
            new MaaOcrItem("MEMBER", new MaaRect(252, 102, 95, 30), 0.98),
            new MaaOcrItem("MEMBER", new MaaRect(424, 102, 95, 30), 0.98),
            new MaaOcrItem("SUB", new MaaRect(596, 102, 80, 30), 0.98),
            new MaaOcrItem("SUB", new MaaRect(768, 102, 80, 30), 0.98),
            new MaaOcrItem("SUPPORT", new MaaRect(940, 102, 105, 30), 0.98)
        ], []));
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 863, true, new MaaRect(880, 18, 80, 38),
            [new MaaOcrItem("ON", new MaaRect(880, 18, 80, 38), 0.98)], []));

        Assert.True(action.Run(matchCtx, new MaaActionParam(1, "Global.AutoCombat.Formation", "Formation", "match_team.json", 0, default)));
        Assert.False(sessions.GetSnapshot("fm-1").AutoCombatMode);
        Assert.True(logs.Any(l => l.Contains("skipping disband and rebuild", StringComparison.Ordinal)));

        // 5b. AR-free preset whose modal characters match but SUPPORT is at wrong slot (slot 2 != target 6) MUST NOT skip rebuild
        var supMismatchLogs = new List<string>();
        var supMismatchAction = new FormationAction(
            tmp.Root,
            sessions,
            tinyOcr: null,
            guard,
            avatarIndexProvider: () => null,
            metadataProvider: () => catalog,
            log: msg => supMismatchLogs.Add(msg));
        var supMismatchCtx = new ScriptedWave2ActionContext { SessionKey = "fm-1" };
        for (var i = 0; i < 12; i++)
            supMismatchCtx.Frames.Add(modalFrame);
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("40/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, true, new MaaRect(1120, 40, 44, 44), [], []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1015, true, new MaaRect(1035, 202, 168, 82),
            [new MaaOcrItem("选择中", new MaaRect(1035, 202, 168, 82), 0.99)], []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(543, 200, 88, 88),
            [new MaaOcrItem("", new MaaRect(543, 200, 88, 88), 0.97)], []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, true, new MaaRect(1120, 40, 44, 44), [], []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("Global.TeamSelectClose", null, false, null, [], []));
        // TitleRoi during IsCurrentTeamMatching: SUPPORT is at slot 2 instead of target slot 6
        var slot2SupportTitles = new List<MaaOcrItem>
        {
            new("LEADER", new MaaRect(80, 102, 95, 30), 0.98),
            new("SUPPORT", new MaaRect(252, 102, 105, 30), 0.98),
            new("MEMBER", new MaaRect(424, 102, 95, 30), 0.98),
            new("MEMBER", new MaaRect(596, 102, 95, 30), 0.98),
            new("SUB", new MaaRect(768, 102, 80, 30), 0.98),
            new("SUB", new MaaRect(940, 102, 80, 30), 0.98)
        };
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot2SupportTitles, []));
        // Rebuild proceeds: reads post-disband cost (0/80), reads TitleRoi, places LEADER, reads cost (20/80), reads TitleRoi for SUPPORT drag
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("0/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot2SupportTitles, []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(180, 220, 90, 90),
            [new MaaOcrItem("", new MaaRect(180, 220, 90, 90), 0.96)], []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("20/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        supMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot2SupportTitles, []));
        Assert.True(supMismatchAction.Run(supMismatchCtx, new MaaActionParam(10, "Global.AutoCombat.Formation", "Formation", "match_team.json", 0, default)));
        Assert.False(supMismatchLogs.Any(l => l.Contains("skipping disband and rebuild", StringComparison.Ordinal)),
            "AR-free preset with wrong SUPPORT slot must trigger rebuild instead of fast-skipping.");
        Assert.True(supMismatchLogs.Any(l => l.Contains("formation completed", StringComparison.Ordinal)));

        // 5c. Post-shift AR equipping when SUPPORT moves 2->6 and 6->2, plus 90px missing-button failure
        var arMeta = new TraverseMetadataCatalog(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            new Dictionary<string, string> { ["ar_a"] = "ar/ar_a.png", ["ar_b"] = "ar/ar_b.png" },
            arEntries: new Dictionary<string, TraverseArEntry>(StringComparer.Ordinal)
            {
                ["ar_a"] = new("ar_a", "ar/ar_a.png", ["coin"], 0),
                ["ar_b"] = new("ar_b", "ar/ar_b.png", ["seed"], 0)
            },
            characterEntries: new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(StringComparer.OrdinalIgnoreCase)
            {
                ["cthugha"] = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    ["01"] = new("cthugha", "01", "", 0, "", "character/cthugha/01")
                },
                ["leannan"] = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    ["01"] = new("leannan", "01", "", 0, "", "character/leannan/01")
                }
            },
            uiMetadata: uiMeta);
        var arLogs = new List<string>();
        var arAction = new FormationAction(
            tmp.Root,
            sessions,
            tinyOcr: null,
            guard,
            avatarIndexProvider: () => null,
            metadataProvider: () => arMeta,
            log: msg => arLogs.Add(msg));

        // 5c-i: SUPPORT moves 2 -> 6; LEADER has no AR, slot 2 ("leannan") placed at pre-shift slot 3 (X=424) -> FinalPos 2 (X=252)
        File.WriteAllText(Path.Combine(acDir, "shift_2to6_ar.json"), """
        {
          "team": {
            "LEADER": { "name": "cthugha", "id": 1 },
            "2": { "name": "leannan", "id": 1, "AR": "ar_a" },
            "SUPPORT": { "position": 6 }
          }
        }
        """);
        var shift2to6Ctx = new ScriptedWave2ActionContext { SessionKey = "fm-1" };
        shift2to6Ctx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("0/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot2SupportTitles, []));
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(180, 220, 90, 90),
            [new MaaOcrItem("", new MaaRect(180, 220, 90, 90), 0.96)], []));
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("20/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(310, 220, 90, 90),
            [new MaaOcrItem("", new MaaRect(310, 220, 90, 90), 0.96)], []));
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("40/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot2SupportTitles, []));
        var arBtnSlot1 = new MaaRect(84, 620, 70, 40);
        var arBtnSlot2 = new MaaRect(256, 620, 70, 40);
        var arBtnSlot3 = new MaaRect(428, 620, 70, 40);
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 21, true, null,
            [new MaaOcrItem("AR", arBtnSlot1, 0.98), new MaaOcrItem("AR", arBtnSlot2, 0.98), new MaaOcrItem("AR", arBtnSlot3, 0.98)], []));
        shift2to6Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsFeatureMatch", 15, true, new MaaRect(240, 260, 100, 100),
            [new MaaOcrItem("", new MaaRect(240, 260, 100, 100), 0.96)], []));
        Assert.True(arAction.Run(shift2to6Ctx, new MaaActionParam(11, "Global.AutoCombat.Formation", "Formation", "shift_2to6_ar.json", 0, default)));
        Assert.True(shift2to6Ctx.ClickedBoxes.Contains(arBtnSlot2), "Post-shift AR button at slot 2 (X=256) must be clicked.");
        Assert.False(shift2to6Ctx.ClickedBoxes.Contains(arBtnSlot3), "Stale pre-shift slot 3 AR button must NOT be clicked.");
        Assert.False(shift2to6Ctx.ClickedBoxes.Contains(arBtnSlot1), "AR-free LEADER must NOT click slot 1 AR button.");

        // 5c-ii: SUPPORT moves 6 -> 2; slot 3 ("leannan") placed at pre-shift slot 2 (X=252) -> FinalPos 3 (X=424)
        File.WriteAllText(Path.Combine(acDir, "shift_6to2_ar.json"), """
        {
          "team": {
            "LEADER": { "name": "cthugha", "id": 1 },
            "3": { "name": "leannan", "id": 1, "AR": "ar_b" },
            "SUPPORT": { "position": 2 }
          }
        }
        """);
        var slot6SupportTitles = new List<MaaOcrItem>
        {
            new("LEADER", new MaaRect(80, 102, 95, 30), 0.98),
            new("MEMBER", new MaaRect(252, 102, 95, 30), 0.98),
            new("MEMBER", new MaaRect(424, 102, 95, 30), 0.98),
            new("SUB", new MaaRect(596, 102, 80, 30), 0.98),
            new("SUB", new MaaRect(768, 102, 80, 30), 0.98),
            new("SUPPORT", new MaaRect(940, 102, 105, 30), 0.98)
        };
        var shift6to2Ctx = new ScriptedWave2ActionContext { SessionKey = "fm-1" };
        shift6to2Ctx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("0/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot6SupportTitles, []));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(180, 220, 90, 90),
            [new MaaOcrItem("", new MaaRect(180, 220, 90, 90), 0.96)], []));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("20/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(310, 220, 90, 90),
            [new MaaOcrItem("", new MaaRect(310, 220, 90, 90), 0.96)], []));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("40/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot6SupportTitles, []));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 21, true, null,
            [new MaaOcrItem("AR", arBtnSlot1, 0.98), new MaaOcrItem("AR", arBtnSlot2, 0.98), new MaaOcrItem("AR", arBtnSlot3, 0.98)], []));
        shift6to2Ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsFeatureMatch", 15, true, new MaaRect(260, 260, 100, 100),
            [new MaaOcrItem("", new MaaRect(260, 260, 100, 100), 0.96)], []));
        Assert.True(arAction.Run(shift6to2Ctx, new MaaActionParam(12, "Global.AutoCombat.Formation", "Formation", "shift_6to2_ar.json", 0, default)));
        Assert.True(shift6to2Ctx.ClickedBoxes.Contains(arBtnSlot3), "Post-shift AR button at slot 3 (X=428) must be clicked when SUPPORT moves 6->2.");
        Assert.False(shift6to2Ctx.ClickedBoxes.Contains(arBtnSlot2), "Pre-shift slot 2 AR button must NOT be clicked.");

        // 5c-iii: Missing required AR button (> 90px away) fails closed and logs clear message
        arLogs.Clear();
        var missingArCtx = new ScriptedWave2ActionContext { SessionKey = "fm-1" };
        missingArCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        missingArCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("0/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        missingArCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot2SupportTitles, []));
        missingArCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(180, 220, 90, 90),
            [new MaaOcrItem("", new MaaRect(180, 220, 90, 90), 0.96)], []));
        missingArCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("20/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        missingArCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(310, 220, 90, 90),
            [new MaaOcrItem("", new MaaRect(310, 220, 90, 90), 0.96)], []));
        missingArCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("40/80", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        missingArCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null, slot2SupportTitles, []));
        // Only slot 3 AR button exists (X=428, dist=176px > 90px from expected slot 2 X=252)
        missingArCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 21, true, null,
            [new MaaOcrItem("AR", arBtnSlot3, 0.98)], []));
        Assert.False(arAction.Run(missingArCtx, new MaaActionParam(13, "Global.AutoCombat.Formation", "Formation", "shift_2to6_ar.json", 0, default)));
        Assert.True(arLogs.Any(l => l.Contains("failed to match AR button", StringComparison.Ordinal)));

        // 6. Disband & rebuild with TOTAL COST overload dismisses dialog and returns false
        var overloadCtx = new ScriptedWave2ActionContext { SessionKey = "fm-1" };
        overloadCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        overloadCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("0/50", new MaaRect(1140, 520, 80, 30), 0.99)], []));
        overloadCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 20, true, null,
            [new MaaOcrItem("LEADER", new MaaRect(80, 102, 90, 28), 0.98), new MaaOcrItem("SUPPORT", new MaaRect(252, 102, 100, 28), 0.98)], []));
        overloadCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(180, 220, 90, 90),
            [new MaaOcrItem("", new MaaRect(180, 220, 90, 90), 0.95)], []));
        overloadCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 1120, true, null,
            [new MaaOcrItem("58/50", new MaaRect(1140, 520, 80, 30), 0.98)], []));
        overloadCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 390, true, null,
            [new MaaOcrItem("编队消耗超过上限", new MaaRect(420, 260, 300, 40), 0.98)], []));
        overloadCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 520, true, null,
            [new MaaOcrItem("确定", new MaaRect(580, 470, 120, 44), 0.99)], []));

        Assert.False(action.Run(overloadCtx, new MaaActionParam(2, "Global.AutoCombat.Formation", "Formation", "match_team.json", 0, default)));
        Assert.True(overloadCtx.ClickedBoxes.Contains(new MaaRect(580, 470, 120, 44)));
        Assert.True(overloadCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"));

        sessions.EndRun("fm-1");
        return Task.CompletedTask;
    }

    public static Task TestSupportRuleEngineAsync()
    {
        var charEntries = new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(StringComparer.OrdinalIgnoreCase)
        {
            ["cthugha"] = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["01"] = new("cthugha", "01", "fire", 5, "magic", "character/cthugha/01")
            },
            ["leannan"] = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["01"] = new("leannan", "01", "wood", 4, "magic", "character/leannan/01")
            }
        };
        var arEntries = new Dictionary<string, TraverseArEntry>(StringComparer.Ordinal)
        {
            ["ar_coin_master"] = new("ar_coin_master", "ar/ar_coin_master.png", ["coin"], 5),
            ["ar_seed_boost"] = new("ar_seed_boost", "ar/ar_seed_boost.png", ["seed"], 4),
            ["ar_battle_only"] = new("ar_battle_only", "ar/ar_battle_only.png", ["atk_up"], 4)
        };
        var metadata = new TraverseMetadataCatalog(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            new Dictionary<string, string> { ["ar_coin_master"] = "ar/ar_coin_master.png", ["ar_seed_boost"] = "ar/ar_seed_boost.png" },
            arEntries: arEntries,
            characterEntries: charEntries);

        // 1. Indented filter tree + AR effect filter + tab planning + Info1/Info2 view planning
        var rawSupport = JsonNode.Parse("""
        {
          "rule": {
            "search_level": "preferred",
            "max_pages_per_tab": 3,
            "friend_mode": "prefer_friend",
            "filters": [
              { "indent": 0, "field": "character", "op": "eq", "value": "cthugha" },
              { "indent": 1, "or": true, "field": "character", "op": "eq", "value": "leannan" },
              { "indent": 0, "field": "ar_effect", "op": "eq", "value": "coin" },
              { "indent": 0, "not": true, "field": "AR_Lv", "op": "lt", "value": 50 }
            ],
            "sort": { "mode": "weighted", "weights": { "ATK": 1.0, "AR_Lv": 50.0 }, "descending": true },
            "fallback": "best_partial"
          }
        }
        """)!.AsObject();

        var rule = SupportRuleEngine.NormalizeSupportRule(rawSupport)!;
        Assert.NotNull(rule);
        var (need1, need2, needSeed) = SupportRuleEngine.RequiredInfoViews(rule);
        Assert.True(need1, "AR_Lv filter/sort requires Info1.");
        Assert.True(need2, "ATK sort requires Info2.");
        Assert.False(needSeed);

        var targets = SupportRuleEngine.ExtractTargetCharacters(rule, metadata);
        Assert.Equal(2, targets.Count);

        var arNames = SupportRuleEngine.ResolveArFilterNames(rule, metadata);
        Assert.Equal(1, arNames.Count);
        Assert.True(arNames.Contains("ar_coin_master"));

        var tabs = SupportRuleEngine.PlanSearchTabs(rule, metadata);
        Assert.Equal(3, tabs.Count);
        Assert.Equal("default", tabs[0]);
        Assert.Equal("fire", tabs[1]);
        Assert.Equal("wood", tabs[2]);

        // Test numeric search_level=4 tab count
        var numRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""{"rule":{"search_level":4}}""")!.AsObject())!;
        var numTabs = SupportRuleEngine.PlanSearchTabs(numRule, metadata);
        Assert.Equal(4, numTabs.Count);
        Assert.Equal("wood", numTabs[3]);

        // 2. Indented tree evaluation & scoring
        var c1 = new SupportCandidateCard { CharacterName = "cthugha", ArName = "ar_coin_master", ArMatched = true, Atk = 6000, ArLv = 40, IsFriend = true };
        var c2 = new SupportCandidateCard { CharacterName = "leannan", ArName = "ar_coin_master", ArMatched = true, Atk = 5800, ArLv = 80, IsFriend = false };
        var c3 = new SupportCandidateCard { CharacterName = "cthugha", ArName = "ar_coin_master", ArMatched = true, Atk = 6200, ArLv = 60, IsFriend = true };
        var c4 = new SupportCandidateCard { CharacterName = "cthugha", ArName = "ar_seed_boost", ArMatched = true, Atk = 9000, ArLv = 100, IsFriend = true };

        var sel = SupportRuleEngine.SelectBestByRule([c1, c2, c3, c4], rule, metadata);
        Assert.NotNull(sel.Best);
        Assert.False(sel.IsFallback);
        Assert.Equal(2, sel.MatchedCount); // c2 (5800 + 4000 = 9800) vs c3 (6200 + 3000 = 9200) -> c2 wins!
        Assert.Equal("leannan", sel.Best!.CharacterName);

        // 3. Custom expression rule using SupportRuleVm + areff ~= "coin|seed"
        var exprSupport = JsonNode.Parse("""
        {
          "rule": {
            "search_level": "free",
            "custom_filter": true,
            "filter_expression": "areff ~= \"coin|seed\" && ATK >= 6000",
            "sort": { "mode": "expression", "expression": "ATK + AR_Lv * 20", "descending": true },
            "fallback": "fail"
          }
        }
        """)!.AsObject();
        var exprRule = SupportRuleEngine.NormalizeSupportRule(exprSupport)!;
        var resolvedRegexArs = SupportRuleEngine.ResolveArFilterNames(exprRule, metadata);
        Assert.Equal(2, resolvedRegexArs.Count);
        Assert.True(resolvedRegexArs.Contains("ar_coin_master"));
        Assert.True(resolvedRegexArs.Contains("ar_seed_boost"));

        var exprSel = SupportRuleEngine.SelectBestByRule([c1, c2, c3, c4], exprRule, metadata);
        Assert.NotNull(exprSel.Best);
        Assert.Equal("ar_seed_boost", exprSel.Best!.ArName); // c4 has ATK=9000, AR_Lv=100 -> 11000

        // 4. Negated non-numeric filters (ne / !=) across all 5 fields + tab planning exclusion safety
        var negCardFireFriend = new SupportCandidateCard
        {
            CharacterName = "cthugha",
            Element = "fire",
            ArName = "ar_coin_master",
            ArMatched = true,
            IsFriend = true,
            Atk = 7000
        };
        var negCardWoodStranger = new SupportCandidateCard
        {
            CharacterName = "leannan",
            Element = "wood",
            ArName = "ar_seed_boost",
            ArMatched = true,
            IsFriend = false,
            Atk = 6500
        };
        var negRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""
        {
          "rule": {
            "search_level": "preferred",
            "filters": [
              { "field": "character", "op": "ne", "value": "cthugha" },
              { "field": "element", "op": "!=", "value": "fire" },
              { "field": "ar", "op": "ne", "value": "ar_coin_master" },
              { "field": "ar_effect", "op": "!=", "value": "coin" },
              { "field": "is_friend", "op": "ne", "value": true }
            ],
            "sort": { "mode": "atk", "descending": true },
            "fallback": "fail"
          }
        }
        """)!.AsObject())!;
        Assert.False(SupportRuleEngine.EvaluateFilterTree(negCardFireFriend, negRule.Filters, metadata).Matched);
        Assert.True(SupportRuleEngine.EvaluateFilterTree(negCardWoodStranger, negRule.Filters, metadata).Matched);
        Assert.Equal(0, SupportRuleEngine.ExtractTargetCharacters(negRule, metadata).Count);
        Assert.Equal((string?)null, SupportRuleEngine.ExtractRuleTargetElement(negRule, null, metadata));
        var negTabs = SupportRuleEngine.PlanSearchTabs(negRule, metadata);
        Assert.Equal(1, negTabs.Count);
        Assert.Equal("default", negTabs[0]);
        var negResolvedArs = SupportRuleEngine.ResolveArFilterNames(negRule, metadata);
        Assert.True(negResolvedArs.Contains("ar_coin_master"), "ResolveArFilterNames must still resolve AR names for negated ar/ar_effect filters.");

        // 5. Short sort mode aliases produce identical scores to canonical sort modes
        var aliasCard = new SupportCandidateCard
        {
            Level = 82,
            Skill = 95,
            SaLv = 47,
            ArLv = 64,
            Hp = 11200,
            Atk = 6300,
            SLevel = 12,
            SSkill = 8,
            SHp = 900,
            SAtk = 750,
            IsFriend = true
        };
        double ScoreForMode(string mode)
        {
            var r = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("{\"rule\":{\"sort\":{\"mode\":\"" + mode + "\",\"descending\":true}}}")!.AsObject())!;
            return SupportRuleEngine.ScoreCandidate(aliasCard, r);
        }
        Assert.Equal(ScoreForMode("level"), ScoreForMode("lv"));
        Assert.Equal(82.0, ScoreForMode("lv"));
        Assert.Equal(ScoreForMode("skill"), ScoreForMode("skl"));
        Assert.Equal(95.0, ScoreForMode("skl"));
        Assert.Equal(ScoreForMode("sa_lv"), ScoreForMode("sa"));
        Assert.Equal(ScoreForMode("sa_lv"), ScoreForMode("sal"));
        Assert.Equal(ScoreForMode("sa_lv"), ScoreForMode("salv"));
        Assert.Equal(ScoreForMode("sa_lv"), ScoreForMode("s_a_lv"));
        Assert.Equal(ScoreForMode("sa_lv"), ScoreForMode("s.a.lv"));
        Assert.Equal(47.0, ScoreForMode("sa"));
        Assert.Equal(ScoreForMode("ar_lv"), ScoreForMode("arlv"));
        Assert.Equal(64.0, ScoreForMode("arlv"));

        // 6. Weighted scoring sums all 11 canonical weight keys including seed stats and is_friend
        var weightedAllRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""
        {
          "rule": {
            "sort": {
              "mode": "weighted",
              "weights": {
                "ATK": 1.0,
                "HP": 0.1,
                "Level": 2.0,
                "Skill": 3.0,
                "S.A.Lv": 4.0,
                "AR_Lv": 5.0,
                "SLevel": 10.0,
                "SSkill": 20.0,
                "SHP": 0.5,
                "SATK": 2.0,
                "is_friend": 1000.0
              },
              "descending": true
            }
          }
        }
        """)!.AsObject())!;
        var expectedWeighted =
            1.0 * 6300 + 0.1 * 11200 + 2.0 * 82 + 3.0 * 95 + 4.0 * 47 + 5.0 * 64 +
            10.0 * 12 + 20.0 * 8 + 0.5 * 900 + 2.0 * 750 + 1000.0 * 1.0;
        Assert.Equal(expectedWeighted, SupportRuleEngine.ScoreCandidate(aliasCard, weightedAllRule));
        var nonFriendAliasCard = new SupportCandidateCard
        {
            Level = 82, Skill = 95, SaLv = 47, ArLv = 64, Hp = 11200, Atk = 6300,
            SLevel = 12, SSkill = 8, SHp = 900, SAtk = 750, IsFriend = false
        };
        Assert.Equal(expectedWeighted - 1000.0, SupportRuleEngine.ScoreCandidate(nonFriendAliasCard, weightedAllRule));

        // 7. Formula sort mode alias ("formula" -> "expression"): normalization, RequiredInfoViews, VM scoring, and SelectBestByRule
        Assert.Equal("expression", SupportRuleEngine.NormalizeSortMode("formula"));
        Assert.Equal("expression", SupportRuleVocabulary.NormalizeSortMode("FORMULA"));
        Assert.Equal("expression", SupportRuleVocabulary.NormalizeSortMode("expression"));

        var formulaRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""
        {
          "rule": {
            "sort": {
              "mode": "formula",
              "formula": "0.4 * HP + 0.6 * ATK + 50 * AR_Lv + 100 * is_friend",
              "descending": true
            }
          }
        }
        """)!.AsObject())!;
        Assert.Equal("expression", formulaRule.Sort.Mode);
        var (formulaNeedsInfo1, formulaNeedsInfo2, _) = SupportRuleEngine.RequiredInfoViews(formulaRule);
        Assert.True(formulaNeedsInfo1);
        Assert.True(formulaNeedsInfo2);

        // Candidate A has higher Level/Skill (wins default composite), Candidate B has higher formula score
        var candA = new SupportCandidateCard
        {
            CharacterName = "cand-a",
            Level = 90,
            Skill = 100,
            SaLv = 100,
            Hp = 5000,
            Atk = 2000,
            ArLv = 1,
            IsFriend = false
        };
        var candB = new SupportCandidateCard
        {
            CharacterName = "cand-b",
            Level = 50,
            Skill = 10,
            SaLv = 1,
            Hp = 15000,
            Atk = 8000,
            ArLv = 80,
            IsFriend = true
        };
        var expectedScoreA = 0.4 * 5000 + 0.6 * 2000 + 50 * 1 + 100 * 0;
        var expectedScoreB = 0.4 * 15000 + 0.6 * 8000 + 50 * 80 + 100 * 1;
        Assert.Equal(expectedScoreA, SupportRuleEngine.ScoreCandidate(candA, formulaRule));
        Assert.Equal(expectedScoreB, SupportRuleEngine.ScoreCandidate(candB, formulaRule));
        var formulaSel = SupportRuleEngine.SelectBestByRule([candA, candB], formulaRule);
        Assert.NotNull(formulaSel.Best);
        Assert.Equal("cand-b", formulaSel.Best!.CharacterName);

        // 8. Shared element/tab alias parity across SupportRuleVocabulary, SupportRuleEngine, SupportRuleVm, and SelectSupportAction
        (string Alias, string Canonical)[] aliasPairs =
        [
            ("aether", "light"),
            ("shadow", "dark"),
            ("nether", "dark"),
            ("valiant", "evil"),
            ("infernal", "evil"),
            ("omnipotent", "all"),
            ("god", "default"),
            ("free", "default"),
            ("天", "light"),
            ("光", "light"),
            ("冥", "dark"),
            ("暗", "dark"),
            ("闇", "dark"),
            ("魔", "evil"),
            ("全", "all")
        ];
        foreach (var (alias, canonical) in aliasPairs)
        {
            Assert.Equal(canonical, SupportRuleVocabulary.NormalizeTabKey(alias));
            Assert.Equal(canonical, SelectSupportAction.NormalizeSupportTab(alias));
        }

        // search_elements & PlanSearchTabs normalize aliases
        var aliasSearchRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""
        {
          "rule": {
            "search_elements": ["aether", "shadow", "valiant", "omnipotent", "god"]
          }
        }
        """)!.AsObject())!;
        Assert.Equal(5, aliasSearchRule.SearchElements.Count);
        Assert.Equal("light", aliasSearchRule.SearchElements[0]);
        Assert.Equal("dark", aliasSearchRule.SearchElements[1]);
        Assert.Equal("evil", aliasSearchRule.SearchElements[2]);
        Assert.Equal("all", aliasSearchRule.SearchElements[3]);
        Assert.Equal("default", aliasSearchRule.SearchElements[4]);

        var aliasTargetRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""
        {
          "rule": {
            "search_level": "preferred",
            "custom_filter": true,
            "filter_expression": "elem == 'shadow'",
            "fallback": "fail"
          }
        }
        """)!.AsObject())!;
        Assert.Equal("dark", SupportRuleEngine.ExtractRuleTargetElement(aliasTargetRule));
        var plannedDarkTabs = SupportRuleEngine.PlanSearchTabs(aliasTargetRule, preferredElement: "shadow");
        Assert.Equal("dark", plannedDarkTabs[0]);

        // SupportRuleVm + SupportRuleEngine.SelectBestByRule normalize both candidate element and filter literal
        var darkCandCanonical = new SupportCandidateCard { Element = "dark" };
        var darkCandAlias = new SupportCandidateCard { Element = "shadow" };
        var darkCandNether = new SupportCandidateCard { Element = "nether" };
        var lightCandAlias = new SupportCandidateCard { Element = "aether" };
        var evilCandAlias = new SupportCandidateCard { Element = "infernal" };

        Assert.Equal(1, SupportRuleEngine.SelectBestByRule([darkCandCanonical], aliasTargetRule).MatchedCount);
        Assert.Equal(1, SupportRuleEngine.SelectBestByRule([darkCandAlias], aliasTargetRule).MatchedCount);
        Assert.Equal(1, SupportRuleEngine.SelectBestByRule([darkCandNether], aliasTargetRule).MatchedCount);
        Assert.Equal(0, SupportRuleEngine.SelectBestByRule([lightCandAlias], aliasTargetRule).MatchedCount);

        var aetherExprRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""
        {
          "rule": {
            "custom_filter": true,
            "filter_expression": "elem == 'aether'",
            "fallback": "fail"
          }
        }
        """)!.AsObject())!;
        Assert.Equal(1, SupportRuleEngine.SelectBestByRule([lightCandAlias], aetherExprRule).MatchedCount);
        Assert.Equal(1, SupportRuleEngine.SelectBestByRule([new SupportCandidateCard { Element = "light" }], aetherExprRule).MatchedCount);
        Assert.Equal(0, SupportRuleEngine.SelectBestByRule([darkCandCanonical], aetherExprRule).MatchedCount);

        var valiantStructRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""
        {
          "rule": {
            "search_level": "preferred",
            "filters": [
              { "field": "element", "op": "==", "value": "valiant" }
            ],
            "fallback": "fail"
          }
        }
        """)!.AsObject())!;
        Assert.Equal("evil", SupportRuleEngine.ExtractRuleTargetElement(valiantStructRule));
        var plannedEvilTabs = SupportRuleEngine.PlanSearchTabs(valiantStructRule);
        Assert.True(plannedEvilTabs.Contains("evil"));
        Assert.Equal(1, SupportRuleEngine.SelectBestByRule([evilCandAlias], valiantStructRule).MatchedCount);
        Assert.Equal(1, SupportRuleEngine.SelectBestByRule([new SupportCandidateCard { Element = "evil" }], valiantStructRule).MatchedCount);
        Assert.Equal(0, SupportRuleEngine.SelectBestByRule([darkCandCanonical], valiantStructRule).MatchedCount);

        return Task.CompletedTask;
    }

    public static Task TestSelectSupportActionAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 12, 26, 7, 30, 0, TimeSpan.Zero);
        var sessions = new NativeSessionStore();
        sessions.BeginRun("ss-1", Path.Combine(tmp.Root, "ss.session.json"));
        var guard = new NativeTimeoutGuard(() => now);
        var logs = new List<string>();
        var replayFile = Path.Combine(tmp.Root, "support_replay_out.jsonl");

        var action = new SelectSupportAction(
            tmp.Root,
            sessions,
            tinyOcr: null,
            guard,
            avatarIndexProvider: () => null,
            metadataProvider: () => TraverseMetadataCatalog.Empty,
            clock: () => now,
            randomInt: (min, max) => (min + max) / 2,
            replayDumpPathOverride: replayFile,
            log: msg => logs.Add(msg));

        Assert.Equal("SelectSupport", action.Name);
        var deps = ((IMaaCustomHandlerDependencyProvider)action).Dependencies;
        Assert.True(deps.EffectiveRunTaskTargets.Contains("Global.GoBackToHomePage"));
        Assert.True(deps.EffectiveDirectRecognitionHandlers.Contains("TraverseMatch"));
        Assert.True(deps.EffectiveDirectRecognitionHandlers.Contains("GroupAvatarInfo"));

        // 1. Multi-tab (default + fire), multi-page scan where winner is on tab "default" page 0,
        //    requiring switch back to "default" + scroll-to-top + exact live relocation + replay dump!
        var ctx = new ScriptedWave2ActionContext { SessionKey = "ss-1" };
        ctx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));

        // Tab labels sequence:
        // 1) ClickSupportTab("default") -> sees "FREE" already active
        // 2) ClickSupportTab("fire") -> sees "FREE" -> clicks fire tab (212, 131)
        // 3) SwitchAndVerifySupportTab("default") -> sees "火" -> clicks default tab (145, 131)
        // 4) VerifySupportTabActive("default") -> sees "FREE"
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], []));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], []));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("火", new MaaRect(18, 108, 70, 32), 0.99)], []));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));

        // Info2 mode active
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));

        // Support list OCR responses:
        // Scan 1: default page 0 -> WinnerCard (ATK 8800, y=240 -> box y=200)
        var pageDefault0 = MakeSupportPageOcr("SecretIgnAlpha", 120, 240, 85, 13500, 8800, isFriend: true);
        // Scan 2: default page 1 -> WeakerCard (ATK 5100, y=420)
        var pageDefault1 = MakeSupportPageOcr("SecretIgnBeta", 95, 420, 70, 9500, 5100, isFriend: false);
        // Scan 3: fire page 0 (zigzag up from depth 1) -> FireCard (ATK 6200, y=380)
        var pageFire0 = MakeSupportPageOcr("SecretIgnGamma", 105, 380, 75, 11000, 6200, isFriend: false);
        // Scan 4: fire page 1 -> same fingerprint to stop
        // Scan 5+: relocation on default page 0 -> WinnerCard now at y=300 (shifted down 60px!)
        var pageRelocated = MakeSupportPageOcr("SecretIgnAlpha", 120, 300, 85, 13500, 8800, isFriend: true);

        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault1));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageFire0));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageFire0));
        ctx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageRelocated, Sticky: true));

        var ruleParam = """
        {
          "rule": {
            "search_level": "custom",
            "search_elements": ["default", "fire"],
            "max_pages_per_tab": 2,
            "friend_mode": "prefer_friend",
            "sort": { "mode": "atk", "descending": true },
            "fallback": "highest_atk"
          }
        }
        """;
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Global.AutoCombat.SelectSupport", "SelectSupport", ruleParam, 0, default)));

        // Final click MUST be inside the RELOCATED box (y=300 -> cardTop=238 -> box.Y=260..355), NOT stale scan box (box.Y=200)!
        Assert.True(ctx.ClickedPoints.Count >= 3); // fire tab click, default tab click, final card click
        var finalClick = ctx.ClickedPoints[^1];
        Assert.True(finalClick.X is >= 730 and <= 950, $"Final click X={finalClick.X} out of card box.");
        Assert.True(finalClick.Y is >= 260 and <= 355, $"Final click Y={finalClick.Y} did not hit relocated card box [260..355].");

        // Verify support_replay.v1 JSONL dump written & strictly PII-sanitized
        Assert.True(File.Exists(replayFile), "Expected support_replay.v1 JSONL dump file.");
        var rawJsonl = File.ReadAllText(replayFile);
        Assert.False(rawJsonl.Contains("SecretIgnAlpha", StringComparison.Ordinal), "Replay dump must strip player IGN PII.");
        var lineObj = JsonNode.Parse(rawJsonl.Trim())!.AsObject();
        Assert.Equal(1, lineObj["schema_version"]!.GetValue<int>());
        Assert.Equal(3, lineObj["pages_scanned"]!.GetValue<int>());
        var selObj = lineObj["selected"]!.AsObject();
        Assert.Equal(8800, selObj["ATK"]!.GetValue<int>());
        Assert.True(selObj["is_friend"]!.GetValue<bool>());

        // 2. Relocation failure (live screen shows completely different card) MUST fail closed (refuse stale click!)
        var staleCtx = new ScriptedWave2ActionContext { SessionKey = "ss-1" };
        staleCtx.Frames.Add(ScriptedWave2ActionContext.CreateFrame("blank_720p"));
        staleCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        staleCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        staleCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        staleCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault1));
        staleCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], MakeSupportPageOcr("StrangerOther", 50, 240, 40, 4000, 2000, false), Sticky: true));

        var singleTab2Pages = """{"rule":{"search_level":"free","max_pages_per_tab":2,"sort":{"mode":"atk","descending":true}}}""";
        Assert.False(action.Run(staleCtx, new MaaActionParam(2, "Global.AutoCombat.SelectSupport", "SelectSupport", singleTab2Pages, 0, default)));
        Assert.Equal(0, staleCtx.ClickedPoints.Count); // NEVER clicked stale coordinate!
        Assert.True(staleCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"));

        // 3. Non-blank AR-only relocation: (a) matching AR via TraverseMatch succeeds, (b) mismatched live AR rejected, (c) unidentified AR fails closed
        var (arOnlyIndex, arCoinPatch, arWrongPatch) = CreateSyntheticTwoArIndex();
        var frameWithCoinAr = CreateNonBlankSupportFrameWithArPatch(arCoinPatch, bandY0: 178, bandY1: 302);
        var frameWithWrongAr = CreateNonBlankSupportFrameWithArPatch(arWrongPatch, bandY0: 178, bandY1: 302);
        Assert.False(SelectSupportAction.IsEmptyArSlot(frameWithCoinAr, 178, 302), "Synthetic AR frame must not be treated as empty AR slot.");
        var coinCheck = AvatarIdentifierV2.IdentifyArRegion(frameWithCoinAr, new MaaRect(611, 178, 104, 124), arOnlyIndex);
        Assert.True(coinCheck.Matched && coinCheck.ArKey == "ar_coin_master", $"Expected ar_coin_master, got matched={coinCheck.Matched} key={coinCheck.ArKey} score={coinCheck.Score}");
        var wrongCheck = AvatarIdentifierV2.IdentifyArRegion(frameWithWrongAr, new MaaRect(611, 178, 104, 124), arOnlyIndex);
        Assert.True(wrongCheck.Matched && wrongCheck.ArKey == "ar_wrong_card", $"Expected ar_wrong_card, got matched={wrongCheck.Matched} key={wrongCheck.ArKey} score={wrongCheck.Score}");

        var arOnlyRule = """{"rule":{"search_level":"free","max_pages_per_tab":2,"filters":[{"field":"ar","op":"eq","value":"ar_coin_master"}],"sort":{"mode":"atk","descending":true},"fallback":"fail"}}""";

        // 3a: Matching AR-only relocation (null avatar index -> TraverseMatch AR fallback confirms ar_coin_master)
        var arMatchAction = new SelectSupportAction(
            tmp.Root, sessions, tinyOcr: null, guard,
            avatarIndexProvider: () => null,
            metadataProvider: () => TraverseMetadataCatalog.Empty,
            clock: () => now,
            randomInt: (min, max) => (min + max) / 2,
            replayDumpPathOverride: "",
            log: msg => logs.Add(msg));
        var arMatchCtx = new ScriptedWave2ActionContext { SessionKey = "ss-1" };
        arMatchCtx.Frames.Add(frameWithCoinAr);
        arMatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        arMatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        arMatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arMatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault1));
        arMatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arMatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arMatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arMatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(611, 178, 104, 124), [new MaaOcrItem("", new MaaRect(611, 178, 104, 124), 0.95)], [], Sticky: true));
        Assert.True(arMatchAction.Run(arMatchCtx, new MaaActionParam(3, "Global.AutoCombat.SelectSupport", "SelectSupport", arOnlyRule, 0, default)));
        Assert.Equal(1, arMatchCtx.ClickedPoints.Count);

        // 3b: Mismatched live AR rejected via AvatarIdentifierV2.IdentifyArRegion even without targetChar
        var arMismatchAction = new SelectSupportAction(
            tmp.Root, sessions, tinyOcr: null, guard,
            avatarIndexProvider: () => arOnlyIndex,
            metadataProvider: () => TraverseMetadataCatalog.Empty,
            clock: () => now,
            randomInt: (min, max) => (min + max) / 2,
            replayDumpPathOverride: "",
            log: msg => logs.Add(msg));
        var arMismatchCtx = new ScriptedWave2ActionContext { SessionKey = "ss-1" };
        // Scan page 0 sees ar_coin_master, scan page 1 sees weaker card, relocation sees frameWithWrongAr (ar_wrong_card)!
        arMismatchCtx.Frames.Add(frameWithCoinAr);
        arMismatchCtx.Frames.Add(frameWithCoinAr);
        arMismatchCtx.Frames.Add(frameWithWrongAr);
        arMismatchCtx.Frames.Add(frameWithWrongAr);
        arMismatchCtx.Frames.Add(frameWithWrongAr);
        arMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        arMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        arMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault1));
        arMismatchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0, Sticky: true));
        Assert.False(arMismatchAction.Run(arMismatchCtx, new MaaActionParam(4, "Global.AutoCombat.SelectSupport", "SelectSupport", arOnlyRule, 0, default)));
        Assert.Equal(0, arMismatchCtx.ClickedPoints.Count);
        Assert.True(arMismatchCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"));

        // 3c: Unidentified AR on non-blank frame fails closed (TraverseMatch hits during scan, misses during relocation)
        var arUnidentifiedCtx = new ScriptedWave2ActionContext { SessionKey = "ss-1" };
        arUnidentifiedCtx.Frames.Add(frameWithCoinAr);
        arUnidentifiedCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        arUnidentifiedCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        arUnidentifiedCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arUnidentifiedCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault1));
        arUnidentifiedCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0, Sticky: true));
        // Scan page 0 hits TraverseMatch for ar_coin_master, then page 1 + relocation miss!
        arUnidentifiedCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, true, new MaaRect(611, 178, 104, 124), [new MaaOcrItem("", new MaaRect(611, 178, 104, 124), 0.95)], []));
        arUnidentifiedCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, false, null, [], [], Sticky: true));
        Assert.False(arMatchAction.Run(arUnidentifiedCtx, new MaaActionParam(5, "Global.AutoCombat.SelectSupport", "SelectSupport", arOnlyRule, 0, default)));
        Assert.Equal(0, arUnidentifiedCtx.ClickedPoints.Count);
        Assert.True(arUnidentifiedCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"));

        // 3d: AR-only AvatarIndexV2 (CharCount == 0, ArCount > 0) enriches & relocates via V2 without TraverseMatch
        var arV2OnlyCtx = new ScriptedWave2ActionContext { SessionKey = "ss-1" };
        arV2OnlyCtx.Frames.Add(frameWithCoinAr);
        arV2OnlyCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        arV2OnlyCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        arV2OnlyCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arV2OnlyCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault1));
        arV2OnlyCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arV2OnlyCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        arV2OnlyCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        Assert.True(arMismatchAction.Run(arV2OnlyCtx, new MaaActionParam(6, "Global.AutoCombat.SelectSupport", "SelectSupport", arOnlyRule, 0, default)));
        Assert.Equal(1, arV2OnlyCtx.ClickedPoints.Count);

        // 4. Legacy V1 AR miss fallback: when TraverseMatch misses on all scanned pages, card.ArName is cleared so
        //    multi-page relocation on a non-blank frame does not falsely trigger targetAr fail-closed rejection.
        var legacyMissCtx = new ScriptedWave2ActionContext { SessionKey = "ss-1" };
        legacyMissCtx.Frames.Add(frameWithWrongAr);
        legacyMissCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        legacyMissCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        legacyMissCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault1));
        legacyMissCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault1));
        legacyMissCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageDefault0));
        legacyMissCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("TraverseMatch", null, false, null, [], [], Sticky: true));
        var legacyArParam = """{"AR":"ar_coin_master","ATK":5000}""";
        Assert.True(arMatchAction.Run(legacyMissCtx, new MaaActionParam(7, "Global.AutoCombat.SelectSupport", "SelectSupport", legacyArParam, 0, default)));
        Assert.Equal(1, legacyMissCtx.ClickedPoints.Count);

        sessions.EndRun("ss-1");
        return Task.CompletedTask;
    }

    public static Task TestWave3ModuleAnd17HandlerCatalogAsync()
    {
        using var tmp = new TempDir();
        var (autoMode, autoSelected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("auto");
        Assert.Equal("auto", autoMode);
        Assert.Equal(17, autoSelected.Count);
        Assert.True(autoSelected.Contains("AutoCombat"));
        Assert.True(autoSelected.Contains("CombatDrink"));
        Assert.True(autoSelected.Contains("Formation"));
        Assert.True(autoSelected.Contains("SelectSupport"));

        var (_, wave3Selected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("wave3");
        Assert.Equal(4, wave3Selected.Count);
        Assert.Equal("AutoCombat", wave3Selected[0]);
        Assert.Equal("CombatDrink", wave3Selected[1]);
        Assert.Equal("Formation", wave3Selected[2]);
        Assert.Equal("SelectSupport", wave3Selected[3]);

        var reg = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "auto");
        Assert.Equal(17, reg.Count);
        Assert.Equal(15, reg.RegisteredActionNames.Count);
        Assert.Equal(2, reg.RegisteredRecognitionNames.Count);

        Assert.True(reg.TryGetActionDependencies(CombatDrinkAction.HandlerName, out var cdDeps));
        Assert.True(cdDeps!.EffectiveRunTaskTargets.Contains("Global.GoBackToHomePage"));
        Assert.True(reg.TryGetActionDependencies(AutoCombatAction.HandlerName, out var acDeps));
        Assert.True(acDeps!.EffectiveRunTaskTargets.Contains("Global.AutoCombat.Enable"));
        Assert.True(reg.TryGetActionDependencies(FormationAction.HandlerName, out var fmDeps));
        Assert.True(fmDeps!.EffectiveDirectRecognitionHandlers.Contains("TraverseMatch"));
        Assert.True(reg.TryGetActionDependencies(SelectSupportAction.HandlerName, out var ssDeps));
        Assert.True(ssDeps!.EffectiveDirectRecognitionHandlers.Contains("GroupAvatarInfo"));

        var diag = NativeAgentCatalog.Default.BuildDiagnosticCheck(reg, "auto", tmp.Root);
        Assert.Equal("ok", diag.Status);
        Assert.Contains("modules=wave1,wave2,wave2b,wave3", diag.Message);
        Assert.Contains("Formation", diag.Message);
        Assert.Contains("SelectSupport", diag.Message);
        return Task.CompletedTask;
    }

    public static Task TestZeroPythonCutoverAsync()
    {
        using var tmp = new TempDir();
        var reg = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "auto");

        // 1. Always-on synthetic multi-entry pipeline covering ALL 17 handlers (15 actions + 2 recognizers)
        var bundleDir = Path.Combine(tmp.Root, "bundle");
        var pipeDir = Path.Combine(bundleDir, "pipeline");
        Directory.CreateDirectory(pipeDir);
        File.WriteAllText(Path.Combine(pipeDir, "all_17.json"), """
        {
          "Global.GoBackToHomePage": {
            "action": { "type": "Custom", "param": { "custom_action": "GoBack" } }
          },
          "Global.GetRidOfNetworkError": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.LoginReward.Ok": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.LoginReward": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.LoginReward.Header": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.AnnouncementShutdown": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.AnnouncementWebClose": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.AnnouncementListCollapse": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.NetworkError": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.GoHomePage": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.AutoCombat.FirstClearBonus": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.AutoCombat.FirstClearExit": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.AutoCombat.BackSupport": { "recognition": "DirectHit", "action": "DoNothing" },
          "Global.TeamSelectClose": {
            "action": { "type": "Custom", "param": { "custom_action": "CloseTeamSelect" } }
          },
          "Global.AutoCombat.Enable": {
            "recognition": "DirectHit",
            "action": "DoNothing"
          },
          "TraverseMatch": {
            "recognition": { "type": "Custom", "param": { "custom_recognition": "TraverseMatch" } }
          },
          "GroupAvatarInfo": {
            "recognition": { "type": "Custom", "param": { "custom_recognition": "GroupAvatarInfo" } }
          },
          "Combat.Entry": {
            "action": { "type": "Custom", "param": { "custom_action": "InfoShareAction" } },
            "next": ["Combat.Quest"]
          },
          "Combat.Quest": {
            "action": { "type": "Custom", "param": { "custom_action": "QuestSelect" } },
            "next": ["Combat.Team"]
          },
          "Combat.Team": {
            "action": { "type": "Custom", "param": { "custom_action": "TeamSelect" } },
            "next": ["Combat.Support"]
          },
          "Combat.Support": {
            "action": { "type": "Custom", "param": { "custom_action": "SelectSupport" } },
            "next": ["Combat.Formation"]
          },
          "Combat.Formation": {
            "action": { "type": "Custom", "param": { "custom_action": "Formation" } },
            "next": ["Combat.Drink"]
          },
          "Combat.Drink": {
            "action": { "type": "Custom", "param": { "custom_action": "CombatDrink" } },
            "next": ["Combat.Fight"]
          },
          "Combat.Fight": {
            "action": { "type": "Custom", "param": { "custom_action": "AutoCombat" } },
            "next": ["Combat.Count"],
            "on_error": ["Dungeon.Fail"]
          },
          "Combat.Count": {
            "action": { "type": "Custom", "param": { "custom_action": "Counter" } }
          },
          "Dungeon.Fail": {
            "action": { "type": "Custom", "param": { "custom_action": "DungeonFail" } }
          },
          "Resource.Entry": {
            "action": { "type": "Custom", "param": { "custom_action": "ResourceRecord" } }
          },
          "Weekly.Entry": {
            "action": { "type": "Custom", "param": { "custom_action": "MissionLogic" } },
            "next": ["Weekly.Scan", "Debug.Entry"]
          },
          "Weekly.Scan": {
            "action": { "type": "Custom", "param": { "custom_action": "WeeklyMission" } }
          },
          "Debug.Entry": {
            "action": { "type": "Custom", "param": { "custom_action": "Debug" } }
          }
        }
        """);

        var emptySel = new Dictionary<string, string>(StringComparer.Ordinal);
        var syntheticTasks = new List<CompiledTaskCommitment>
        {
            new("Combat.Entry", null, "Combat", emptySel, "{}"),
            new("Resource.Entry", null, "Resource", emptySel, "{}"),
            new("Weekly.Entry", null, "Weekly", emptySel, "{}")
        };
        var synthReport = MaaPipelineHandlerAnalyzer.Analyze([bundleDir], syntheticTasks, reg);
        Assert.True(synthReport.IsComplete, $"Synthetic 17/17 cutover must be complete. Diagnostics: {string.Join("; ", synthReport.Diagnostics)}");
        Assert.False(synthReport.HasUncertainCoverage);
        Assert.Equal(0, synthReport.MissingHandlers.Count);
        Assert.Equal(15, synthReport.RequiredActions.Count);
        Assert.Equal(2, synthReport.RequiredRecognizers.Count);

        // 2. Real HAA-wt-exp-lite pipeline bundle zero-Python cutover check (runs locally when legacy repo is present)
        var legacyDir = ResolveLegacyRepoDir();
        if (legacyDir is not null)
        {
            var realBundle = Path.Combine(legacyDir, "assets", "resource", "base");
            var ifacePath = Path.Combine(legacyDir, "assets", "interface.json");
            if (Directory.Exists(Path.Combine(realBundle, "pipeline")) && File.Exists(ifacePath))
            {
                var iface = JsonNode.Parse(File.ReadAllText(ifacePath))!.AsObject();
                var realTasks = new List<CompiledTaskCommitment>();
                foreach (var t in iface["task"]!.AsArray().OfType<JsonObject>())
                {
                    var name = t["name"]?.GetValue<string>() ?? "";
                    var entry = t["entry"]?.GetValue<string>() ?? "";
                    if (!string.IsNullOrWhiteSpace(entry))
                        realTasks.Add(new CompiledTaskCommitment(entry, null, name, emptySel, "{}"));
                }

                Assert.True(realTasks.Count >= 5, $"Expected real HAA-exp task entries in interface.json, found {realTasks.Count}.");
                var realReport = MaaPipelineHandlerAnalyzer.Analyze([realBundle], realTasks, reg);
                Assert.True(realReport.IsComplete,
                    $"Real HAA-exp interface.json entries must achieve complete zero-Python cutover. Diagnostics: {string.Join("; ", realReport.Diagnostics)}");
                Assert.Equal(0, realReport.MissingHandlers.Count,
                    $"Real HAA-exp interface.json entries have missing native handlers: {string.Join(", ", realReport.MissingHandlers)}");

                // Also analyze EVERY pipeline node across all real HAA-wt-exp-lite pipeline JSON files
                // (including option-injected nodes like Formation, SelectSupport, QuestSelect, AutoCombat, CombatDrink, TraverseMatch, GroupAvatarInfo).
                var allPipelineNodes = new List<CompiledTaskCommitment>();
                var seenNodes = new HashSet<string>(StringComparer.Ordinal);
                var parseOpts = new System.Text.Json.JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = System.Text.Json.JsonCommentHandling.Skip
                };
                foreach (var pFile in Directory.GetFiles(Path.Combine(realBundle, "pipeline"), "*.json", SearchOption.AllDirectories))
                {
                    if (JsonNode.Parse(File.ReadAllText(pFile), documentOptions: parseOpts) is not JsonObject pObj)
                        continue;
                    foreach (var (nodeName, nodeVal) in pObj)
                    {
                        if (nodeVal is JsonObject && seenNodes.Add(nodeName))
                            allPipelineNodes.Add(new CompiledTaskCommitment(nodeName, null, nodeName, emptySel, "{}"));
                    }
                }
                var fullReport = MaaPipelineHandlerAnalyzer.Analyze([realBundle], allPipelineNodes, reg);
                Console.WriteLine(
                    $"  [CUTOVER] Real HAA-exp pipeline (interface={realTasks.Count} entries complete={realReport.IsComplete}; " +
                    $"full_graph={allPipelineNodes.Count} nodes: required_actions={fullReport.RequiredActions.Count}, " +
                    $"required_recognizers={fullReport.RequiredRecognizers.Count}, missing={fullReport.MissingHandlers.Count})");
                Assert.Equal(0, fullReport.MissingHandlers.Count,
                    $"Real HAA-exp full pipeline graph has missing native handlers: {string.Join(", ", fullReport.MissingHandlers)}");
                Assert.Equal(0, fullReport.MissingActions.Count);
                Assert.Equal(0, fullReport.MissingRecognizers.Count);
                Assert.True(fullReport.RequiredActions.Count >= 12,
                    $"Expected real HAA-exp full pipeline graph to require >= 12 custom actions, found {fullReport.RequiredActions.Count}.");
                Assert.True(fullReport.RequiredRecognizers.Count >= 2,
                    $"Expected real HAA-exp full pipeline graph to require >= 2 custom recognizers, found {fullReport.RequiredRecognizers.Count}.");
            }
        }

        return Task.CompletedTask;
    }

    private static string? ResolveLegacyRepoDir()
    {
        var env = (Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR") ?? "").Trim();
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env))
            return env;

        try
        {
            var repoRoot = GoldenReplayTests.FindRepoRoot();
            var sibling = Path.Combine(Directory.GetParent(repoRoot)!.FullName, "HAA-wt-exp-lite");
            if (Directory.Exists(sibling))
                return sibling;
        }
        catch
        {
            // Ignore on isolated CI checkouts.
        }
        return null;
    }

    private static MaaBgrFrame CreateModalFrameWithBlankSlot()
    {
        var data = new byte[1280 * 720 * 3];
        // Give full frame moderate background variation (mean ~45, std ~15 < 20)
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
        // Slot 0 (x=543..631, y=200..288): rich portrait pattern (low mean, high std)
        for (var y = 200; y < 288; y++)
        {
            for (var x = 543; x < 631; x++)
            {
                var idx = (y * 1280 + x) * 3;
                data[idx] = (byte)((x * 3) & 255);
                data[idx + 1] = (byte)((y * 5) & 255);
                data[idx + 2] = (byte)(((x + y) * 7) & 255);
            }
        }
        // Slots 1..4: light grey-white empty slot background (220, 220, 220 -> mean=220 >= 195, std=0 < 24)
        for (var s = 1; s < FormationAction.TeamModalSlotX.Length; s++)
        {
            var sx = FormationAction.TeamModalSlotX[s];
            for (var y = 200; y < 288; y++)
            {
                for (var x = sx; x < sx + 88; x++)
                {
                    var idx = (y * 1280 + x) * 3;
                    data[idx] = 220;
                    data[idx + 1] = 220;
                    data[idx + 2] = 220;
                }
            }
        }
        return new MaaBgrFrame(data, 1280, 720, 3);
    }

    internal static List<MaaOcrItem> MakeSupportPageOcr(
        string player,
        int rank,
        int rankY,
        int level,
        int hp,
        int atk,
        bool isFriend)
    {
        var items = new List<MaaOcrItem>
        {
            new(player, new MaaRect(60, rankY - 37, 150, 24), 0.98),
            new("RANK", new MaaRect(60, rankY, 60, 20), 0.99),
            new(rank.ToString(), new MaaRect(65, rankY + 24, 45, 20), 0.99),
            new("Level", new MaaRect(735, rankY - 47, 65, 20), 0.98),
            new($"{level}/{level}", new MaaRect(820, rankY - 47, 60, 20), 0.98),
            new("HP", new MaaRect(735, rankY + 8, 45, 20), 0.98),
            new(hp.ToString(), new MaaRect(820, rankY + 8, 65, 20), 0.98),
            new("ATK", new MaaRect(735, rankY + 36, 50, 20), 0.98),
            new(atk.ToString(), new MaaRect(820, rankY + 36, 65, 20), 0.98)
        };
        if (isFriend)
            items.Add(new MaaOcrItem("战友", new MaaRect(220, rankY - 37, 60, 24), 0.98));
        return items;
    }

    private static (AvatarIndexV2 Index, MaaBgrFrame ArCoinPatch, MaaBgrFrame ArWrongPatch) CreateSyntheticTwoArIndex()
    {
        MaaBgrFrame MakePatch(int mode)
        {
            var data = new byte[96 * 96 * 3];
            for (var y = 0; y < 96; y++)
            {
                for (var x = 0; x < 96; x++)
                {
                    var idx = (y * 96 + x) * 3;
                    if (mode == 0)
                    {
                        // Distinct smooth warm/gold diagonal gradient + quadrant block
                        var top = y < 48;
                        var left = x < 48;
                        data[idx] = (byte)(top ? 35 : 195);
                        data[idx + 1] = (byte)(left ? 185 : 75);
                        data[idx + 2] = (byte)((top == left) ? 240 : 60);
                    }
                    else
                    {
                        // Distinct orthogonal cool blue/teal quadrants
                        var top = y < 48;
                        var left = x < 48;
                        data[idx] = (byte)(left ? 235 : 40);
                        data[idx + 1] = (byte)(top ? 55 : 215);
                        data[idx + 2] = (byte)(top ? 190 : 30);
                    }
                }
            }
            return new MaaBgrFrame(data, 96, 96, 3);
        }

        static void ExtractY24C8(MaaBgrFrame f, Span<byte> y24, Span<sbyte> c8)
        {
            var gray = new byte[24 * 24];
            for (var oy = 0; oy < 24; oy++)
            {
                var sy = Math.Clamp((int)MathF.Floor((oy + 0.5f) * f.Height / 24.0f), 0, f.Height - 1);
                for (var ox = 0; ox < 24; ox++)
                {
                    var sx = Math.Clamp((int)MathF.Floor((ox + 0.5f) * f.Width / 24.0f), 0, f.Width - 1);
                    var off = (sy * f.Width + sx) * 3;
                    int b = f.Data[off], g = f.Data[off + 1], r = f.Data[off + 2];
                    gray[oy * 24 + ox] = (byte)Math.Clamp((int)MathF.Round(0.114f * b + 0.587f * g + 0.299f * r), 0, 255);
                }
            }
            gray.CopyTo(y24);
            for (var oy = 0; oy < 8; oy++)
            {
                var sy = Math.Clamp((int)MathF.Floor((oy + 0.5f) * f.Height / 8.0f), 0, f.Height - 1);
                for (var ox = 0; ox < 8; ox++)
                {
                    var sx = Math.Clamp((int)MathF.Floor((ox + 0.5f) * f.Width / 8.0f), 0, f.Width - 1);
                    var off = (sy * f.Width + sx) * 3;
                    int b = f.Data[off], g = f.Data[off + 1], r = f.Data[off + 2];
                    var cb = (int)MathF.Round(-0.168736f * r - 0.331264f * g + 0.5f * b);
                    var cr = (int)MathF.Round(0.5f * r - 0.418688f * g - 0.081312f * b);
                    c8[oy * 8 + ox] = (sbyte)Math.Clamp(cb, -128, 127);
                    c8[64 + oy * 8 + ox] = (sbyte)Math.Clamp(cr, -128, 127);
                }
            }
        }

        var patchCoin = MakePatch(0);
        var patchWrong = MakePatch(1);
        var arY24 = new byte[2 * 576];
        var arC8 = new sbyte[2 * 128];
        var arVecs = new float[2][];
        var patches = new[] { patchCoin, patchWrong };
        for (var i = 0; i < 2; i++)
        {
            ExtractY24C8(patches[i], arY24.AsSpan(i * 576, 576), arC8.AsSpan(i * 128, 128));
            arVecs[i] = new float[704];
            AvatarIdentifierV2.DecodeY24C8Row(arY24.AsSpan(i * 576, 576), arC8.AsSpan(i * 128, 128), masked: false, arVecs[i]);
        }

        const int svdDim = 2;
        var svdBasis = new float[704 * svdDim];
        for (var k = 0; k < 2; k++)
            for (var d = 0; d < 704; d++)
                svdBasis[d * svdDim + k] = arVecs[k][d];

        var arProj = new sbyte[2 * svdDim];
        var arProjScale = new float[2];
        for (var i = 0; i < 2; i++)
        {
            var raw = new float[svdDim];
            var maxAbs = 0.0f;
            for (var k = 0; k < svdDim; k++)
            {
                var dot = 0.0f;
                for (var d = 0; d < 704; d++)
                    dot += arVecs[i][d] * svdBasis[d * svdDim + k];
                raw[k] = dot;
                maxAbs = MathF.Max(maxAbs, MathF.Abs(dot));
            }
            var s = maxAbs > 1e-6f ? maxAbs / 127.0f : 1.0f;
            arProjScale[i] = s;
            for (var k = 0; k < svdDim; k++)
                arProj[i * svdDim + k] = (sbyte)Math.Clamp((int)Math.Round(raw[k] / s), -127, 127);
        }

        var index = new AvatarIndexV2(
            sourcePath: "<synthetic-ar>",
            formatVersion: 2,
            charY24: [],
            charC8: [],
            svdBasisRowMajor: svdBasis,
            charSvdDim: svdDim,
            arSvdBasisRowMajor: svdBasis,
            arSvdDim: svdDim,
            charProj: [],
            charProjScale: [],
            arProj: arProj,
            arProjScale: arProjScale,
            charNameVocab: [],
            charNameIdx: [],
            charIds: [],
            charElemVocab: [],
            charElemIdx: [],
            charSkinVocab: [],
            charSkinIdx: [],
            charIsLowstar: [],
            charTemplates: [],
            charGroupIds: [],
            charFamilyIds: [],
            charIdentityIds: [],
            groupMemberOffsets: [],
            groupMemberIndices: [],
            groupKeys: [],
            familyKeys: [],
            bankByGroup: new Dictionary<int, AvatarChromaBank>(),
            colorcheckCharToPos: [],
            colorcheckMaskBits: [],
            colorcheckRefEnergy: [],
            arY24: arY24,
            arC8: arC8,
            arKeys: ["ar_coin_master", "ar_wrong_card"],
            arTemplates: ["ar/ar_coin_master.png", "ar/ar_wrong_card.png"]);

        return (index, patchCoin, patchWrong);
    }

    private static MaaBgrFrame CreateNonBlankSupportFrameWithArPatch(MaaBgrFrame arPatch, int bandY0, int bandY1)
    {
        var data = new byte[1280 * 720 * 3];
        for (var y = 0; y < 720; y++)
        {
            for (var x = 0; x < 1280; x++)
            {
                var idx = (y * 1280 + x) * 3;
                var v = (byte)(((x + y) & 1) == 0 ? 35 : 65);
                data[idx] = v;
                data[idx + 1] = v;
                data[idx + 2] = v;
            }
        }
        var regionH = Math.Max(1, bandY1 - bandY0);
        const int regionX0 = 611;
        const int regionW = 104;
        for (var dy = 0; dy < regionH && bandY0 + dy < 720; dy++)
        {
            var sy = Math.Clamp(dy * arPatch.Height / regionH, 0, arPatch.Height - 1);
            for (var dx = 0; dx < regionW && regionX0 + dx < 1280; dx++)
            {
                var sx = Math.Clamp(dx * arPatch.Width / regionW, 0, arPatch.Width - 1);
                var dstOff = ((bandY0 + dy) * 1280 + (regionX0 + dx)) * 3;
                var srcOff = (sy * arPatch.Width + sx) * 3;
                data[dstOff] = arPatch.Data[srcOff];
                data[dstOff + 1] = arPatch.Data[srcOff + 1];
                data[dstOff + 2] = arPatch.Data[srcOff + 2];
            }
        }
        return new MaaBgrFrame(data, 1280, 720, 3);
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

    public static Task TestNegatedCharacterFiltersEndToEndAsync()
    {
        var metadata = new TraverseMetadataCatalog(
            characterPaths: new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
            {
                ["leib"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["01"] = "char/leib_01.png" },
                ["cthugha"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["01"] = "char/cthugha_01.png" },
                ["leannan"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["01"] = "char/leannan_01.png" }
            },
            lowstarPaths: new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            arPaths: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ar_coin_master"] = "ar/ar_coin_master.png"
            },
            arEntries: new Dictionary<string, TraverseArEntry>(StringComparer.Ordinal)
            {
                ["ar_coin_master"] = new TraverseArEntry("ar_coin_master", "ar/ar_coin_master.png", ["coin"], 5)
            },
            characterEntries: new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(StringComparer.OrdinalIgnoreCase)
            {
                ["leib"] = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    ["01"] = new TraverseCharacterEntry("leib", "01", "shadow", 5, "magic", "char/leib_01.png")
                },
                ["cthugha"] = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    ["01"] = new TraverseCharacterEntry("cthugha", "01", "fire", 5, "all", "char/cthugha_01.png")
                },
                ["leannan"] = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    ["01"] = new TraverseCharacterEntry("leannan", "01", "wood", 4, "none", "char/leannan_01.png")
                }
            });

        // 1. Custom negated character expressions omit excluded characters from ExtractTargetCharacters & PlanSearchTabs
        //    while collecting them in ExtractIdentificationCharacters.
        static NormalizedSupportRule BuildCustomRule(string expr, string searchLevel = "preferred")
            => SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse($$"""
            {
              "rule": {
                "search_level": "{{searchLevel}}",
                "custom_filter": true,
                "filter_expression": {{JsonValue.Create(expr)!.ToJsonString()}},
                "sort": { "mode": "atk", "descending": true },
                "fallback": "fail"
              }
            }
            """)!.AsObject())!;

        foreach (var expr in new[]
        {
            "char != \"leib\" && ATK >= 6000",
            "char !~ \"leib\"",
            "!(char == \"leib\")",
            "!(char == \"leib\" || char == \"cthugha\")"
        })
        {
            var r = BuildCustomRule(expr, "preferred");
            Assert.Equal(0, SupportRuleEngine.ExtractTargetCharacters(r, metadata).Count, $"Expected 0 positive targets for '{expr}'.");
            var idChars = SupportRuleEngine.ExtractIdentificationCharacters(r, metadata);
            Assert.True(idChars.Any(c => c.Name == "leib"), $"Expected 'leib' in ExtractIdentificationCharacters for '{expr}'.");

            var prefTabs = SupportRuleEngine.PlanSearchTabs(r, metadata, preferredElement: "water");
            Assert.Equal("water", prefTabs[0], $"Preferred tab should remain 'water' for negated expression '{expr}'.");
            Assert.False(prefTabs.Contains("shadow"), $"Excluded character element 'shadow' must not be added to preferred tabs for '{expr}'.");
        }

        // Double negation and mixed positive + negated expressions keep positive targets only
        var doubleNegRule = BuildCustomRule("!(char != \"leib\")");
        var doubleNegTargets = SupportRuleEngine.ExtractTargetCharacters(doubleNegRule, metadata);
        Assert.Equal(1, doubleNegTargets.Count);
        Assert.Equal("leib", doubleNegTargets[0].Name);

        var mixedRule = BuildCustomRule("char == \"leannan\" && char != \"leib\"");
        var mixedTargets = SupportRuleEngine.ExtractTargetCharacters(mixedRule, metadata);
        Assert.Equal(1, mixedTargets.Count);
        Assert.Equal("leannan", mixedTargets[0].Name);
        var mixedIdChars = SupportRuleEngine.ExtractIdentificationCharacters(mixedRule, metadata);
        Assert.Equal(2, mixedIdChars.Count);
        Assert.True(mixedIdChars.Any(c => c.Name == "leannan") && mixedIdChars.Any(c => c.Name == "leib"));

        // 2. Structured negated character filter populates ExtractIdentificationCharacters
        var structNegRule = SupportRuleEngine.NormalizeSupportRule(JsonNode.Parse("""
        {
          "rule": {
            "search_level": "free",
            "max_pages_per_tab": 1,
            "filters": [
              { "field": "character", "op": "ne", "value": "cthugha" }
            ],
            "sort": { "mode": "atk", "descending": true },
            "fallback": "fail"
          }
        }
        """)!.AsObject())!;
        Assert.Equal(0, SupportRuleEngine.ExtractTargetCharacters(structNegRule, metadata).Count);
        var structIdChars = SupportRuleEngine.ExtractIdentificationCharacters(structNegRule, metadata);
        Assert.Equal(1, structIdChars.Count);
        Assert.Equal("cthugha", structIdChars[0].Name);

        // 3. End-to-end SelectSupportAction with structured `character ne cthugha` identifies avatars via TraverseMatch fallback
        //    and excludes higher-ATK cthugha (slot 0, ATK 8000) to select slot 1 (ATK 6000).
        using var tmp = new TempDir();
        var sessions = new NativeSessionStore();
        sessions.BeginRun("sess-neg-sup", Path.Combine(tmp.Root, "session.json"));
        sessions.Update("sess-neg-sup", s => s.CurrentLang = "cn");

        var nonBlankFrame = CreateNonBlankSupportFrame();
        var pageItems = new List<MaaOcrItem>();
        pageItems.AddRange(MakeSupportPageOcr("PlayerCthugha", 120, 240, 80, 12000, 8000, isFriend: true));
        pageItems.AddRange(MakeSupportPageOcr("PlayerOther", 110, 440, 70, 9500, 6000, isFriend: false));

        int traverseCharCalls = 0;
        ScriptedWave2ActionContext? ctxStruct = null;
        ctxStruct = new ScriptedWave2ActionContext
        {
            SessionKey = "sess-neg-sup",
            OnRunRecognition = (entry, _, overrideJson) =>
            {
                if (ctxStruct!.ClickedPoints.Any(p => p.Y > 165))
                    return null;
                if (entry == "UtilsOCR" && overrideJson.Contains("10", StringComparison.Ordinal) && overrideJson.Contains("108", StringComparison.Ordinal))
                    return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(18, 108, 70, 32), "{}", [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)]);
                if (entry == "UtilsOCR" && overrideJson.Contains("913", StringComparison.Ordinal))
                    return new MaaRecognitionDetail(2, entry, "OCR", true, new MaaRect(1080, 104, 120, 40), "{}", [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)]);
                if (entry == "UtilsOCR")
                    return new MaaRecognitionDetail(3, entry, "OCR", true, new MaaRect(40, 175, 1100, 500), "{}", pageItems, pageItems);
                if (entry == "TraverseMatch" && overrideJson.Contains("cthugha", StringComparison.OrdinalIgnoreCase))
                {
                    traverseCharCalls++;
                    // Slot 0 (y ~ 225) is cthugha
                    return new MaaRecognitionDetail(4, entry, "Custom", true, new MaaRect(495, 200, 90, 90), """{"box":[495,200,90,90]}""", [], []);
                }
                return null;
            }
        };
        for (var i = 0; i < 6; i++)
            ctxStruct.Frames.Add(nonBlankFrame);

        var action = new SelectSupportAction(
            tmp.Root,
            sessions,
            metadataProvider: () => metadata);

        var structParam = """
        {
          "rule": {
            "search_level": "free",
            "max_pages_per_tab": 1,
            "filters": [
              { "field": "character", "op": "ne", "value": "cthugha" }
            ],
            "sort": { "mode": "atk", "descending": true },
            "fallback": "fail"
          }
        }
        """;
        Assert.True(action.Run(ctxStruct, new MaaActionParam(1, "SelectSupport.NegStruct", "SelectSupport", structParam, 0, default)));
        Assert.True(traverseCharCalls > 0, "SelectSupportAction must invoke TraverseMatch character identification for negated structured filter.");
        Assert.True(ctxStruct.ClickedBoxes.Count > 0 || ctxStruct.ClickedPoints.Count > 0, "SelectSupportAction should click the non-excluded slot.");
        var finalYStruct = ctxStruct.ClickedPoints.Count > 0 ? ctxStruct.ClickedPoints[^1].Y : ctxStruct.ClickedBoxes[^1].Y;
        Assert.True(finalYStruct >= 360, $"Expected click on slot 1 (y >= 360), got y={finalYStruct}.");

        // 4. End-to-end SelectSupportAction with negated character + positive AR in AND mode:
        //    AND-mode AR fallback pruning must NOT prune non-cthugha slot 1!
        var traverseArCalls = 0;
        ScriptedWave2ActionContext? ctxNegCharAndAr = null;
        ctxNegCharAndAr = new ScriptedWave2ActionContext
        {
            SessionKey = "sess-neg-sup",
            OnRunRecognition = (entry, _, overrideJson) =>
            {
                if (ctxNegCharAndAr!.ClickedPoints.Any(p => p.Y > 165))
                    return null;
                if (entry == "UtilsOCR" && overrideJson.Contains("10", StringComparison.Ordinal) && overrideJson.Contains("108", StringComparison.Ordinal))
                    return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(18, 108, 70, 32), "{}", [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)]);
                if (entry == "UtilsOCR" && overrideJson.Contains("913", StringComparison.Ordinal))
                    return new MaaRecognitionDetail(2, entry, "OCR", true, new MaaRect(1080, 104, 120, 40), "{}", [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)]);
                if (entry == "UtilsOCR")
                    return new MaaRecognitionDetail(3, entry, "OCR", true, new MaaRect(40, 175, 1100, 500), "{}", pageItems, pageItems);
                if (entry == "TraverseMatch" && overrideJson.Contains("cthugha", StringComparison.OrdinalIgnoreCase))
                    return new MaaRecognitionDetail(4, entry, "Custom", true, new MaaRect(495, 200, 90, 90), """{"box":[495,200,90,90]}""", [], []);
                if (entry == "TraverseMatch" && overrideJson.Contains("ar_coin_master", StringComparison.OrdinalIgnoreCase))
                {
                    traverseArCalls++;
                    return new MaaRecognitionDetail(5, entry, "Custom", true, new MaaRect(615, 400, 90, 90), """{"box":[615,400,90,90]}""", [], []);
                }
                return null;
            }
        };
        for (var i = 0; i < 6; i++)
            ctxNegCharAndAr.Frames.Add(nonBlankFrame);

        var negCharAndArParam = """
        {
          "rule": {
            "search_level": "free",
            "max_pages_per_tab": 1,
            "match_logic": "AND",
            "filters": [
              { "field": "character", "op": "ne", "value": "cthugha" },
              { "field": "ar", "op": "eq", "value": "ar_coin_master" }
            ],
            "sort": { "mode": "atk", "descending": true },
            "fallback": "fail"
          }
        }
        """;
        Assert.True(action.Run(ctxNegCharAndAr, new MaaActionParam(2, "SelectSupport.NegCharAndAr", "SelectSupport", negCharAndArParam, 0, default)));
        Assert.True(traverseArCalls > 0, "AND-mode AR fallback must not be pruned by negated character filters.");
        var finalYAr = ctxNegCharAndAr.ClickedPoints.Count > 0 ? ctxNegCharAndAr.ClickedPoints[^1].Y : ctxNegCharAndAr.ClickedBoxes[^1].Y;
        Assert.True(finalYAr >= 360, $"Expected click on slot 1 (y >= 360), got y={finalYAr}.");

        sessions.EndRun("sess-neg-sup");
        return Task.CompletedTask;
    }

    public static Task TestSelectSupportV050ReliabilityAndDomainPresetsAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var sessions = new NativeSessionStore();
        sessions.BeginRun("ss-v050", Path.Combine(tmp.Root, "ss_v050.session.json"));
        var guard = new NativeTimeoutGuard(() => now);
        var nonBlank = CreateNonBlankSupportFrame();
        var pageItems = MakeSupportPageOcr("TesterCard", 120, 240, 85, 13000, 8200, isFriend: true);

        // 1. Stuck on support screen after initial click -> re-locates and retries yellow SUPPORT button (x=1195) -> leaves screen -> succeeds!
        var retryCtx = new ScriptedWave2ActionContext { SessionKey = "ss-v050" };
        retryCtx.Frames.Add(nonBlank);
        retryCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        retryCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        // Scan page 0 + 3 screen-exit polls (still showing RANK) + 1 pre-relocate support-screen check + 1 relocate scan -> then screen leaves (no RANK)!
        retryCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], pageItems));
        retryCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], []));
        retryCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], []));
        retryCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], []));
        retryCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], []));
        retryCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], pageItems));

        var action = new SelectSupportAction(tmp.Root, sessions, tinyOcr: null, guard, clock: () => now, randomInt: (min, max) => (min + max) / 2, replayDumpPathOverride: "");
        var ruleParam = """{"rule":{"search_level":"free","max_pages_per_tab":1,"sort":{"mode":"atk","descending":true},"fallback":"fail"}}""";
        Assert.True(action.Run(retryCtx, new MaaActionParam(1, "SelectSupport.RetryYellow", "SelectSupport", ruleParam, 0, default)));
        Assert.Equal(2, retryCtx.ClickedPoints.Count);
        Assert.True(retryCtx.ClickedPoints[0].X is >= 730 and <= 950);
        Assert.Equal(SelectSupportAction.SupportButtonCenterX, retryCtx.ClickedPoints[1].X);
        Assert.True(retryCtx.ClickedPoints[1].Y is >= 195 and <= 685);

        // 1b. P1-1: RelocateSelectedBox fails while STILL on support screen -> fails closed (no stale initialBox click!)
        var relocFailStuckCtx = new ScriptedWave2ActionContext { SessionKey = "ss-v050" };
        relocFailStuckCtx.Frames.Add(nonBlank);
        relocFailStuckCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        relocFailStuckCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        // Scan page 0 returns card; all subsequent x=40 recognitions still see RANK but empty card list (relocate returns null)
        relocFailStuckCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], pageItems));
        relocFailStuckCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], [], Sticky: true));
        Assert.False(action.Run(relocFailStuckCtx, new MaaActionParam(11, "SelectSupport.RelocFailClosed", "SelectSupport", ruleParam, 0, default)));
        Assert.Equal(1, relocFailStuckCtx.ClickedPoints.Count);
        Assert.True(relocFailStuckCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"));

        // 1c. P1-1: RelocateSelectedBox returns null because screen transitioned off support screen during relocation -> returns true without retry click!
        var relocTransitionCtx = new ScriptedWave2ActionContext { SessionKey = "ss-v050" };
        relocTransitionCtx.Frames.Add(nonBlank);
        relocTransitionCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        relocTransitionCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        // Scan page 0 + 3 polls (RANK) + pre-relocate check (RANK) + 2 relocate attempts (empty) + post-relocate check (no RANK -> transitioned!)
        relocTransitionCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], pageItems));
        for (var i = 0; i < 4; i++)
            relocTransitionCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], []));
        Assert.True(action.Run(relocTransitionCtx, new MaaActionParam(12, "SelectSupport.RelocTransitioned", "SelectSupport", ruleParam, 0, default)));
        Assert.Equal(1, relocTransitionCtx.ClickedPoints.Count);

        // 2. Still stuck on support screen even after yellow SUPPORT button retry -> fails closed & goes home!
        var stuckCtx = new ScriptedWave2ActionContext { SessionKey = "ss-v050" };
        stuckCtx.Frames.Add(nonBlank);
        stuckCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        stuckCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        stuckCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [new MaaOcrItem("RANK", new MaaRect(60, 232, 60, 20), 0.99)], pageItems, Sticky: true));
        Assert.False(action.Run(stuckCtx, new MaaActionParam(2, "SelectSupport.StuckFail", "SelectSupport", ruleParam, 0, default)));
        Assert.Equal(2, stuckCtx.ClickedPoints.Count);
        Assert.Equal(SelectSupportAction.SupportButtonCenterX, stuckCtx.ClickedPoints[1].X);
        Assert.True(stuckCtx.ExecutedTasks.Contains("Global.GoBackToHomePage"));

        // 3. Domain-only preset JSONs (supports/<leaf> and formations/<leaf>) work seamlessly across SelectSupport & Formation
        var supportsDir = Path.Combine(tmp.Root, "data", "auto_combat", "supports");
        var formationsDir = Path.Combine(tmp.Root, "data", "auto_combat", "formations");
        Directory.CreateDirectory(supportsDir);
        Directory.CreateDirectory(formationsDir);
        File.WriteAllText(Path.Combine(supportsDir, "event_sup.json"), """
        {
          "type": "support",
          "team": {
            "SUPPORT": {
              "rule": {
                "search_level": "free",
                "max_pages_per_tab": 1,
                "sort": { "mode": "atk", "descending": true },
                "fallback": "fail"
              }
            }
          }
        }
        """);
        File.WriteAllText(Path.Combine(formationsDir, "sup_only.json"), """
        {
          "type": "formation",
          "team": {
            "SUPPORT": { "ATK": 5000 }
          }
        }
        """);

        var supDomainCtx = new ScriptedWave2ActionContext { SessionKey = "ss-v050" };
        supDomainCtx.Frames.Add(nonBlank);
        supDomainCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 10, true, null, [new MaaOcrItem("FREE", new MaaRect(18, 108, 70, 32), 0.99)], [], Sticky: true));
        supDomainCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 913, true, null, [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], [], Sticky: true));
        supDomainCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 40, true, null, [], pageItems));
        Assert.True(action.Run(supDomainCtx, new MaaActionParam(3, "SelectSupport.DomainPreset", "SelectSupport", "\"supports/event_sup\"", 0, default)));

        var formAction = new FormationAction(tmp.Root, sessions, tinyOcr: null, guard);
        var formCtx = new ScriptedWave2ActionContext { SessionKey = "ss-v050" };
        formCtx.Frames.Add(nonBlank);
        // Support-only preset in formations/ skips formation cleanly
        Assert.True(formAction.Run(formCtx, new MaaActionParam(4, "Formation.DomainPreset", "Formation", "\"formations/sup_only\"", 0, default)));

        // 4. P1-2: Multi-tab stat-ranked sort & prefer_friend do NOT early-exit across tabs prematurely
        var fireLowNonFriend = MakeSupportPageOcr("FireLow", 100, 240, 80, 10000, 6000, isFriend: false);
        var waterHighFriend = MakeSupportPageOcr("WaterHigh", 120, 410, 90, 12000, 9500, isFriend: true);
        static string ResolveLastTab(ScriptedWave2ActionContext c)
        {
            for (var i = c.ClickedPoints.Count - 1; i >= 0; i--)
            {
                var (x, y) = c.ClickedPoints[i];
                if (Math.Abs(y - SelectSupportAction.ElementTabY) > 10) continue;
                if (Math.Abs(x - SelectSupportAction.ElementTabX["fire"]) <= 12) return "fire";
                if (Math.Abs(x - SelectSupportAction.ElementTabX["water"]) <= 12) return "water";
                if (Math.Abs(x - SelectSupportAction.ElementTabX["wood"]) <= 12) return "wood";
            }
            return "default";
        }

        var custom3TabsAtkRule = """{"rule":{"search_level":"custom","search_elements":["fire","water","wood"],"max_pages_per_tab":1,"friend_mode":"prefer_friend","sort":{"mode":"atk","descending":true},"fallback":"fail"}}""";
        var atkMultiTabCtx = new ScriptedWave2ActionContext { SessionKey = "ss-v050" };
        atkMultiTabCtx.Frames.Add(nonBlank);
        atkMultiTabCtx.OnRunRecognition = (entry, _, overrideJson) =>
        {
            if (entry != "UtilsOCR") return null;
            var curTab = ResolveLastTab(atkMultiTabCtx);
            if (overrideJson.Contains("[10,", StringComparison.Ordinal))
            {
                var lbl = curTab switch { "fire" => "火", "water" => "水", "wood" => "木", _ => "FREE" };
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(18, 108, 70, 32), "{}", [new MaaOcrItem(lbl, new MaaRect(18, 108, 70, 32), 0.99)], []);
            }
            if (overrideJson.Contains("[913,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(1080, 104, 120, 40), "{}", [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], []);
            if (overrideJson.Contains("[40,", StringComparison.Ordinal) && atkMultiTabCtx.ClickedPoints.All(p => p.Y <= 165))
            {
                var items = curTab switch { "fire" => fireLowNonFriend, "water" => waterHighFriend, _ => [] };
                return new MaaRecognitionDetail(1, entry, "OCR", items.Count > 0, null, "{}", [], items);
            }
            return null;
        };
        Assert.True(action.Run(atkMultiTabCtx, new MaaActionParam(5, "SelectSupport.StatMultiTabNoEarlyExit", "SelectSupport", custom3TabsAtkRule, 0, default)));
        Assert.True(atkMultiTabCtx.ClickedPoints.Any(p => Math.Abs(p.Y - SelectSupportAction.ElementTabY) <= 10 && Math.Abs(p.X - SelectSupportAction.ElementTabX["wood"]) <= 12),
            "Stat-ranked sort must scan all configured tabs without early-exiting on fire.");
        Assert.Equal("water", ResolveLastTab(atkMultiTabCtx), "Relocation must return to water tab where the highest-ATK card lives.");

        // 4b. sort.mode="first" with friend_mode="prefer_friend" does NOT early-exit on non-friend fire card; keeps scanning to find friend on water, then early-exits before wood!
        var firstMultiTabCtx = new ScriptedWave2ActionContext { SessionKey = "ss-v050" };
        firstMultiTabCtx.Frames.Add(nonBlank);
        firstMultiTabCtx.OnRunRecognition = (entry, _, overrideJson) =>
        {
            if (entry != "UtilsOCR") return null;
            var curTab = ResolveLastTab(firstMultiTabCtx);
            if (overrideJson.Contains("[10,", StringComparison.Ordinal))
            {
                var lbl = curTab switch { "fire" => "火", "water" => "水", "wood" => "木", _ => "FREE" };
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(18, 108, 70, 32), "{}", [new MaaOcrItem(lbl, new MaaRect(18, 108, 70, 32), 0.99)], []);
            }
            if (overrideJson.Contains("[913,", StringComparison.Ordinal))
                return new MaaRecognitionDetail(1, entry, "OCR", true, new MaaRect(1080, 104, 120, 40), "{}", [new MaaOcrItem("信息2", new MaaRect(1080, 104, 120, 40), 0.99)], []);
            if (overrideJson.Contains("[40,", StringComparison.Ordinal) && firstMultiTabCtx.ClickedPoints.All(p => p.Y <= 165))
            {
                var items = curTab switch { "fire" => fireLowNonFriend, "water" => waterHighFriend, _ => [] };
                return new MaaRecognitionDetail(1, entry, "OCR", items.Count > 0, null, "{}", [], items);
            }
            return null;
        };
        var firstPreferFriendRule = """{"rule":{"search_level":"custom","search_elements":["fire","water","wood"],"max_pages_per_tab":1,"friend_mode":"prefer_friend","sort":{"mode":"first"},"fallback":"fail"}}""";
        Assert.True(action.Run(firstMultiTabCtx, new MaaActionParam(6, "SelectSupport.FirstPreferFriend", "SelectSupport", firstPreferFriendRule, 0, default)));
        Assert.Equal("water", ResolveLastTab(firstMultiTabCtx));
        Assert.False(firstMultiTabCtx.ClickedPoints.Any(p => Math.Abs(p.Y - SelectSupportAction.ElementTabY) <= 10 && Math.Abs(p.X - SelectSupportAction.ElementTabX["wood"]) <= 12),
            "sort.mode=first with prefer_friend should early-exit once a friend match is found on water.");

        sessions.EndRun("ss-v050");
        return Task.CompletedTask;
    }

    private static MaaBgrFrame CreateNonBlankSupportFrame()
    {
        var data = new byte[1280 * 720 * 3];
        for (var y = 0; y < 720; y++)
        {
            for (var x = 0; x < 1280; x++)
            {
                var idx = (y * 1280 + x) * 3;
                var v = (byte)(((x / 16 + y / 16) & 1) == 0 ? 40 : 120);
                data[idx] = v;
                data[idx + 1] = v;
                data[idx + 2] = v;
            }
        }
        return new MaaBgrFrame(data, 1280, 720, 3);
    }
}
