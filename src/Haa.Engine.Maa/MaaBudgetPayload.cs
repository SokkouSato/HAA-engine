using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Maa;

public sealed record BudgetV1Document(
    string Schema,
    string IntentId,
    string ContentDigest,
    bool AllowPremium,
    int? MaxSpentAp,
    int? MaxRuns,
    int MaxMiniPotions,
    int MaxHalfPotions,
    int MaxFullPotions,
    bool StrictMode,
    bool CloseController,
    DateTimeOffset GeneratedAtUtc);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(BudgetV1Document))]
public sealed partial class MaaAdapterJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(MaaLiveProbeTimings))]
[JsonSerializable(typeof(MaaLiveProbeResult))]
public sealed partial class MaaProbeJsonContext : JsonSerializerContext;

/// <summary>
/// Serializes and injects `budget.v1` configuration into both the runtime budget file
/// (passed via environment variable to the Python Agent) and task pipeline overrides.
/// </summary>
public static class MaaBudgetPayloadBuilder
{
    public const string SchemaName = "budget.v1";

    public static BudgetV1Document CreateDocument(
        string intentId,
        CompiledCommitment commitment,
        DateTimeOffset? generatedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(commitment);
        if (commitment.Budget.AllowPremium)
            throw new InvalidOperationException("allowPremium=true is permanently forbidden by budget.v1 safety policy.");

        return new BudgetV1Document(
            Schema: SchemaName,
            IntentId: intentId,
            ContentDigest: commitment.ContentDigest,
            AllowPremium: false,
            MaxSpentAp: commitment.Budget.MaxSpentAp,
            MaxRuns: commitment.Budget.MaxRuns,
            MaxMiniPotions: commitment.Budget.MaxMiniPotions,
            MaxHalfPotions: commitment.Budget.MaxHalfPotions,
            MaxFullPotions: commitment.Budget.MaxFullPotions,
            StrictMode: commitment.Policy.StrictMode,
            CloseController: commitment.Policy.CloseController,
            GeneratedAtUtc: generatedAtUtc ?? DateTimeOffset.UtcNow);
    }

    public static string SerializeBudgetV1Json(BudgetV1Document doc)
        => JsonSerializer.Serialize(doc, MaaAdapterJsonContext.Default.BudgetV1Document);

    public static string PersistBudgetV1File(string workspaceRoot, BudgetV1Document doc)
    {
        var dir = Path.Combine(Path.GetFullPath(workspaceRoot), "data", "execution", "budgets");
        Directory.CreateDirectory(dir);
        var fileName = $"{SanitizeFileToken(doc.IntentId)}.budget.v1.json";
        var path = Path.Combine(dir, fileName);
        var json = SerializeBudgetV1Json(doc);
        AtomicFileWriter.WriteAllTextAtomic(path, json);
        return path;
    }

    /// <summary>
    /// Ensures `Global.AutoCombat.Budget` is present in the task's pipeline override JSON
    /// with `schema: "budget.v1"` and `allow_premium: false`.
    /// </summary>
    public static string EnsurePipelineBudgetOverride(string pipelineOverrideJson, RunBudget budget)
    {
        if (budget.AllowPremium)
            throw new InvalidOperationException("allowPremium=true is permanently forbidden by budget.v1 safety policy.");

        JsonObject root;
        if (string.IsNullOrWhiteSpace(pipelineOverrideJson))
        {
            root = new JsonObject();
        }
        else
        {
            root = JsonNode.Parse(pipelineOverrideJson) as JsonObject ?? new JsonObject();
        }

        var effectiveMaxRuns = budget.MaxRuns;
        var effectiveMaxSpentAp = budget.MaxSpentAp;
        if (root["Global.AutoCombat.Budget"] is JsonObject existingBudgetNode &&
            existingBudgetNode["action"] is JsonObject existingAction &&
            existingAction["param"] is JsonObject existingParam &&
            existingParam["custom_action_param"] is JsonObject existingCap)
        {
            if (TryReadInt(existingCap["max_runs"], out var taskMaxRuns) && taskMaxRuns >= 0)
            {
                effectiveMaxRuns = effectiveMaxRuns.HasValue
                    ? Math.Min(effectiveMaxRuns.Value, taskMaxRuns)
                    : taskMaxRuns;
            }
            if (TryReadInt(existingCap["max_spent_ap"], out var taskMaxSpentAp) && taskMaxSpentAp >= 0)
            {
                effectiveMaxSpentAp = effectiveMaxSpentAp.HasValue
                    ? Math.Min(effectiveMaxSpentAp.Value, taskMaxSpentAp)
                    : taskMaxSpentAp;
            }
        }

        var budgetNode = new JsonObject
        {
            ["schema"] = SchemaName,
            ["allow_premium"] = false,
            ["max_mini_potions"] = budget.MaxMiniPotions,
            ["max_half_potions"] = budget.MaxHalfPotions,
            ["max_full_potions"] = budget.MaxFullPotions
        };
        if (effectiveMaxSpentAp.HasValue)
            budgetNode["max_spent_ap"] = effectiveMaxSpentAp.Value;
        if (effectiveMaxRuns.HasValue)
            budgetNode["max_runs"] = effectiveMaxRuns.Value;

        var patch = new JsonObject
        {
            ["Global.AutoCombat.Budget"] = new JsonObject
            {
                ["action"] = new JsonObject
                {
                    ["param"] = new JsonObject
                    {
                        ["custom_action_param"] = budgetNode
                    }
                }
            }
        };

        StrictOptionCompiler.DeepMerge(root, patch);
        return StrictOptionCompiler.ToCanonicalJson(root);
    }

    private static bool TryReadInt(JsonNode? node, out int value)
    {
        if (node is JsonValue jv && jv.TryGetValue<int>(out value))
            return true;
        value = 0;
        return false;
    }

    private static string SanitizeFileToken(string raw)
    {
        var chars = raw.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        return chars.Length == 0 ? "run" : new string(chars);
    }
}
