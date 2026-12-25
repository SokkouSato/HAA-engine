using System.Text.Json.Serialization;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Planner;

public sealed record PotionStock(
    int Mini = 0,
    int Half = 0,
    int Full = 0)
{
    public static readonly PotionStock Empty = new(0, 0, 0);

    [JsonIgnore]
    public bool IsEmpty => Mini <= 0 && Half <= 0 && Full <= 0;
}

public sealed record ApStageOption(
    string StageId,
    string Label,
    int ApCost,
    double Utility = 1.0,
    IReadOnlyDictionary<string, double>? DropRates = null,
    string? TaskEntry = null,
    IReadOnlyDictionary<string, OptionValue>? TaskOptions = null);

public sealed record ApPlanRequest(
    int CurrentAp,
    int MaxAp,
    DateTimeOffset? ObservedAtUtc = null,
    DateTimeOffset? NowUtc = null,
    int TargetRemainingAp = 0,
    int HorizonMinutes = 0,
    IReadOnlyList<ApStageOption>? Stages = null,
    bool AllowPotions = false,
    PotionStock? PotionStock = null,
    IReadOnlyDictionary<string, int>? MaterialTargets = null,
    IReadOnlyDictionary<string, int>? OwnedItems = null,
    int? TargetSpendAp = null,
    int MiniPotionAp = ApRegenCalculator.DefaultMiniPotionAp,
    string? DeviceId = null,
    string? PlayerSpaceId = null,
    string? LanguageCode = null);

public sealed record ApPlannedRun(
    string StageId,
    string Label,
    int Count,
    int ApCost);

public sealed record MaterialGapEstimate(
    string ItemId,
    int TargetQuantity,
    int OwnedQuantity,
    int Deficit,
    string? RecommendedStageId,
    double? DropRatePerRun,
    int? EstimatedRunsNeeded,
    int? EstimatedApNeeded);

public sealed record ApRegenProjection(
    int ObservedAp,
    int MaxAp,
    int EstimatedApMin,
    int EstimatedApMax,
    int HorizonApMin,
    int HorizonApMax,
    int MinutesToFullMin,
    int MinutesToFullMax,
    bool IsFutureTimestamp,
    IReadOnlyList<string> Warnings);

public sealed record ApKnapsackResult(
    int BudgetAp,
    IReadOnlyList<ApPlannedRun> Runs,
    int TotalSpentAp,
    int RemainingAp,
    double TotalUtility,
    int TotalRunCount);

public sealed record PotionPlanResult(
    PotionStock Used,
    int TotalRecoveredAp,
    int OverflowAp,
    int ShortfallAp,
    IReadOnlyList<string> Warnings);

public sealed record ApPlanResult(
    int EstimatedApMin,
    int EstimatedApMax,
    int MinutesToFullMin,
    int MinutesToFullMax,
    IReadOnlyList<ApPlannedRun> Runs,
    int TotalSpentAp,
    int ExpectedRemainingAp,
    PotionStock PotionsUsed,
    IReadOnlyList<MaterialGapEstimate> MaterialGaps,
    RunDraft? SuggestedDraft,
    IReadOnlyList<string> Warnings);
