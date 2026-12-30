using System.Diagnostics;
using System.Text.Json;
using Haa.Engine.Abstractions;
using Haa.Engine.Planner;

var sw = Stopwatch.StartNew();
var tests = new List<(string Name, Action Body)>
{
    ("Dp_50Ap_40And25_OptimalBeatsGreedy", Dp_50Ap_40And25_OptimalBeatsGreedy),
    ("Dp_LexicographicTieBreaking_UtilityThenFewerRuns", Dp_LexicographicTieBreaking_UtilityThenFewerRuns),
    ("Dp_ZeroBudgetOrUnsolvable_ReturnsEmptyAndNullDraft", Dp_ZeroBudgetOrUnsolvable_ReturnsEmptyAndNullDraft),
    ("Regen_UnknownPhaseDeltaBounds_ExactMinMaxAndMinutesToFull", Regen_UnknownPhaseDeltaBounds_ExactMinMaxAndMinutesToFull),
    ("Regen_FutureObservedAtUtc_WarnsAndClamps", Regen_FutureObservedAtUtc_WarnsAndClamps),
    ("HalfPotion_CeilingDivision_101And130AndEdges", HalfPotion_CeilingDivision_101And130AndEdges),
    ("Potions_ZeroByDefault_WhenAllowPotionsFalse", Potions_ZeroByDefault_WhenAllowPotionsFalse),
    ("Potions_ProportionalFirstThenMiniTopUp_AndNeverPremiumStones", Potions_ProportionalFirstThenMiniTopUp_AndNeverPremiumStones),
    ("MaterialGaps_IntegratedWithInventorySnapshotV1", MaterialGaps_IntegratedWithInventorySnapshotV1),
    ("SuggestedDraft_DeterministicAndNativeAotJsonRoundTrip", SuggestedDraft_DeterministicAndNativeAotJsonRoundTrip),
    ("P2_5_SuggestedDraft_PopulatesPerStageMaxRunsAndMaxSpentAp", P2_5_SuggestedDraft_PopulatesPerStageMaxRunsAndMaxSpentAp),
};

var passed = 0;
var failed = 0;

