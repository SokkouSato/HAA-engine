using System.Buffers;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Planner;

/// <summary>
/// Pure deterministic solver for:
/// 1. Fragmented AP allocation via 1D unbounded knapsack DP optimizing lexicographic (spentAp, utility, -runCount).
/// 2. Overflow-aware potion budgeting (proportional Full/Half first, fixed Mini top-up, never premium stones).
/// 3. Material-gap farming estimation from target quantities and InventorySnapshotV1 / owned items.
/// </summary>
public static class FragmentedApSolver
{
    public const int MaxDpBudgetAp = 100_000;
    private const double UtilityEpsilon = 1e-9;

    /// <summary>
    /// Solves the 1D unbounded knapsack problem over [0..budgetAp] in O(budgetAp * |stages|) time.
    /// Primary objective: maximize spent AP (minimize remainder).
    /// Secondary objective: maximize total utility.
    /// Tertiary objective: minimize total run count.
    /// </summary>
    public static ApKnapsackResult Solve(int budgetAp, IReadOnlyList<ApStageOption>? stages)
    {
        if (budgetAp <= 0 || stages is null || stages.Count == 0)
        {
            return new ApKnapsackResult(
                BudgetAp: Math.Max(0, budgetAp),
                Runs: [],
                TotalSpentAp: 0,
                RemainingAp: Math.Max(0, budgetAp),
                TotalUtility: 0.0,
                TotalRunCount: 0);
        }

        var validStages = new List<ApStageOption>(stages.Count);
        foreach (var stage in stages)
        {
            if (stage.ApCost > 0 && stage.ApCost <= budgetAp)
                validStages.Add(stage);
        }

        if (validStages.Count == 0)
        {
            return new ApKnapsackResult(
                BudgetAp: budgetAp,
                Runs: [],
                TotalSpentAp: 0,
                RemainingAp: budgetAp,
                TotalUtility: 0.0,
                TotalRunCount: 0);
        }

        var cappedBudget = Math.Min(budgetAp, MaxDpBudgetAp);
        var dpLen = cappedBudget + 1;
        var reachable = ArrayPool<bool>.Shared.Rent(dpLen);
        var bestUtility = ArrayPool<double>.Shared.Rent(dpLen);
        var bestRuns = ArrayPool<int>.Shared.Rent(dpLen);
        var lastStage = ArrayPool<int>.Shared.Rent(dpLen);
        var prevAp = ArrayPool<int>.Shared.Rent(dpLen);
        try
        {
            Array.Clear(reachable, 0, dpLen);
            Array.Clear(bestUtility, 0, dpLen);
            Array.Fill(bestRuns, int.MaxValue, 0, dpLen);
            Array.Fill(lastStage, -1, 0, dpLen);
            Array.Fill(prevAp, -1, 0, dpLen);

            reachable[0] = true;
            bestUtility[0] = 0.0;
            bestRuns[0] = 0;

            for (var a = 1; a <= cappedBudget; a++)
            {
                for (var s = 0; s < validStages.Count; s++)
                {
                    var stage = validStages[s];
                    var cost = stage.ApCost;
                    if (cost > a)
                        continue;

                    var prev = a - cost;
                    if (!reachable[prev])
                        continue;

                    var candUtility = bestUtility[prev] + stage.Utility;
                    var candRuns = bestRuns[prev] + 1;

                    var isBetter = !reachable[a]
                        || candUtility > bestUtility[a] + UtilityEpsilon
                        || (Math.Abs(candUtility - bestUtility[a]) <= UtilityEpsilon && candRuns < bestRuns[a]);

                    if (isBetter)
                    {
                        reachable[a] = true;
                        bestUtility[a] = candUtility;
                        bestRuns[a] = candRuns;
                        lastStage[a] = s;
                        prevAp[a] = prev;
                    }
                }
            }

            var bestSpent = 0;
            for (var a = cappedBudget; a >= 0; a--)
            {
                if (reachable[a])
                {
                    bestSpent = a;
                    break;
                }
            }

            if (bestSpent == 0)
            {
                return new ApKnapsackResult(
                    BudgetAp: budgetAp,
                    Runs: [],
                    TotalSpentAp: 0,
                    RemainingAp: budgetAp,
                    TotalUtility: 0.0,
                    TotalRunCount: 0);
            }

            var counts = new int[validStages.Count];
            var cursor = bestSpent;
            while (cursor > 0)
            {
                var stageIdx = lastStage[cursor];
                counts[stageIdx]++;
                cursor = prevAp[cursor];
            }

            var runs = new List<ApPlannedRun>();
            for (var s = 0; s < validStages.Count; s++)
            {
                if (counts[s] <= 0)
                    continue;

                var stage = validStages[s];
                runs.Add(new ApPlannedRun(
                    StageId: stage.StageId,
                    Label: stage.Label,
                    Count: counts[s],
                    ApCost: stage.ApCost));
            }

            return new ApKnapsackResult(
                BudgetAp: budgetAp,
                Runs: runs,
                TotalSpentAp: bestSpent,
                RemainingAp: budgetAp - bestSpent,
                TotalUtility: bestUtility[bestSpent],
                TotalRunCount: bestRuns[bestSpent]);
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(reachable);
            ArrayPool<double>.Shared.Return(bestUtility);
            ArrayPool<int>.Shared.Return(bestRuns);
            ArrayPool<int>.Shared.Return(lastStage);
            ArrayPool<int>.Shared.Return(prevAp);
        }
    }

