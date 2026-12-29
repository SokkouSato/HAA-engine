using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;
using Haa.Engine.Planner;

namespace Haa.Cli;

/// <summary>
/// CLI/MCP facade connecting Haa.Engine.Planner (pure tool) with live state.json,
/// inventory store, and catalog metadata from CliEngineClient.
/// Keeps Haa.Engine core completely decoupled from Haa.Engine.Planner.
/// </summary>
public static class ApPlanFacade
{
    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<ApPlanResult> PlanFromJsonAsync(
        CliEngineClient engine,
        JsonObject arguments,
        CancellationToken ct = default)
    {
        var source = arguments["request"] as JsonObject ?? arguments;
        var parsed = JsonSerializer.Deserialize(
            source.ToJsonString(WireJsonOptions),
            PlannerJsonContext.Default.ApPlanRequest)
            ?? new ApPlanRequest(CurrentAp: 0, MaxAp: 0);

        var hasCurrentAp = HasPropertyIgnoreCase(source, "currentAp");
        var hasMaxAp = HasPropertyIgnoreCase(source, "maxAp");
        var hasObservedAt = HasPropertyIgnoreCase(source, "observedAtUtc");

        return await PlanHydratedAsync(
            engine,
            parsed,
            hasExplicitCurrentAp: hasCurrentAp,
            hasExplicitMaxAp: hasMaxAp,
            hasExplicitObservedAt: hasObservedAt,
            ct: ct).ConfigureAwait(false);
    }

    public static async Task<ApPlanResult> PlanHydratedAsync(
        CliEngineClient engine,
        ApPlanRequest request,
        bool hasExplicitCurrentAp,
        bool hasExplicitMaxAp,
        bool hasExplicitObservedAt,
        CancellationToken ct = default)
    {
        var currentAp = request.CurrentAp;
        var maxAp = request.MaxAp;
        var observedAtUtc = request.ObservedAtUtc;

        // 1. Hydrate missing AP / MaxAP / ObservedAtUtc from live state.json snapshot.
        if (!hasExplicitCurrentAp || !hasExplicitMaxAp)
        {
            var state = await engine.GetStateSnapshotAsync(ct).ConfigureAwait(false);
            var ap = state.AppState.Ap;
            if (ap is not null)
            {
                if (!hasExplicitCurrentAp)
                    currentAp = ap.Value;
                if (!hasExplicitMaxAp && ap.UpperLimit.HasValue)
                    maxAp = ap.UpperLimit.Value;
                if (!hasExplicitObservedAt && !hasExplicitCurrentAp && ap.UpdatedAtUtc.HasValue)
                    observedAtUtc = ap.UpdatedAtUtc.Value;
            }
        }

        // 2. Hydrate optional catalog stages when caller omitted explicit stages.
        var stages = request.Stages;
        if (stages is null || stages.Count == 0)
        {
            stages = await TryDiscoverCatalogStagesAsync(engine, request.LanguageCode ?? "zh_cn", ct).ConfigureAwait(false);
        }

        // 3. Hydrate owned items from haa.inventory.v1 store (explicit request.OwnedItems take precedence).
        InventoryQueryResult? invQuery = null;
        try
        {
            invQuery = await engine.QueryInventoryAsync(
                new InventoryQueryRequest(
                    PlayerSpaceId: request.PlayerSpaceId,
                    IncludeResources: false,
                    IncludeItems: true,
                    IncludeCharacters: false,
                    IncludeArCards: false,
                    Limit: 2000),
                ct).ConfigureAwait(false);
        }
        catch
        {
            // Keep planning functional even if inventory query is unavailable.
        }

        var hydrated = request with
        {
            CurrentAp = currentAp,
            MaxAp = maxAp,
            ObservedAtUtc = observedAtUtc,
            Stages = stages
        };

        var planner = new ApPlannerService();
        return planner.PlanWithInventory(hydrated, invQuery);
    }

    private static async Task<IReadOnlyList<ApStageOption>?> TryDiscoverCatalogStagesAsync(
        CliEngineClient engine,
        string languageCode,
        CancellationToken ct)
    {
        try
        {
            var catalog = await engine.DescribeCatalogAsync(languageCode, ct).ConfigureAwait(false);
            if (!catalog.Options.TryGetValue("choose_stage_AP", out var stageOpt))
                return null;

            var combatTask = catalog.Tasks.FirstOrDefault(t =>
                string.Equals(t.Entry, "Combat.Entry", StringComparison.Ordinal) ||
                t.Options.Contains("choose_stage_AP", StringComparer.Ordinal));
            var taskEntry = combatTask?.Entry;

            var discovered = new List<ApStageOption>();
            foreach (var c in stageOpt.Cases)
            {
                if (c.ChildOptions.Count > 0)
                    continue;

                if (!TryParseApCostLabel(c.Label, out var apCost) || apCost <= 0)
                    continue;

                Dictionary<string, OptionValue>? taskOptions = null;
                if (!string.IsNullOrWhiteSpace(taskEntry))
                {
                    taskOptions = new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                    {
                        ["choose_stage_AP"] = new OptionValue { Value = c.Name }
                    };
                }

                discovered.Add(new ApStageOption(
                    StageId: c.Name,
                    Label: c.Label,
                    ApCost: apCost,
                    Utility: apCost,
                    TaskEntry: taskEntry,
                    TaskOptions: taskOptions));
            }

            return discovered.Count > 0 ? discovered : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasPropertyIgnoreCase(JsonObject obj, string propertyName)
    {
        foreach (var (key, value) in obj)
        {
            if (string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase) && value is not null)
                return true;
        }
        return false;
    }

    private static bool TryParseApCostLabel(ReadOnlySpan<char> label, out int apCost)
    {
        apCost = 0;
        for (var i = 0; i <= label.Length - 2; i++)
        {
            if ((label[i] is 'a' or 'A') && (label[i + 1] is 'p' or 'P'))
            {
                // Pattern 1: AP\s*[:=]?\s*(\d+)
                var j = i + 2;
                while (j < label.Length && char.IsWhiteSpace(label[j])) j++;
                if (j < label.Length && label[j] is ':' or '=')
                {
                    j++;
                    while (j < label.Length && char.IsWhiteSpace(label[j])) j++;
                }
                if (j < label.Length && char.IsAsciiDigit(label[j]))
                {
                    var end = j;
                    while (end < label.Length && char.IsAsciiDigit(label[end])) end++;
                    if (int.TryParse(label[j..end], out apCost))
                        return true;
                }

                // Pattern 2: (\d+)\s*AP
                var k = i - 1;
                while (k >= 0 && char.IsWhiteSpace(label[k])) k--;
                if (k >= 0 && char.IsAsciiDigit(label[k]))
                {
                    var end = k + 1;
                    while (k >= 0 && char.IsAsciiDigit(label[k])) k--;
                    if (int.TryParse(label[(k + 1)..end], out apCost))
                        return true;
                }
            }
        }
        return false;
    }
}