foreach (var (name, body) in tests)
{
    try
    {
        body();
        passed++;
        Console.WriteLine($"  [PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"  [FAIL] {name}: {ex.Message}");
    }
}

sw.Stop();
Console.WriteLine($"Haa.Engine.Planner.Tests: {passed}/{passed + failed} passed ({sw.ElapsedMilliseconds} ms)");
return failed == 0 ? 0 : 1;

static void Dp_50Ap_40And25_OptimalBeatsGreedy()
{
    // Classic greedy failure counterexample: 50 AP with stages costing {40, 25}.
    // Greedy picks 40 (leaving 10 wasted). DP MUST pick 25 x 2 = 50 (0 remainder),
    // even when the 40-AP stage has higher utility per run.
    var stages = new List<ApStageOption>
    {
        new("stage_40", "High Cost 40 AP", ApCost: 40, Utility: 100.0, TaskEntry: "AP_combat"),
        new("stage_25", "Medium Cost 25 AP", ApCost: 25, Utility: 10.0, TaskEntry: "AP_combat")
    };

    var dp = FragmentedApSolver.Solve(50, stages);
    AssertEqual(50, dp.TotalSpentAp, "DP must spend all 50 AP instead of greedy 40 AP.");
    AssertEqual(0, dp.RemainingAp, "DP remainder must be 0.");
    AssertEqual(2, dp.TotalRunCount, "DP must schedule 2 runs of 25 AP.");
    AssertEqual(1, dp.Runs.Count, "Expected single grouped stage entry.");
    AssertEqual("stage_25", dp.Runs[0].StageId);
    AssertEqual(2, dp.Runs[0].Count);
    AssertEqual(25, dp.Runs[0].ApCost);

    // Also verify end-to-end via ApPlannerService.
    var planner = new ApPlannerService();
    var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    var plan = planner.Plan(new ApPlanRequest(
        CurrentAp: 50,
        MaxAp: 100,
        ObservedAtUtc: now,
        NowUtc: now,
        Stages: stages));

    AssertEqual(50, plan.TotalSpentAp);
    AssertEqual(0, plan.ExpectedRemainingAp);
    AssertEqual(1, plan.Runs.Count);
    AssertEqual("stage_25", plan.Runs[0].StageId);
    AssertEqual(2, plan.Runs[0].Count);
    AssertNotNull(plan.SuggestedDraft);
    AssertEqual(50, plan.SuggestedDraft!.Budget!.MaxSpentAp);
    AssertEqual(2, plan.SuggestedDraft.Budget.MaxRuns);
    AssertFalse(plan.SuggestedDraft.Budget.AllowPremium);
}

static void Dp_LexicographicTieBreaking_UtilityThenFewerRuns()
{
    // 1. Same spentAp (50), higher utility wins: 25 x 2 (utility 8.0) vs 10 x 5 (utility 5.0).
    var utilityStages = new List<ApStageOption>
    {
        new("s10", "10 AP", ApCost: 10, Utility: 1.0),
        new("s25", "25 AP", ApCost: 25, Utility: 4.0)
    };
    var utilityResult = FragmentedApSolver.Solve(50, utilityStages);
    AssertEqual(50, utilityResult.TotalSpentAp);
    AssertEqual(1, utilityResult.Runs.Count);
    AssertEqual("s25", utilityResult.Runs[0].StageId);
    AssertEqual(2, utilityResult.Runs[0].Count);

    // 2. Same spentAp (50) AND same total utility (5.0), fewer runs wins: 25 x 2 (2 runs) beats 10 x 5 (5 runs).
    var tieStages = new List<ApStageOption>
    {
        new("s10", "10 AP", ApCost: 10, Utility: 1.0),
        new("s25", "25 AP", ApCost: 25, Utility: 2.5)
    };
    var tieResult = FragmentedApSolver.Solve(50, tieStages);
    AssertEqual(50, tieResult.TotalSpentAp);
    AssertEqual(2, tieResult.TotalRunCount);
    AssertEqual("s25", tieResult.Runs[0].StageId);
    AssertEqual(2, tieResult.Runs[0].Count);
}

static void Dp_ZeroBudgetOrUnsolvable_ReturnsEmptyAndNullDraft()
{
    var planner = new ApPlannerService();
    var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    var stages = new List<ApStageOption>
    {
        new("s25", "25 AP", ApCost: 25, Utility: 1.0, TaskEntry: "AP_combat")
    };

    var plan = planner.Plan(new ApPlanRequest(
        CurrentAp: 10,
        MaxAp: 100,
        ObservedAtUtc: now,
        NowUtc: now,
        Stages: stages,
        AllowPotions: false));

    AssertEqual(0, plan.Runs.Count);
    AssertEqual(0, plan.TotalSpentAp);
    AssertEqual(10, plan.ExpectedRemainingAp);
    AssertNull(plan.SuggestedDraft, "SuggestedDraft must be null when 0 runs are planned.");
}

static void Regen_UnknownPhaseDeltaBounds_ExactMinMaxAndMinutesToFull()
{
    var t0 = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    // At t0 (0 min elapsed), AP=50/100 -> missing=50 AP.
    // Unknown phase delta in (0, 8] min -> time to full is in (49*8, 50*8] = (392, 400] min.
    var p0 = ApRegenCalculator.Project(50, 100, t0, t0);
    AssertEqual(50, p0.EstimatedApMin);
    AssertEqual(50, p0.EstimatedApMax);
    AssertEqual(392, p0.MinutesToFullMin);
    AssertEqual(400, p0.MinutesToFullMax);
    AssertFalse(p0.IsFutureTimestamp);
    AssertEqual(0, p0.Warnings.Count);

    // At t0 + 4 min (240s): depending on delta in (0, 8], gained AP is either 0 (delta > 4m) or 1 (delta <= 4m).
    var p4 = ApRegenCalculator.Project(50, 100, t0, t0.AddMinutes(4));
    AssertEqual(50, p4.EstimatedApMin);
    AssertEqual(51, p4.EstimatedApMax);
    AssertEqual(388, p4.MinutesToFullMin);
    AssertEqual(396, p4.MinutesToFullMax);

    // At t0 + 8 min (480s): exact 1 regen cycle -> guaranteed +1 AP regardless of phase delta in (0, 8].
    var p8 = ApRegenCalculator.Project(50, 100, t0, t0.AddMinutes(8));
    AssertEqual(51, p8.EstimatedApMin);
    AssertEqual(51, p8.EstimatedApMax);
    AssertEqual(384, p8.MinutesToFullMin);
    AssertEqual(392, p8.MinutesToFullMax);

    // Horizon projection: +24 min (3 full cycles) from t0 gives +3 AP conservatively.
    var pHorizon = ApRegenCalculator.Project(50, 100, t0, t0, horizonMinutes: 24);
    AssertEqual(53, pHorizon.HorizonApMin);
    AssertEqual(53, pHorizon.HorizonApMax);

    // Already full or overflowed AP: no regen, 0 min to full.
    var pFull = ApRegenCalculator.Project(120, 100, t0, t0.AddMinutes(30));
    AssertEqual(120, pFull.EstimatedApMin);
    AssertEqual(120, pFull.EstimatedApMax);
    AssertEqual(0, pFull.MinutesToFullMin);
    AssertEqual(0, pFull.MinutesToFullMax);
}

static void Regen_FutureObservedAtUtc_WarnsAndClamps()
{
    var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    var future = now.AddMinutes(15);

    var proj = ApRegenCalculator.Project(60, 100, future, now);
    AssertTrue(proj.IsFutureTimestamp, "Future ObservedAtUtc must set IsFutureTimestamp=true.");
    AssertEqual(60, proj.EstimatedApMin);
    AssertEqual(60, proj.EstimatedApMax);
    AssertTrue(
        proj.Warnings.Any(w => w.Contains("OBSERVED_AT_IN_FUTURE", StringComparison.Ordinal)),
        "Expected explicit OBSERVED_AT_IN_FUTURE warning.");

    // Verify planner surfaces the same warning.
    var planner = new ApPlannerService();
    var plan = planner.Plan(new ApPlanRequest(
        CurrentAp: 60,
        MaxAp: 100,
        ObservedAtUtc: future,
        NowUtc: now));
    AssertTrue(
        plan.Warnings.Any(w => w.Contains("OBSERVED_AT_IN_FUTURE", StringComparison.Ordinal)),
        "Planner must propagate OBSERVED_AT_IN_FUTURE warning.");
}

static void HalfPotion_CeilingDivision_101And130AndEdges()
{
    AssertEqual(51, ApRegenCalculator.HalfPotionRecovery(101), "Half potion for MaxAp=101 must be ceil(101/2)=51, not 50.");
    AssertEqual(65, ApRegenCalculator.HalfPotionRecovery(130), "Half potion for MaxAp=130 must be 65.");
    AssertEqual(36, ApRegenCalculator.HalfPotionRecovery(72), "Half potion for MaxAp=72 must be 36.");
    AssertEqual(1, ApRegenCalculator.HalfPotionRecovery(1), "Half potion for MaxAp=1 must be 1.");
    AssertEqual(0, ApRegenCalculator.HalfPotionRecovery(0), "Half potion for MaxAp=0 must be 0.");
    AssertEqual(0, ApRegenCalculator.HalfPotionRecovery(-10), "Half potion for negative MaxAp must be 0.");
    AssertEqual(101, ApRegenCalculator.FullPotionRecovery(101));
}

static void Potions_ZeroByDefault_WhenAllowPotionsFalse()
{
    var planner = new ApPlannerService();
    var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    var stages = new List<ApStageOption>
    {
        new("s25", "25 AP", ApCost: 25, Utility: 1.0, TaskEntry: "AP_combat")
    };

    var plan = planner.Plan(new ApPlanRequest(
        CurrentAp: 25,
        MaxAp: 101,
        ObservedAtUtc: now,
        NowUtc: now,
        Stages: stages,
        AllowPotions: false,
        PotionStock: new PotionStock(Mini: 10, Half: 5, Full: 5),
        TargetSpendAp: 150));

    AssertEqual(0, plan.PotionsUsed.Mini);
    AssertEqual(0, plan.PotionsUsed.Half);
    AssertEqual(0, plan.PotionsUsed.Full);
    AssertEqual(25, plan.TotalSpentAp, "Without potions, must spend only available natural AP.");
    AssertTrue(
        plan.Warnings.Any(w => w.Contains("POTIONS_DISABLED", StringComparison.Ordinal)),
        "Expected POTIONS_DISABLED warning when demand exceeds natural AP.");
}

static void Potions_ProportionalFirstThenMiniTopUp_AndNeverPremiumStones()
{
    // MaxAp = 101 -> Full = 101, Half = 51, Mini = 10.
    // Need 165 AP from low current AP (10): 1 Full (101) + 1 Half (51) + 2 Mini (20) = 172 AP (overflow 7).
    var plan1 = FragmentedApSolver.PlanPotions(
        currentAp: 10,
        maxAp: 101,
        additionalApNeeded: 165,
        stock: new PotionStock(Mini: 5, Half: 5, Full: 5));
    AssertEqual(1, plan1.Used.Full);
    AssertEqual(1, plan1.Used.Half);
    AssertEqual(2, plan1.Used.Mini);
    AssertEqual(172, plan1.TotalRecoveredAp);
    AssertEqual(7, plan1.OverflowAp);
    AssertEqual(0, plan1.ShortfallAp);

    // Exact Half match for MaxAp=101: need 51 AP -> 1 Half, 0 Mini, 0 overflow.
    var plan2 = FragmentedApSolver.PlanPotions(
        currentAp: 10,
        maxAp: 101,
        additionalApNeeded: 51,
        stock: new PotionStock(Mini: 10, Half: 2, Full: 2));
    AssertEqual(0, plan2.Used.Full);
    AssertEqual(1, plan2.Used.Half);
    AssertEqual(0, plan2.Used.Mini);
    AssertEqual(51, plan2.TotalRecoveredAp);
    AssertEqual(0, plan2.OverflowAp);

    // Small remainder: need 25 AP -> 3 Mini (30 AP), saves Half/Full.
    var plan3 = FragmentedApSolver.PlanPotions(
        currentAp: 10,
        maxAp: 101,
        additionalApNeeded: 25,
        stock: new PotionStock(Mini: 5, Half: 2, Full: 2));
    AssertEqual(0, plan3.Used.Full);
    AssertEqual(0, plan3.Used.Half);
    AssertEqual(3, plan3.Used.Mini);
    AssertEqual(30, plan3.TotalRecoveredAp);
    AssertEqual(5, plan3.OverflowAp);

    // Remainder 45 AP with only 2 Mini (20 AP max): must use 1 Half (51 AP) instead of wasting Mini.
    var plan4 = FragmentedApSolver.PlanPotions(
        currentAp: 10,
        maxAp: 101,
        additionalApNeeded: 45,
        stock: new PotionStock(Mini: 2, Half: 2, Full: 2));
    AssertEqual(0, plan4.Used.Full);
    AssertEqual(1, plan4.Used.Half);
    AssertEqual(0, plan4.Used.Mini);
    AssertEqual(51, plan4.TotalRecoveredAp);

    // Insufficient stock: exhausts available potions, reports shortfall, never suggests premium stones.
    var plan5 = FragmentedApSolver.PlanPotions(
        currentAp: 10,
        maxAp: 101,
        additionalApNeeded: 300,
        stock: new PotionStock(Mini: 1, Half: 1, Full: 1));
    AssertEqual(1, plan5.Used.Full);
    AssertEqual(1, plan5.Used.Half);
    AssertEqual(1, plan5.Used.Mini);
    AssertEqual(162, plan5.TotalRecoveredAp);
    AssertEqual(138, plan5.ShortfallAp);
    AssertTrue(
        plan5.Warnings.Any(w => w.Contains("INSUFFICIENT_POTION_STOCK", StringComparison.Ordinal)
            && w.Contains("Premium stones are never suggested", StringComparison.Ordinal)),
        "Expected shortfall warning confirming premium stones are never suggested.");
}

static void MaterialGaps_IntegratedWithInventorySnapshotV1()
{
    var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    var snapshot = new InventorySnapshotV1(
        SchemaVersion: 1,
        EventId: "evt_inv_001",
        CapturedAtUtc: now,
        Source: "mitm-reader",
        PlayerSpaceId: "main_jp",
        Scope: "full",
        Items: new Dictionary<string, InventoryItemEntry>(StringComparer.Ordinal)
        {
            ["seed_atk"] = new InventoryItemEntry(Quantity: 12, Name: "ATK Seed", Category: "seed"),
            ["blossom_fire"] = new InventoryItemEntry(Quantity: 25, Name: "Fire Blossom", Category: "blossom")
        });

    var stages = new List<ApStageOption>
    {
        new(
            StageId: "dungeon_seed",
            Label: "Seed Farm 20 AP",
            ApCost: 20,
            Utility: 1.0,
            DropRates: new Dictionary<string, double>(StringComparer.Ordinal) { ["seed_atk"] = 2.0 },
            TaskEntry: "AP_combat"),
        new(
            StageId: "daily_blossom",
            Label: "Blossom Farm 30 AP",
            ApCost: 30,
            Utility: 1.0,
            DropRates: new Dictionary<string, double>(StringComparer.Ordinal) { ["blossom_fire"] = 5.0 },
            TaskEntry: "AP_combat")
    };

    var request = new ApPlanRequest(
        CurrentAp: 20,
        MaxAp: 100,
        ObservedAtUtc: now,
        NowUtc: now,
        Stages: stages,
        AllowPotions: true,
        PotionStock: new PotionStock(Mini: 3, Half: 2, Full: 1),
        MaterialTargets: new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["seed_atk"] = 20,
            ["blossom_fire"] = 20,
            ["rare_relic"] = 3
        },
        PlayerSpaceId: "main_jp");

    var planner = new ApPlannerService();
    var result = planner.PlanWithInventory(request, snapshot);

    AssertEqual(3, result.MaterialGaps.Count);

    // Deterministic ordinal ordering: blossom_fire, rare_relic, seed_atk.
    var blossom = result.MaterialGaps[0];
    AssertEqual("blossom_fire", blossom.ItemId);
    AssertEqual(20, blossom.TargetQuantity);
    AssertEqual(25, blossom.OwnedQuantity);
    AssertEqual(0, blossom.Deficit);
    AssertEqual(0, blossom.EstimatedRunsNeeded);
    AssertEqual(0, blossom.EstimatedApNeeded);

    var relic = result.MaterialGaps[1];
    AssertEqual("rare_relic", relic.ItemId);
    AssertEqual(3, relic.Deficit);
    AssertNull(relic.RecommendedStageId);
    AssertNull(relic.EstimatedRunsNeeded);
    AssertTrue(
        result.Warnings.Any(w => w.Contains("UNMAPPED_MATERIAL_TARGET", StringComparison.Ordinal)
            && w.Contains("rare_relic", StringComparison.Ordinal)),
        "Expected UNMAPPED_MATERIAL_TARGET warning for rare_relic.");

    var seed = result.MaterialGaps[2];
    AssertEqual("seed_atk", seed.ItemId);
    AssertEqual(20, seed.TargetQuantity);
    AssertEqual(12, seed.OwnedQuantity);
    AssertEqual(8, seed.Deficit);
    AssertEqual("dungeon_seed", seed.RecommendedStageId);
    AssertEqual(4, seed.EstimatedRunsNeeded, "Deficit 8 / rate 2.0 must need 4 runs.");
    AssertEqual(80, seed.EstimatedApNeeded, "4 runs * 20 AP = 80 AP.");

    // Natural AP = 20, needed = 80 -> deficit 60 AP -> 1 Half (50 AP) + 1 Mini (10 AP) = 60 AP!
    AssertEqual(0, result.PotionsUsed.Full);
    AssertEqual(1, result.PotionsUsed.Half);
    AssertEqual(1, result.PotionsUsed.Mini);
    AssertEqual(80, result.TotalSpentAp);
    AssertEqual(0, result.ExpectedRemainingAp);
    AssertNotNull(result.SuggestedDraft);
    AssertEqual(1, result.SuggestedDraft!.Budget!.MaxHalfPotions);
    AssertEqual(1, result.SuggestedDraft.Budget.MaxMiniPotions);
    AssertEqual(0, result.SuggestedDraft.Budget.MaxFullPotions);
    AssertFalse(result.SuggestedDraft.Budget.AllowPremium);

    // Also verify InventoryQueryResult integration produces identical gap calculation.
    var queryResult = new InventoryQueryResult(
        Ok: true,
        ErrorCode: null,
        Message: null,
        TotalSpacesMatched: 1,
        ReturnedResourceCount: 0,
        ReturnedItemCount: 2,
        ReturnedCharacterCount: 0,
        ReturnedArCardCount: 0,
        Truncated: false,
        Spaces:
        [
            new InventoryQuerySpaceResult(
                PlayerSpaceId: "main_jp",
                LastCapturedAtUtc: now,
                Resources: [],
                Items:
                [
                    new InventoryQueriedItem("seed_atk", 12, "ATK Seed", "seed", now, "mitm-reader", "evt_inv_001"),
                    new InventoryQueriedItem("blossom_fire", 25, "Fire Blossom", "blossom", now, "mitm-reader", "evt_inv_001")
                ],
                Characters: [],
                ArCards: [])
        ]);
    var resultFromQuery = planner.PlanWithInventory(request, queryResult);
    AssertEqual(
        JsonSerializer.Serialize(result, PlannerJsonContext.Default.ApPlanResult),
        JsonSerializer.Serialize(resultFromQuery, PlannerJsonContext.Default.ApPlanResult),
        "PlanWithInventory(InventoryQueryResult) must match PlanWithInventory(InventorySnapshotV1).");
}

