using System.Text.Json.Serialization;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Planner;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(PotionStock))]
[JsonSerializable(typeof(ApStageOption))]
[JsonSerializable(typeof(ApPlanRequest))]
[JsonSerializable(typeof(ApPlannedRun))]
[JsonSerializable(typeof(MaterialGapEstimate))]
[JsonSerializable(typeof(ApRegenProjection))]
[JsonSerializable(typeof(ApKnapsackResult))]
[JsonSerializable(typeof(PotionPlanResult))]
[JsonSerializable(typeof(ApPlanResult))]
[JsonSerializable(typeof(RunDraft))]
[JsonSerializable(typeof(TaskDraft))]
[JsonSerializable(typeof(RunBudget))]
[JsonSerializable(typeof(RequestedExecutionPolicy))]
[JsonSerializable(typeof(OptionValue))]
public sealed partial class PlannerJsonContext : JsonSerializerContext;
