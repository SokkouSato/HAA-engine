using Haa.Engine.Abstractions;

namespace Haa.Engine.Planner;

/// <summary>
/// Public facade for deterministic AP regeneration projection, fragmented AP knapsack planning,
/// potion budgeting, material-gap estimation, and ready-to-preview RunDraft generation.
/// </summary>
public sealed class ApPlannerService
{
    public ApPlanResult Plan(ApPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var warnings = new List<string>();
        var nowUtc = request.NowUtc ?? DateTimeOffset.UtcNow;

        if (request.CurrentAp < 0)
            warnings.Add($"NEGATIVE_CURRENT_AP: CurrentAp ({request.CurrentAp}) was negative and clamped to 0.");
        if (request.MaxAp <= 0)
            warnings.Add($"NON_POSITIVE_MAX_AP: MaxAp ({request.MaxAp}) must be > 0 for regen and proportional potion calculations.");
        if (request.TargetRemainingAp < 0)
            warnings.Add($"NEGATIVE_TARGET_REMAINING_AP: TargetRemainingAp ({request.TargetRemainingAp}) was negative and clamped to 0.");
        if (request.HorizonMinutes < 0)
            warnings.Add($"NEGATIVE_HORIZON_MINUTES: HorizonMinutes ({request.HorizonMinutes}) was negative and clamped to 0.");

        var currentAp = Math.Max(0, request.CurrentAp);
        var maxAp = Math.Max(0, request.MaxAp);
        var targetRemainingAp = Math.Max(0, request.TargetRemainingAp);
        var horizonMinutes = Math.Max(0, request.HorizonMinutes);

        var projection = ApRegenCalculator.Project(
            observedAp: currentAp,
            maxAp: maxAp,
            observedAtUtc: request.ObservedAtUtc,
            nowUtc: nowUtc,
            horizonMinutes: horizonMinutes);
        warnings.AddRange(projection.Warnings);

        var validStages = new List<ApStageOption>();
        var stageLookup = new Dictionary<string, ApStageOption>(StringComparer.Ordinal);
        if (request.Stages is not null)
        {
            foreach (var stage in request.Stages)
            {
                if (stage.ApCost <= 0)
                {
                    warnings.Add(
                        $"INVALID_STAGE_AP_COST: Stage '{stage.StageId}' has non-positive ApCost ({stage.ApCost}) and was ignored.");
                    continue;
                }

                validStages.Add(stage);
                stageLookup.TryAdd(stage.StageId, stage);
            }
        }

        var materialGaps = FragmentedApSolver.EstimateMaterialGaps(
            materialTargets: request.MaterialTargets,
            ownedItems: request.OwnedItems,
            stages: validStages);

        foreach (var gap in materialGaps)
        {
            if (gap.Deficit > 0 && gap.RecommendedStageId is null)
            {
                warnings.Add(
                    $"UNMAPPED_MATERIAL_TARGET: No stage provides drops for item '{gap.ItemId}' (deficit {gap.Deficit}).");
            }
        }

        var materialRequiredAp = EstimateRequiredApForMaterialGaps(materialGaps, stageLookup);
        var spendableNaturalAp = Math.Max(0, projection.HorizonApMin - targetRemainingAp);

        int desiredSpendAp;
        if (request.TargetSpendAp.HasValue)
        {
            desiredSpendAp = Math.Max(0, request.TargetSpendAp.Value);
        }
        else if (materialRequiredAp > 0)
        {
            desiredSpendAp = materialRequiredAp;
        }
        else if (request.AllowPotions && validStages.Count > 0)
        {
            var cheapestStageCost = validStages.Min(s => s.ApCost);
            desiredSpendAp = spendableNaturalAp < cheapestStageCost
                ? cheapestStageCost
                : spendableNaturalAp;
        }
        else
        {
            desiredSpendAp = spendableNaturalAp;
        }

        var potionsUsed = PotionStock.Empty;
        var potionRecoveredAp = 0;

        if (request.AllowPotions)
        {
            var additionalApNeeded = Math.Max(0, desiredSpendAp - spendableNaturalAp);
            if (additionalApNeeded > 0)
            {
                if (request.PotionStock is null)
                {
                    warnings.Add(
                        "NO_POTION_STOCK: AllowPotions is true and extra AP is needed, but PotionStock was not provided; 0 potions planned.");
                }
                else
                {
                    var potionPlan = FragmentedApSolver.PlanPotions(
                        currentAp: projection.EstimatedApMin,
                        maxAp: maxAp,
                        additionalApNeeded: additionalApNeeded,
                        stock: request.PotionStock,
                        miniPotionAp: request.MiniPotionAp);

                    potionsUsed = potionPlan.Used;
                    potionRecoveredAp = potionPlan.TotalRecoveredAp;
                    warnings.AddRange(potionPlan.Warnings);
                }
            }
        }
        else if (desiredSpendAp > spendableNaturalAp)
        {
            warnings.Add(
                $"POTIONS_DISABLED: Needed {desiredSpendAp} AP exceeds natural spendable AP ({spendableNaturalAp}); planning within natural AP only because AllowPotions is false.");
        }

        var totalAvailableAp = projection.HorizonApMin + potionRecoveredAp;
        var totalSpendableAp = Math.Max(0, totalAvailableAp - targetRemainingAp);
        var dpBudgetAp = request.TargetSpendAp.HasValue
            ? Math.Min(totalSpendableAp, Math.Max(0, request.TargetSpendAp.Value))
            : totalSpendableAp;

        if (dpBudgetAp > FragmentedApSolver.MaxDpBudgetAp)
        {
            warnings.Add(
                $"DP_BUDGET_CAPPED: Spendable AP budget ({dpBudgetAp}) exceeded planner DP cap ({FragmentedApSolver.MaxDpBudgetAp}) and was clamped.");
            dpBudgetAp = FragmentedApSolver.MaxDpBudgetAp;
        }

        var planningStages = ApplyMaterialUtilityBoost(validStages, materialGaps);
        var knapsack = FragmentedApSolver.Solve(dpBudgetAp, planningStages);

        var totalSpentAp = knapsack.TotalSpentAp;
        var expectedRemainingAp = Math.Max(0, totalAvailableAp - totalSpentAp);

        var suggestedDraft = BuildSuggestedDraft(
            runs: knapsack.Runs,
            stageLookup: stageLookup,
            totalSpentAp: totalSpentAp,
            totalRuns: knapsack.TotalRunCount,
            potionsUsed: potionsUsed,
            request: request,
            warnings: warnings);

        return new ApPlanResult(
            EstimatedApMin: projection.EstimatedApMin,
            EstimatedApMax: projection.EstimatedApMax,
            MinutesToFullMin: projection.MinutesToFullMin,
            MinutesToFullMax: projection.MinutesToFullMax,
            Runs: knapsack.Runs,
            TotalSpentAp: totalSpentAp,
            ExpectedRemainingAp: expectedRemainingAp,
            PotionsUsed: potionsUsed,
            MaterialGaps: materialGaps,
            SuggestedDraft: suggestedDraft,
            Warnings: warnings);
    }