    /// <summary>
    /// Plans potion usage to cover additionalApNeeded above natural AP.
    /// Strategy:
    /// - Uses proportional potions (Full = maxAp, Half = ceil(maxAp / 2)) first for bulk deficit.
    /// - Tops up the smaller remainder with fixed Mini potions to minimize overshoot.
    /// - Falls back to the smallest proportional potion only when Mini stock cannot cover the remainder.
    /// - Never suggests premium stones.
    /// </summary>
    public static PotionPlanResult PlanPotions(
        int currentAp,
        int maxAp,
        int additionalApNeeded,
        PotionStock? stock,
        int miniPotionAp = ApRegenCalculator.DefaultMiniPotionAp)
    {
        var warnings = new List<string>();
        if (additionalApNeeded <= 0)
        {
            return new PotionPlanResult(
                Used: PotionStock.Empty,
                TotalRecoveredAp: 0,
                OverflowAp: 0,
                ShortfallAp: 0,
                Warnings: warnings);
        }

        var availMini = Math.Max(0, stock?.Mini ?? 0);
        var availHalf = Math.Max(0, stock?.Half ?? 0);
        var availFull = Math.Max(0, stock?.Full ?? 0);

        var fullAp = ApRegenCalculator.FullPotionRecovery(maxAp);
        var halfAp = ApRegenCalculator.HalfPotionRecovery(maxAp);
        var miniAp = Math.Max(1, miniPotionAp);

        var usedFull = 0;
        var usedHalf = 0;
        var usedMini = 0;
        var remaining = additionalApNeeded;

        // Phase 1: Consume proportional potions that fit within the remaining deficit without overshooting.
        if (fullAp > 0 && availFull > 0 && remaining >= fullAp)
        {
            var takeFull = Math.Min(availFull, remaining / fullAp);
            usedFull += takeFull;
            availFull -= takeFull;
            remaining -= takeFull * fullAp;
        }

        if (halfAp > 0 && availHalf > 0 && remaining >= halfAp)
        {
            var takeHalf = Math.Min(availHalf, remaining / halfAp);
            usedHalf += takeHalf;
            availHalf -= takeHalf;
            remaining -= takeHalf * halfAp;
        }

        // Phase 2: Cover any leftover remainder (< halfAp when Half is available, or < fullAp when Full is available).
        if (remaining > 0)
        {
            var miniCapacity = (long)availMini * miniAp;
            if (remaining <= miniCapacity)
            {
                var takeMini = (remaining + miniAp - 1) / miniAp;
                usedMini += takeMini;
                availMini -= takeMini;
                remaining -= takeMini * miniAp;
            }
            else if (availHalf > 0 && halfAp > 0)
            {
                // Mini stock alone cannot cover remaining; use 1 Half potion instead of burning Mini needlessly.
                usedHalf += 1;
                availHalf -= 1;
                remaining -= halfAp;
            }
            else if (availFull > 0 && fullAp > 0)
            {
                // Mini and Half cannot cover remaining; use 1 Full potion.
                usedFull += 1;
                availFull -= 1;
                remaining -= fullAp;
            }
            else if (availMini > 0)
            {
                // Exhaust all available Mini potions.
                usedMini += availMini;
                remaining -= availMini * miniAp;
                availMini = 0;
            }
        }

        var recoveredAp = (usedFull * fullAp) + (usedHalf * halfAp) + (usedMini * miniAp);
        var overflowAp = Math.Max(0, recoveredAp - additionalApNeeded);
        var shortfallAp = Math.Max(0, additionalApNeeded - recoveredAp);

        if ((usedFull > 0 || usedHalf > 0) && maxAp > 0 && currentAp > maxAp / 2)
        {
            warnings.Add(
                "HIGH_AP_PROPORTIONAL_POTION: Spend natural AP down before drinking proportional potions to avoid unnecessary AP overflow.");
        }

        if (shortfallAp > 0)
        {
            warnings.Add(
                $"INSUFFICIENT_POTION_STOCK: Potion stock recovers {recoveredAp} AP, short by {shortfallAp} AP of the {additionalApNeeded} AP target. Premium stones are never suggested.");
        }

        return new PotionPlanResult(
            Used: new PotionStock(Mini: usedMini, Half: usedHalf, Full: usedFull),
            TotalRecoveredAp: recoveredAp,
            OverflowAp: overflowAp,
            ShortfallAp: shortfallAp,
            Warnings: warnings);
    }