static void SuggestedDraft_DeterministicAndNativeAotJsonRoundTrip()
{
    var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    var options = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
    {
        ["choose_stage_AP"] = new OptionValue { Value = "EventHigh" },
        ["use_AP_potion"] = new OptionValue
        {
            Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["target_ap"] = "50"
            }
        }
    };

    var request = new ApPlanRequest(
        CurrentAp: 50,
        MaxAp: 101,
        ObservedAtUtc: now.AddMinutes(-4),
        NowUtc: now,
        TargetRemainingAp: 0,
        HorizonMinutes: 0,
        Stages:
        [
            new ApStageOption("s40", "Stage 40", ApCost: 40, Utility: 2.0, TaskEntry: "AP_combat", TaskOptions: options),
            new ApStageOption("s25", "Stage 25", ApCost: 25, Utility: 1.5, TaskEntry: "AP_combat", TaskOptions: options)
        ],
        AllowPotions: false,
        PotionStock: new PotionStock(Mini: 4, Half: 2, Full: 1),
        DeviceId: "127.0.0.1:5555",
        PlayerSpaceId: "main_jp",
        LanguageCode: "zh_cn");

    // Round-trip request through NativeAOT PlannerJsonContext.
    var reqJson = JsonSerializer.Serialize(request, PlannerJsonContext.Default.ApPlanRequest);
    var reqBack = JsonSerializer.Deserialize(reqJson, PlannerJsonContext.Default.ApPlanRequest);
    AssertNotNull(reqBack);
    AssertEqual(50, reqBack!.CurrentAp);
    AssertEqual(101, reqBack.MaxAp);

    var planner = new ApPlannerService();
    var res1 = planner.Plan(request);
    var res2 = planner.Plan(reqBack);

    var json1 = JsonSerializer.Serialize(res1, PlannerJsonContext.Default.ApPlanResult);
    var json2 = JsonSerializer.Serialize(res2, PlannerJsonContext.Default.ApPlanResult);
    AssertEqual(json1, json2, "Identical requests must produce byte-for-byte deterministic JSON output.");

    var roundTripped = JsonSerializer.Deserialize(json1, PlannerJsonContext.Default.ApPlanResult);
    AssertNotNull(roundTripped);
    AssertEqual(50, roundTripped!.EstimatedApMin);
    AssertEqual(51, roundTripped.EstimatedApMax);
    AssertEqual(50, roundTripped.TotalSpentAp);
    AssertEqual(0, roundTripped.ExpectedRemainingAp);
    AssertNotNull(roundTripped.SuggestedDraft);
    AssertEqual("127.0.0.1:5555", roundTripped.SuggestedDraft!.DeviceId);
    AssertEqual("main_jp", roundTripped.SuggestedDraft.PlayerSpaceId);
    AssertEqual("zh_cn", roundTripped.SuggestedDraft.LanguageCode);
    AssertEqual(1, roundTripped.SuggestedDraft.Tasks.Count);
    AssertEqual("AP_combat", roundTripped.SuggestedDraft.Tasks[0].TaskEntry);
    AssertEqual("EventHigh", roundTripped.SuggestedDraft.Tasks[0].Options!["choose_stage_AP"].Value);
    AssertFalse(roundTripped.SuggestedDraft.Budget!.AllowPremium);
}

