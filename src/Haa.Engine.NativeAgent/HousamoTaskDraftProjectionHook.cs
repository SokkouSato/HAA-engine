using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;

namespace Haa.Engine.NativeAgent;

/// <summary>
/// Housamo-specific task compilation and budget projection hook wired by the composition root.
/// Keeps Housamo virtual keys (haa_*), required-input checks, and Global.AutoCombat.* pipeline
/// overrides out of the generic Haa.Engine execution kernel.
/// </summary>
public sealed class HousamoTaskDraftProjectionHook : ITaskDraftProjectionHook
{
    public const string CombatFormationEnabledOptionKey = "haa_formation_enabled";
    public const string CombatFormationPresetOptionKey = "haa_formation_preset";
    public const string CombatSupportEnabledOptionKey = "haa_support_enabled";
    public const string CombatSupportPresetOptionKey = "haa_support_preset";
    public const string CombatScriptEnabledOptionKey = "haa_combat_script_enabled";
    public const string CombatScriptOptionKey = "haa_combat_script";

    public static HousamoTaskDraftProjectionHook Instance { get; } = new();

    private HousamoTaskDraftProjectionHook()
    {
    }

    public static bool IsHousamoCatalog(CatalogDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (string.Equals(document.Name, "HAA", StringComparison.OrdinalIgnoreCase))
            return true;
        if (document.Capabilities.Tasks.Count > 0)
            return true;
        return document.Options.ContainsKey("choose_stage_AP") ||
               document.Options.ContainsKey("challenge_goal") ||
               document.Options.ContainsKey("custom_stage_dungeon") ||
               document.Options.ContainsKey("custom_stage_AP") ||
               document.Options.ContainsKey("custom_stage_Activity");
    }

    public bool IsRequiredInputField(CatalogDocument document, string optionName, string fieldName)
    {
        if (!IsHousamoCatalog(document))
            return false;

        return (optionName, fieldName) switch
        {
            ("custom_stage_dungeon", "自定义关卡") => true,
            ("custom_stage_AP", "关卡名称关键词") => true,
            ("custom_stage_Activity", "兑换物种类") => true,
            _ => false
        };
    }

    public void OnCompileTask(
        CatalogDocument document,
        CatalogTaskSpec task,
        TaskCapabilitySpec capability,
        TaskDraft draft,
        IReadOnlyDictionary<string, OptionValue> rootValues,
        HashSet<string> consumedRootKeys,
        JsonObject pipelineOverride,
        SortedDictionary<string, string> resolvedSelections,
        List<CompileIssue> errors,
        List<CompileIssue> warnings)
    {
        if (!IsHousamoCatalog(document))
            return;

        if (capability.SupportsFormation && !string.IsNullOrWhiteSpace(capability.FormationTargetNode))
        {
            ApplyCapabilityOption(
                task.Entry,
                capability.FormationTargetNode,
                CombatFormationEnabledOptionKey,
                CombatFormationPresetOptionKey,
                rootValues,
                consumedRootKeys,
                pipelineOverride,
                resolvedSelections,
                errors,
                transformValue: static v => v);
        }

        if (capability.SupportsFormation && !string.IsNullOrWhiteSpace(capability.SupportTargetNode))
        {
            ApplyCapabilityOption(
                task.Entry,
                capability.SupportTargetNode,
                CombatSupportEnabledOptionKey,
                CombatSupportPresetOptionKey,
                rootValues,
                consumedRootKeys,
                pipelineOverride,
                resolvedSelections,
                errors,
                transformValue: static v => v);
        }

        if (capability.SupportsCombatScript && !string.IsNullOrWhiteSpace(capability.CombatScriptTargetNode))
        {
            ApplyCapabilityOption(
                task.Entry,
                capability.CombatScriptTargetNode,
                CombatScriptEnabledOptionKey,
                CombatScriptOptionKey,
                rootValues,
                consumedRootKeys,
                pipelineOverride,
                resolvedSelections,
                errors,
                transformValue: static v => string.Equals(v, "__official__", StringComparison.Ordinal) ? "" : v);
        }
    }

    public void OnApplyTaskBudget(
        CatalogDocument document,
        TaskDraft taskDraft,
        RunBudget effectiveBudget,
        JsonObject pipelineOverride)
    {
        if (!IsHousamoCatalog(document))
            return;

        ApplyTaskBudgetOverrides(taskDraft, effectiveBudget, pipelineOverride);
        InjectBudgetOverride(pipelineOverride, effectiveBudget);
    }

