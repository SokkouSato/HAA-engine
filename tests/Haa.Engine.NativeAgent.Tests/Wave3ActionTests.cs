using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Rules;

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
        matchCtx.ScriptedRecognitions.Add(new ScriptedRecognitionEntry("UtilsOCR", 863, true, new MaaRect(880, 18, 80, 38),
            [new MaaOcrItem("ON", new MaaRect(880, 18, 80, 38), 0.98)], []));

        Assert.True(action.Run(matchCtx, new MaaActionParam(1, "Global.AutoCombat.Formation", "Formation", "match_team.json", 0, default)));
        Assert.False(sessions.GetSnapshot("fm-1").AutoCombatMode);
        Assert.True(logs.Any(l => l.Contains("skipping disband and rebuild", StringComparison.Ordinal)));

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

    private static List<MaaOcrItem> MakeSupportPageOcr(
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