static void P2_5_SuggestedDraft_PopulatesPerStageMaxRunsAndMaxSpentAp()
{
    var now = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    var planner = new ApPlannerService();
    var plan = planner.Plan(new ApPlanRequest(
        CurrentAp: 90,
        MaxAp: 120,
        ObservedAtUtc: now,
        NowUtc: now,
        Stages:
        [
            new ApStageOption("s40", "Stage 40", ApCost: 40, Utility: 45.0, TaskEntry: "Combat.Entry",
                TaskOptions: new Dictionary<string, OptionValue>(StringComparer.Ordinal) { ["choose_stage_AP"] = new OptionValue { Value = "S40" } }),
            new ApStageOption("s25", "Stage 25", ApCost: 25, Utility: 26.0, TaskEntry: "Combat.Entry",
                TaskOptions: new Dictionary<string, OptionValue>(StringComparer.Ordinal) { ["choose_stage_AP"] = new OptionValue { Value = "S25" } })
        ]));

    // Optimal split for 90 AP is 40x1 + 25x2 (utility 97.0, 90 AP spent).
    AssertEqual(90, plan.TotalSpentAp);
    AssertNotNull(plan.SuggestedDraft);
    AssertEqual(2, plan.SuggestedDraft!.Tasks.Count);
    AssertEqual(1, plan.SuggestedDraft.Tasks[0].MaxRuns);
    AssertEqual(40, plan.SuggestedDraft.Tasks[0].MaxSpentAp);
    AssertEqual(2, plan.SuggestedDraft.Tasks[1].MaxRuns);
    AssertEqual(50, plan.SuggestedDraft.Tasks[1].MaxSpentAp);
}

static void AssertTrue(bool condition, string? message = null)
{
    if (!condition)
        throw new InvalidOperationException(message ?? "Expected true, got false.");
}

static void AssertFalse(bool condition, string? message = null)
{
    if (condition)
        throw new InvalidOperationException(message ?? "Expected false, got true.");
}

static void AssertEqual<T>(T expected, T actual, string? message = null)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException(message ?? $"Expected '{expected}', actual '{actual}'.");
}

static void AssertNotNull(object? value, string? message = null)
{
    if (value is null)
        throw new InvalidOperationException(message ?? "Expected non-null value.");
}

static void AssertNull(object? value, string? message = null)
{
    if (value is not null)
        throw new InvalidOperationException(message ?? $"Expected null, got '{value}'.");
}