    private static void ApplyCapabilityOption(
        string taskEntry,
        string targetNode,
        string enabledKey,
        string valueKey,
        IReadOnlyDictionary<string, OptionValue> rootValues,
        HashSet<string> consumedRootKeys,
        JsonObject merged,
        SortedDictionary<string, string> resolved,
        List<CompileIssue> errors,
        Func<string, string> transformValue)
    {
        var hasEnabled = rootValues.TryGetValue(enabledKey, out var enabledOpt);
        var hasVal = rootValues.TryGetValue(valueKey, out var valOpt);
        if (hasEnabled) consumedRootKeys.Add(enabledKey);
        if (hasVal) consumedRootKeys.Add(valueKey);

        var enabled = ParseStrictOptionalBool(taskEntry, enabledKey, enabledOpt, defaultValue: true, errors);
        if (enabled && hasVal && !string.IsNullOrWhiteSpace(valOpt?.Value))
        {
            var rawVal = valOpt.Value.Trim();
            var paramVal = transformValue(rawVal);
            StrictOptionCompiler.DeepMerge(
                merged,
                StrictOptionCompiler.BuildCustomActionParamOverride(targetNode, JsonValue.Create(paramVal)));
            resolved[valueKey] = rawVal;
        }
    }

    private static bool ParseStrictOptionalBool(
        string taskEntry,
        string key,
        OptionValue? opt,
        bool defaultValue,
        List<CompileIssue> errors)
    {
        if (opt is null || string.IsNullOrWhiteSpace(opt.Value))
            return defaultValue;
        var raw = opt.Value.Trim();
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
            return false;

        errors.Add(new CompileIssue(
            Code: "INVALID_OPTION_VALUE",
            Severity: CompileIssueSeverity.Error,
            TaskEntry: taskEntry,
            OptionName: key,
            FieldName: null,
            Message: $"Option '{key}' expects boolean string 'true' or 'false', got '{raw}'."));
        return defaultValue;
    }

    private static void ApplyTaskBudgetOverrides(
        TaskDraft taskDraft,
        RunBudget effectiveBudget,
        JsonObject pipelineOverride)
    {
        if (!taskDraft.MaxRuns.HasValue && !taskDraft.MaxSpentAp.HasValue)
            return;

        if (taskDraft.Options is not null &&
            (taskDraft.Options.ContainsKey("challenge_goal") || taskDraft.Options.ContainsKey("挑战次数")))
        {
            return;
        }

        var hasRuns = taskDraft.MaxRuns.HasValue && effectiveBudget.MaxRuns.HasValue;
        var hasAp = taskDraft.MaxSpentAp.HasValue && effectiveBudget.MaxSpentAp.HasValue;

        if (hasRuns)
        {
            var runLimit = effectiveBudget.MaxRuns!.Value;
            SetCustomActionParam(pipelineOverride, "Global.AutoCombat.Count", JsonValue.Create(runLimit));

            var drinkParam = new JsonObject
            {
                ["challenge_goal_mode"] = "challenge_count",
                ["challenge_goal_value"] = runLimit
            };
            if (hasAp)
            {
                drinkParam["target_ap"] = effectiveBudget.MaxSpentAp!.Value;
            }

            SetCustomActionParam(pipelineOverride, "Global.AutoCombat.PreDrink", drinkParam);
            SetCustomActionParam(pipelineOverride, "Global.AutoCombat.Drink1", drinkParam.DeepClone());
        }
        else if (hasAp)
        {
            var apLimit = effectiveBudget.MaxSpentAp!.Value;
            var drinkParam = new JsonObject
            {
                ["challenge_goal_mode"] = "consume_ap",
                ["challenge_goal_value"] = apLimit,
                ["target_ap"] = apLimit
            };
            SetCustomActionParam(pipelineOverride, "Global.AutoCombat.PreDrink", drinkParam);
            SetCustomActionParam(pipelineOverride, "Global.AutoCombat.Drink1", drinkParam.DeepClone());
        }
    }

    private static void SetCustomActionParam(JsonObject pipelineOverride, string nodeName, JsonNode paramValue)
    {
        if (pipelineOverride[nodeName] is not JsonObject nodeObj)
            return;
        var actionObj = nodeObj["action"] as JsonObject ?? new JsonObject();
        nodeObj["action"] = actionObj;
        var paramObj = actionObj["param"] as JsonObject ?? new JsonObject();
        actionObj["param"] = paramObj;
        paramObj["custom_action_param"] = paramValue;
    }

    private static void InjectBudgetOverride(JsonObject pipelineOverride, RunBudget budget)
    {
        var budgetNode = new JsonObject
        {
            ["schema"] = "budget.v1",
            ["allow_premium"] = false,
            ["max_mini_potions"] = budget.MaxMiniPotions,
            ["max_half_potions"] = budget.MaxHalfPotions,
            ["max_full_potions"] = budget.MaxFullPotions
        };
        if (budget.MaxSpentAp.HasValue)
            budgetNode["max_spent_ap"] = budget.MaxSpentAp.Value;
        if (budget.MaxRuns.HasValue)
            budgetNode["max_runs"] = budget.MaxRuns.Value;

        var patch = StrictOptionCompiler.BuildCustomActionParamOverride("Global.AutoCombat.Budget", budgetNode);
        StrictOptionCompiler.DeepMerge(pipelineOverride, patch);
    }
}