    /// <summary>
    /// Convenience overload that hydrates OwnedItems directly from an InventorySnapshotV1.
    /// Any explicit entries in request.OwnedItems take precedence over snapshot values.
    /// </summary>
    public ApPlanResult PlanWithInventory(ApPlanRequest request, InventorySnapshotV1? inventory)
    {
        ArgumentNullException.ThrowIfNull(request);

        var mergedOwned = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (itemId, qty) in FragmentedApSolver.ExtractOwnedItems(inventory))
        {
            mergedOwned[itemId] = qty;
        }

        if (request.OwnedItems is not null)
        {
            foreach (var (itemId, qty) in request.OwnedItems)
            {
                mergedOwned[itemId] = qty;
            }
        }

        return Plan(request with { OwnedItems = mergedOwned });
    }

    /// <summary>
    /// Convenience overload that hydrates OwnedItems directly from an InventoryQueryResult.
    /// Any explicit entries in request.OwnedItems take precedence over queried values.
    /// </summary>
    public ApPlanResult PlanWithInventory(ApPlanRequest request, InventoryQueryResult? queryResult)
    {
        ArgumentNullException.ThrowIfNull(request);

        var mergedOwned = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (itemId, qty) in FragmentedApSolver.ExtractOwnedItems(queryResult))
        {
            mergedOwned[itemId] = qty;
        }

        if (request.OwnedItems is not null)
        {
            foreach (var (itemId, qty) in request.OwnedItems)
            {
                mergedOwned[itemId] = qty;
            }
        }

        return Plan(request with { OwnedItems = mergedOwned });
    }

    private static int EstimateRequiredApForMaterialGaps(
        IReadOnlyList<MaterialGapEstimate> gaps,
        IReadOnlyDictionary<string, ApStageOption> stageLookup)
    {
        if (gaps.Count == 0)
            return 0;

        var maxRunsPerStage = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var gap in gaps)
        {
            if (gap.Deficit <= 0 || gap.RecommendedStageId is null || !gap.EstimatedRunsNeeded.HasValue)
                continue;

            if (!maxRunsPerStage.TryGetValue(gap.RecommendedStageId, out var existing) ||
                gap.EstimatedRunsNeeded.Value > existing)
            {
                maxRunsPerStage[gap.RecommendedStageId] = gap.EstimatedRunsNeeded.Value;
            }
        }

        long totalAp = 0;
        foreach (var (stageId, runs) in maxRunsPerStage)
        {
            if (stageLookup.TryGetValue(stageId, out var stage))
                totalAp += (long)runs * stage.ApCost;
        }

        return totalAp >= int.MaxValue ? int.MaxValue : (int)totalAp;
    }

    private static IReadOnlyList<ApStageOption> ApplyMaterialUtilityBoost(
        IReadOnlyList<ApStageOption> stages,
        IReadOnlyList<MaterialGapEstimate> gaps)
    {
        var deficitItems = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gap in gaps)
        {
            if (gap.Deficit > 0)
                deficitItems.Add(gap.ItemId);
        }

        if (deficitItems.Count == 0)
            return stages;

        var adjusted = new List<ApStageOption>(stages.Count);
        foreach (var stage in stages)
        {
            var bonus = 0.0;
            if (stage.DropRates is not null)
            {
                foreach (var (itemId, rate) in stage.DropRates)
                {
                    if (rate > 0.0 && deficitItems.Contains(itemId))
                        bonus += rate;
                }
            }

            adjusted.Add(bonus > 0.0
                ? stage with { Utility = stage.Utility + bonus }
                : stage);
        }

        return adjusted;
    }

    private static RunDraft? BuildSuggestedDraft(
        IReadOnlyList<ApPlannedRun> runs,
        IReadOnlyDictionary<string, ApStageOption> stageLookup,
        int totalSpentAp,
        int totalRuns,
        PotionStock potionsUsed,
        ApPlanRequest request,
        List<string> warnings)
    {
        if (runs.Count == 0)
            return null;

        var taskDrafts = new List<TaskDraft>(runs.Count);
        foreach (var run in runs)
        {
            if (!stageLookup.TryGetValue(run.StageId, out var stage) || string.IsNullOrWhiteSpace(stage.TaskEntry))
            {
                warnings.Add(
                    $"UNMAPPED_STAGE_TASK_ENTRY: Planned stage '{run.StageId}' has no TaskEntry and was omitted from SuggestedDraft.");
                continue;
            }

            var taskRuns = Math.Max(1, run.Count);
            var taskAp = checked(taskRuns * run.ApCost);
            taskDrafts.Add(new TaskDraft(
                TaskEntry: stage.TaskEntry,
                Options: CloneOptionsDeterministic(stage.TaskOptions),
                MaxRuns: taskRuns,
                MaxSpentAp: taskAp));
        }

        if (taskDrafts.Count == 0)
        {
            warnings.Add("NO_TASK_ENTRY_MAPPED: Planned runs contain no TaskEntry mappings; SuggestedDraft is null.");
            return null;
        }

        var runSummary = string.Join(", ", runs.Select(r => $"{r.StageId} x{r.Count}"));
        var notes =
            $"AP planner draft: {totalRuns} run(s), {totalSpentAp} AP ({runSummary}); potions mini={potionsUsed.Mini} half={potionsUsed.Half} full={potionsUsed.Full}";

        return new RunDraft(
            Tasks: taskDrafts,
            Budget: new RunBudget(
                MaxSpentAp: totalSpentAp,
                MaxRuns: totalRuns,
                AllowPremium: false,
                MaxMiniPotions: potionsUsed.Mini,
                MaxHalfPotions: potionsUsed.Half,
                MaxFullPotions: potionsUsed.Full),
            Policy: new RequestedExecutionPolicy(
                PreRunScript: null,
                PostRunScript: null,
                RunProgram: false,
                Shutdown: false,
                CloseController: false,
                StrictMode: true,
                UntrustedSource: true),
            DeviceId: request.DeviceId,
            PlayerSpaceId: request.PlayerSpaceId,
            LanguageCode: request.LanguageCode,
            Notes: notes);
    }

    private static IReadOnlyDictionary<string, OptionValue>? CloneOptionsDeterministic(
        IReadOnlyDictionary<string, OptionValue>? options)
    {
        if (options is null || options.Count == 0)
            return null;

        var sorted = new SortedDictionary<string, OptionValue>(StringComparer.Ordinal);
        foreach (var (key, value) in options)
        {
            sorted[key] = CloneOptionValue(value);
        }

        return sorted;
    }

    private static OptionValue CloneOptionValue(OptionValue src)
    {
        Dictionary<string, string>? inputs = null;
        if (src.Inputs is not null)
        {
            inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in src.Inputs.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                inputs[key] = src.Inputs[key];
            }
        }

        Dictionary<string, OptionValue>? children = null;
        if (src.Children is not null)
        {
            children = new Dictionary<string, OptionValue>(StringComparer.Ordinal);
            foreach (var key in src.Children.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                children[key] = CloneOptionValue(src.Children[key]);
            }
        }

        return new OptionValue
        {
            Value = src.Value,
            SelectedCases = src.SelectedCases is null ? null : [.. src.SelectedCases],
            Inputs = inputs,
            Children = children
        };
    }
}