    /// <summary>
    /// Extracts itemId -> quantity mapping directly from an InventorySnapshotV1.
    /// </summary>
    public static IReadOnlyDictionary<string, int> ExtractOwnedItems(InventorySnapshotV1? snapshot)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (snapshot?.Items is null)
            return result;

        foreach (var (itemId, entry) in snapshot.Items)
        {
            if (string.IsNullOrWhiteSpace(itemId))
                continue;
            result[itemId] = Math.Max(0, entry.Quantity);
        }

        return result;
    }

    /// <summary>
    /// Extracts itemId -> quantity mapping directly from an InventoryQueryResult.
    /// When multiple spaces are present, quantities for the same itemId are summed (or pass a single playerSpaceId query).
    /// </summary>
    public static IReadOnlyDictionary<string, int> ExtractOwnedItems(InventoryQueryResult? queryResult)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (queryResult?.Spaces is null)
            return result;

        foreach (var space in queryResult.Spaces)
        {
            if (space.Items is null)
                continue;
            foreach (var item in space.Items)
            {
                if (string.IsNullOrWhiteSpace(item.ItemId))
                    continue;
                var qty = Math.Max(0, item.Quantity);
                result[item.ItemId] = result.TryGetValue(item.ItemId, out var existing)
                    ? existing + qty
                    : qty;
            }
        }

        return result;
    }

    /// <summary>
    /// Computes material gaps (target - owned) and recommends the most AP-efficient farming stage per item.
    /// </summary>
    public static IReadOnlyList<MaterialGapEstimate> EstimateMaterialGaps(
        IReadOnlyDictionary<string, int>? materialTargets,
        IReadOnlyDictionary<string, int>? ownedItems,
        IReadOnlyList<ApStageOption>? stages)
    {
        if (materialTargets is null || materialTargets.Count == 0)
            return [];

        var validStages = stages is null
            ? []
            : stages.Where(s => s.ApCost > 0).ToList();

        var orderedKeys = materialTargets.Keys
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var gaps = new List<MaterialGapEstimate>(orderedKeys.Count);

        foreach (var itemId in orderedKeys)
        {
            var target = Math.Max(0, materialTargets[itemId]);
            var owned = ownedItems is not null && ownedItems.TryGetValue(itemId, out var qty)
                ? Math.Max(0, qty)
                : 0;
            var deficit = Math.Max(0, target - owned);

            ApStageOption? bestStage = null;
            double bestRate = 0.0;
            double bestRatePerAp = -1.0;

            foreach (var stage in validStages)
            {
                if (stage.DropRates is null || !stage.DropRates.TryGetValue(itemId, out var rate) || rate <= 0.0)
                    continue;

                var ratePerAp = rate / stage.ApCost;
                var isBetter = bestStage is null
                    || ratePerAp > bestRatePerAp + UtilityEpsilon
                    || (Math.Abs(ratePerAp - bestRatePerAp) <= UtilityEpsilon && rate > bestRate + UtilityEpsilon)
                    || (Math.Abs(ratePerAp - bestRatePerAp) <= UtilityEpsilon
                        && Math.Abs(rate - bestRate) <= UtilityEpsilon
                        && stage.ApCost < bestStage.ApCost)
                    || (Math.Abs(ratePerAp - bestRatePerAp) <= UtilityEpsilon
                        && Math.Abs(rate - bestRate) <= UtilityEpsilon
                        && stage.ApCost == bestStage.ApCost
                        && string.CompareOrdinal(stage.StageId, bestStage.StageId) < 0);

                if (isBetter)
                {
                    bestStage = stage;
                    bestRate = rate;
                    bestRatePerAp = ratePerAp;
                }
            }

            if (deficit == 0)
            {
                gaps.Add(new MaterialGapEstimate(
                    ItemId: itemId,
                    TargetQuantity: target,
                    OwnedQuantity: owned,
                    Deficit: 0,
                    RecommendedStageId: bestStage?.StageId,
                    DropRatePerRun: bestStage is null ? null : bestRate,
                    EstimatedRunsNeeded: 0,
                    EstimatedApNeeded: 0));
            }
            else if (bestStage is not null)
            {
                var runsNeeded = Math.Max(1, (int)Math.Ceiling((deficit / bestRate) - 1e-9));
                var apNeeded = runsNeeded * bestStage.ApCost;
                gaps.Add(new MaterialGapEstimate(
                    ItemId: itemId,
                    TargetQuantity: target,
                    OwnedQuantity: owned,
                    Deficit: deficit,
                    RecommendedStageId: bestStage.StageId,
                    DropRatePerRun: bestRate,
                    EstimatedRunsNeeded: runsNeeded,
                    EstimatedApNeeded: apNeeded));
            }
            else
            {
                gaps.Add(new MaterialGapEstimate(
                    ItemId: itemId,
                    TargetQuantity: target,
                    OwnedQuantity: owned,
                    Deficit: deficit,
                    RecommendedStageId: null,
                    DropRatePerRun: null,
                    EstimatedRunsNeeded: null,
                    EstimatedApNeeded: null));
            }
        }

        return gaps;
    }
}
