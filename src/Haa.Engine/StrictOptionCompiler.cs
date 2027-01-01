using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

public sealed record StrictCompileResult(
    bool Ok,
    CatalogTaskSpec? Task,
    JsonObject PipelineOverride,
    IReadOnlyDictionary<string, string> ResolvedSelections,
    IReadOnlyList<CompileIssue> Errors,
    IReadOnlyList<CompileIssue> Warnings);

/// <summary>
/// Strict zero-drift compiler for task options against CatalogDocument.
/// Rejects unknown tasks, unknown option keys, unknown option case values,
/// invalid input fields, and unconsumed/misplaced keys.
/// </summary>
public static class StrictOptionCompiler
{
    public const string CombatFormationEnabledOptionKey = "haa_formation_enabled";
    public const string CombatFormationPresetOptionKey = "haa_formation_preset";
    public const string CombatSupportEnabledOptionKey = "haa_support_enabled";
    public const string CombatSupportPresetOptionKey = "haa_support_preset";
    public const string CombatScriptEnabledOptionKey = "haa_combat_script_enabled";
    public const string CombatScriptOptionKey = "haa_combat_script";

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string ToCanonicalJson(JsonNode node)
        => SortJsonNode(node).ToJsonString(CanonicalJsonOptions);

    public static StrictCompileResult CompileTask(CatalogDocument document, TaskDraft draft)
    {
        var merged = new JsonObject();
        var errors = new List<CompileIssue>();
        var warnings = new List<CompileIssue>();
        var resolved = new SortedDictionary<string, string>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(draft.TaskEntry))
        {
            errors.Add(new CompileIssue(
                Code: "UNKNOWN_TASK_ENTRY",
                Severity: CompileIssueSeverity.Error,
                TaskEntry: draft.TaskEntry,
                OptionName: null,
                FieldName: null,
                Message: "Task entry must not be empty."));
            return new StrictCompileResult(false, null, merged, resolved, errors, warnings);
        }

        var task = FindTaskSpec(document, draft.TaskEntry);
        if (task is null)
        {
            errors.Add(new CompileIssue(
                Code: "UNKNOWN_TASK_ENTRY",
                Severity: CompileIssueSeverity.Error,
                TaskEntry: draft.TaskEntry,
                OptionName: null,
                FieldName: null,
                Message: $"Unknown task entry '{draft.TaskEntry}' in catalog '{document.Name}' ({document.Version})."));
            return new StrictCompileResult(false, null, merged, resolved, errors, warnings);
        }

        var capability = document.GetTaskCapabilities(task.Entry);
        var replacedHidden = new HashSet<string>(
            capability.ReplacedHiddenOptions ?? [],
            StringComparer.Ordinal);

        var rootValues = draft.Options ?? new Dictionary<string, OptionValue>(StringComparer.Ordinal);
        var consumedRootKeys = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);

        // Reject caller explicitly supplying replaced-hidden legacy keys.
        foreach (var key in rootValues.Keys)
        {
            if (replacedHidden.Contains(key))
            {
                consumedRootKeys.Add(key);
                errors.Add(new CompileIssue(
                    Code: "REPLACED_HIDDEN_OPTION",
                    Severity: CompileIssueSeverity.Error,
                    TaskEntry: task.Entry,
                    OptionName: key,
                    FieldName: null,
                    Message: $"Option '{key}' is a replaced hidden legacy option on task '{task.Entry}' and cannot be supplied directly."));
            }
        }

        foreach (var optName in task.Options)
        {
            CompileOption(
                document,
                task,
                optName,
                rootValues,
                isRootScope: true,
                consumedRootKeys,
                merged,
                resolved,
                errors,
                warnings,
                visited,
                replacedHidden);
        }

        // Handle capability-declared virtual options only when declared by task_capabilities.json.
        CompileCapabilityOptions(task, capability, rootValues, consumedRootKeys, merged, resolved, errors);

        // Verify ZERO unconsumed or unknown top-level keys remain!
        // This explicitly catches misplaced keys such as top-level `challenge_goal_value=50`.
        foreach (var key in rootValues.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (consumedRootKeys.Contains(key))
                continue;

            if (document.Options.ContainsKey(key))
            {
                if (IsOptionDeclaredInTaskTree(document, task, key))
                {
                    warnings.Add(new CompileIssue(
                        Code: "INACTIVE_BRANCH_OPTION",
                        Severity: CompileIssueSeverity.Warning,
                        TaskEntry: task.Entry,
                        OptionName: key,
                        FieldName: null,
                        Message: $"Option '{key}' is declared in the task's option tree but not reachable in the active option branch for task '{task.Entry}'; stale value is ignored."));
                }
                else
                {
                    errors.Add(new CompileIssue(
                        Code: "UNCONSUMED_OPTION_KEY",
                        Severity: CompileIssueSeverity.Error,
                        TaskEntry: task.Entry,
                        OptionName: key,
                        FieldName: null,
                        Message: $"Option '{key}' is not reachable in the active option branch for task '{task.Entry}'."));
                }
            }
            else
            {
                var ownerHint = FindInputFieldOwnerOption(document, key);
                var hintText = ownerHint is not null
                    ? $" It is an input field inside option '{ownerHint}', not a top-level option key."
                    : "";
                errors.Add(new CompileIssue(
                    Code: ownerHint is not null ? "UNCONSUMED_OPTION_KEY" : "UNKNOWN_OPTION_KEY",
                    Severity: CompileIssueSeverity.Error,
                    TaskEntry: task.Entry,
                    OptionName: key,
                    FieldName: ownerHint is not null ? key : null,
                    Message: $"Key '{key}' was not consumed by task '{task.Entry}'.{hintText}"));
            }
        }

        return new StrictCompileResult(errors.Count == 0, task, merged, resolved, errors, warnings);
    }

    private static bool IsOptionDeclaredInTaskTree(CatalogDocument document, CatalogTaskSpec task, string key)
    {
        // Walk the FULL option tree of the task (all cases, regardless of the
        // currently selected branch) to decide whether a key belongs to this
        // task at all. Stale values from inactive branches are tolerated as
        // warnings; only keys outside the tree remain hard errors.
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(task.Options);
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!visited.Add(name))
                continue;
            if (string.Equals(name, key, StringComparison.Ordinal))
                return true;
            if (!document.Options.TryGetValue(name, out var opt))
                continue;
            foreach (var c in opt.Cases)
            {
                foreach (var child in c.ChildOptions)
                    queue.Enqueue(child);
            }
        }
        return false;
    }

    private static void CompileCapabilityOptions(
        CatalogTaskSpec task,
        TaskCapabilitySpec capability,
        IReadOnlyDictionary<string, OptionValue> rootValues,
        HashSet<string> consumedRootKeys,
        JsonObject merged,
        SortedDictionary<string, string> resolved,
        List<CompileIssue> errors)
    {
        if (capability.SupportsFormation && !string.IsNullOrWhiteSpace(capability.FormationTargetNode))
        {
            var hasEnabled = rootValues.TryGetValue(CombatFormationEnabledOptionKey, out var enabledOpt);
            var hasPreset = rootValues.TryGetValue(CombatFormationPresetOptionKey, out var presetOpt);
            if (hasEnabled) consumedRootKeys.Add(CombatFormationEnabledOptionKey);
            if (hasPreset) consumedRootKeys.Add(CombatFormationPresetOptionKey);

            var enabled = ParseStrictOptionalBool(task.Entry, CombatFormationEnabledOptionKey, enabledOpt, defaultValue: true, errors);
            if (enabled && hasPreset && !string.IsNullOrWhiteSpace(presetOpt?.Value))
            {
                var val = presetOpt.Value.Trim();
                DeepMerge(merged, BuildCustomActionParamOverride(capability.FormationTargetNode, val));
                resolved[CombatFormationPresetOptionKey] = val;
            }
        }

        if (capability.SupportsFormation && !string.IsNullOrWhiteSpace(capability.SupportTargetNode))
        {
            var hasEnabled = rootValues.TryGetValue(CombatSupportEnabledOptionKey, out var enabledOpt);
            var hasPreset = rootValues.TryGetValue(CombatSupportPresetOptionKey, out var presetOpt);
            if (hasEnabled) consumedRootKeys.Add(CombatSupportEnabledOptionKey);
            if (hasPreset) consumedRootKeys.Add(CombatSupportPresetOptionKey);

            var enabled = ParseStrictOptionalBool(task.Entry, CombatSupportEnabledOptionKey, enabledOpt, defaultValue: true, errors);
            if (enabled && hasPreset && !string.IsNullOrWhiteSpace(presetOpt?.Value))
            {
                var val = presetOpt.Value.Trim();
                DeepMerge(merged, BuildCustomActionParamOverride(capability.SupportTargetNode, val));
                resolved[CombatSupportPresetOptionKey] = val;
            }
        }

        if (capability.SupportsCombatScript && !string.IsNullOrWhiteSpace(capability.CombatScriptTargetNode))
        {
            var hasEnabled = rootValues.TryGetValue(CombatScriptEnabledOptionKey, out var enabledOpt);
            var hasScript = rootValues.TryGetValue(CombatScriptOptionKey, out var scriptOpt);
            if (hasEnabled) consumedRootKeys.Add(CombatScriptEnabledOptionKey);
            if (hasScript) consumedRootKeys.Add(CombatScriptOptionKey);

            var enabled = ParseStrictOptionalBool(task.Entry, CombatScriptEnabledOptionKey, enabledOpt, defaultValue: true, errors);
            if (enabled && hasScript && !string.IsNullOrWhiteSpace(scriptOpt?.Value))
            {
                var val = scriptOpt.Value.Trim();
                var paramVal = string.Equals(val, "__official__", StringComparison.Ordinal) ? "" : val;
                DeepMerge(merged, BuildCustomActionParamOverride(capability.CombatScriptTargetNode, paramVal));
                resolved[CombatScriptOptionKey] = val;
            }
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

    private static void CompileOption(
        CatalogDocument document,
        CatalogTaskSpec task,
        string optName,
        IReadOnlyDictionary<string, OptionValue> scope,
        bool isRootScope,
        HashSet<string> consumedRootKeys,
        JsonObject target,
        SortedDictionary<string, string> resolved,
        List<CompileIssue> errors,
        List<CompileIssue> warnings,
        HashSet<string> visited,
        HashSet<string> replacedHidden)
    {
        if (replacedHidden.Contains(optName) || !visited.Add(optName))
            return;

        if (!document.Options.TryGetValue(optName, out var opt))
        {
            errors.Add(new CompileIssue(
                Code: "CATALOG_MISSING_OPTION",
                Severity: CompileIssueSeverity.Error,
                TaskEntry: task.Entry,
                OptionName: optName,
                FieldName: null,
                Message: $"Catalog task '{task.Entry}' references undeclared option '{optName}'."));
            return;
        }

        var hasSaved = scope.TryGetValue(optName, out var saved) && saved is not null;
        if (hasSaved && isRootScope)
            consumedRootKeys.Add(optName);

        var consumedChildKeys = new HashSet<string>(StringComparer.Ordinal);
        var childScope = MergeChildScope(scope, saved?.Children);

        switch (opt.Type)
        {
            case "select":
            case "switch":
                {
                    if (hasSaved && saved!.Inputs is { Count: > 0 })
                    {
                        errors.Add(new CompileIssue(
                            Code: "OPTION_VALUE_SHAPE_MISMATCH",
                            Severity: CompileIssueSeverity.Error,
                            TaskEntry: task.Entry,
                            OptionName: optName,
                            FieldName: null,
                            Message: $"Option '{optName}' is type '{opt.Type}' and does not accept direct 'inputs'."));
                    }

                    CatalogOptionCase? selectedCase = null;
                    if (hasSaved && !string.IsNullOrWhiteSpace(saved!.Value))
                    {
                        var requested = saved.Value!.Trim();
                        selectedCase = FindCase(opt, requested);
                        if (selectedCase is null)
                        {
                            errors.Add(new CompileIssue(
                                Code: "UNKNOWN_OPTION_CASE",
                                Severity: CompileIssueSeverity.Error,
                                TaskEntry: task.Entry,
                                OptionName: optName,
                                FieldName: null,
                                Message: $"Unknown case value '{requested}' for option '{optName}' on task '{task.Entry}'."));
                            return;
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(opt.DefaultCase))
                    {
                        selectedCase = FindCase(opt, opt.DefaultCase);
                        if (selectedCase is not null)
                        {
                            warnings.Add(new CompileIssue(
                                Code: "DEFAULT_CASE_APPLIED",
                                Severity: CompileIssueSeverity.Warning,
                                TaskEntry: task.Entry,
                                OptionName: optName,
                                FieldName: null,
                                Message: $"Option '{optName}' was omitted; applied catalog default case '{selectedCase.Name}'."));
                        }
                    }
                    else
                    {
                        errors.Add(new CompileIssue(
                            Code: "MISSING_REQUIRED_OPTION",
                            Severity: CompileIssueSeverity.Error,
                            TaskEntry: task.Entry,
                            OptionName: optName,
                            FieldName: null,
                            Message: $"Required option '{optName}' has no default_case and must be explicitly specified."));
                        return;
                    }

                    if (selectedCase is null)
                        return;

                    resolved[optName] = selectedCase.Name;
                    if (selectedCase.PipelineOverride is not null)
                        DeepMerge(target, selectedCase.PipelineOverride);

                    foreach (var child in selectedCase.ChildOptions)
                    {
                        if (saved?.Children is not null && saved.Children.ContainsKey(child))
                            consumedChildKeys.Add(child);
                        else if (scope.ContainsKey(child))
                            consumedRootKeys.Add(child);

                        CompileOption(
                            document,
                            task,
                            child,
                            childScope,
                            isRootScope: false,
                            consumedRootKeys,
                            target,
                            resolved,
                            errors,
                            warnings,
                            visited,
                            replacedHidden);
                    }
                    break;
                }

            case "checkbox":
                {
                    IReadOnlyList<string> requestedCases;
                    if (hasSaved && saved!.SelectedCases is not null)
                    {
                        requestedCases = saved.SelectedCases;
                    }
                    else
                    {
                        requestedCases = opt.DefaultCases;
                        if (opt.DefaultCases.Count > 0)
                        {
                            warnings.Add(new CompileIssue(
                                Code: "DEFAULT_CASE_APPLIED",
                                Severity: CompileIssueSeverity.Warning,
                                TaskEntry: task.Entry,
                                OptionName: optName,
                                FieldName: null,
                                Message: $"Checkbox option '{optName}' was omitted; applied catalog default cases."));
                        }
                    }

                    var matchedCases = new List<CatalogOptionCase>();
                    foreach (var req in requestedCases)
                    {
                        var found = FindCase(opt, req);
                        if (found is null)
                        {
                            errors.Add(new CompileIssue(
                                Code: "UNKNOWN_OPTION_CASE",
                                Severity: CompileIssueSeverity.Error,
                                TaskEntry: task.Entry,
                                OptionName: optName,
                                FieldName: null,
                                Message: $"Unknown checkbox case '{req}' for option '{optName}'."));
                            continue;
                        }
                        matchedCases.Add(found);
                    }

                    resolved[optName] = string.Join(",", matchedCases.Select(c => c.Name));
                    foreach (var c in matchedCases)
                    {
                        if (c.PipelineOverride is not null)
                            DeepMerge(target, c.PipelineOverride);

                        foreach (var child in c.ChildOptions)
                        {
                            if (saved?.Children is not null && saved.Children.ContainsKey(child))
                                consumedChildKeys.Add(child);
                            else if (scope.ContainsKey(child))
                                consumedRootKeys.Add(child);

                            CompileOption(
                                document,
                                task,
                                child,
                                childScope,
                                isRootScope: false,
                                consumedRootKeys,
                                target,
                                resolved,
                                errors,
                                warnings,
                                visited,
                                replacedHidden);
                        }
                    }
                    break;
                }

            case "input":
                {
                    if (hasSaved && !string.IsNullOrWhiteSpace(saved!.Value))
                    {
                        errors.Add(new CompileIssue(
                            Code: "OPTION_VALUE_SHAPE_MISMATCH",
                            Severity: CompileIssueSeverity.Error,
                            TaskEntry: task.Entry,
                            OptionName: optName,
                            FieldName: null,
                            Message: $"Option '{optName}' is type 'input' and requires 'inputs' dictionary rather than scalar 'value'."));
                    }

                    var knownFieldNames = new HashSet<string>(opt.Inputs.Select(i => i.Name), StringComparer.Ordinal);
                    if (saved?.Inputs is not null)
                    {
                        foreach (var providedKey in saved.Inputs.Keys.OrderBy(k => k, StringComparer.Ordinal))
                        {
                            if (!knownFieldNames.Contains(providedKey))
                            {
                                errors.Add(new CompileIssue(
                                    Code: "UNKNOWN_INPUT_FIELD",
                                    Severity: CompileIssueSeverity.Error,
                                    TaskEntry: task.Entry,
                                    OptionName: optName,
                                    FieldName: providedKey,
                                    Message: $"Unknown input field '{providedKey}' on option '{optName}'."));
                            }
                        }
                    }

                    var values = new Dictionary<string, (string Raw, string PipelineType)>(StringComparer.Ordinal);
                    foreach (var field in opt.Inputs)
                    {
                        string raw;
                        if (saved?.Inputs is not null && saved.Inputs.TryGetValue(field.Name, out var userVal))
                        {
                            raw = userVal ?? "";
                        }
                        else
                        {
                            raw = field.Default;
                            if (!string.IsNullOrEmpty(raw))
                            {
                                warnings.Add(new CompileIssue(
                                    Code: "DEFAULT_INPUT_APPLIED",
                                    Severity: CompileIssueSeverity.Warning,
                                    TaskEntry: task.Entry,
                                    OptionName: optName,
                                    FieldName: field.Name,
                                    Message: $"Input field '{optName}.{field.Name}' was omitted; applied catalog default '{raw}'."));
                            }
                        }

                        if (string.IsNullOrWhiteSpace(raw) && IsRequiredInputField(optName, field.Name))
                        {
                            errors.Add(new CompileIssue(
                                Code: "MISSING_REQUIRED_INPUT",
                                Severity: CompileIssueSeverity.Error,
                                TaskEntry: task.Entry,
                                OptionName: optName,
                                FieldName: field.Name,
                                Message: $"Required input field '{optName}.{field.Name}' must not be empty."));
                        }
                        else if (!IsInputValueValid(field, raw))
                        {
                            errors.Add(new CompileIssue(
                                Code: "INVALID_INPUT_VALUE",
                                Severity: CompileIssueSeverity.Error,
                                TaskEntry: task.Entry,
                                OptionName: optName,
                                FieldName: field.Name,
                                Message: $"Input field '{optName}.{field.Name}' failed validation regex '{field.Verify}' for value '{raw}'."));
                        }

                        values[field.Name] = (raw, field.PipelineType);
                        resolved[$"{optName}.{field.Name}"] = raw;
                    }

                    if (opt.PipelineOverride is not null)
                    {
                        var substituted = SubstitutePlaceholders(opt.PipelineOverride, values) as JsonObject;
                        if (substituted is not null)
                            DeepMerge(target, substituted);
                    }
                    break;
                }

            case "show":
                // Display-only option; emits no pipeline override.
                break;

            default:
                errors.Add(new CompileIssue(
                    Code: "UNSUPPORTED_OPTION_TYPE",
                    Severity: CompileIssueSeverity.Error,
                    TaskEntry: task.Entry,
                    OptionName: optName,
                    FieldName: null,
                    Message: $"Unsupported option type '{opt.Type}' on option '{optName}'."));
                break;
        }

        // Check for unconsumed nested children inside `saved.Children`.
        if (saved?.Children is not null)
        {
            foreach (var childKey in saved.Children.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (!consumedChildKeys.Contains(childKey))
                {
                    errors.Add(new CompileIssue(
                        Code: "UNCONSUMED_OPTION_KEY",
                        Severity: CompileIssueSeverity.Error,
                        TaskEntry: task.Entry,
                        OptionName: childKey,
                        FieldName: null,
                        Message: $"Nested child option '{childKey}' under '{optName}' was not consumed by the active branch."));
                }
            }
        }
    }

    private static CatalogTaskSpec? FindTaskSpec(CatalogDocument document, string key)
        => document.Tasks.FirstOrDefault(t => string.Equals(t.Entry, key, StringComparison.Ordinal))
           ?? document.Tasks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.StableId) && string.Equals(t.StableId, key, StringComparison.Ordinal))
           ?? document.Tasks.FirstOrDefault(t => string.Equals(t.Name, key, StringComparison.Ordinal));

    private static CatalogOptionCase? FindCase(CatalogOptionSpec opt, string value)
        => opt.Cases.FirstOrDefault(c => string.Equals(c.Name, value, StringComparison.Ordinal))
           ?? opt.Cases.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.StableId) && string.Equals(c.StableId, value, StringComparison.Ordinal));

    private static string? FindInputFieldOwnerOption(CatalogDocument document, string key)
    {
        foreach (var (optName, opt) in document.Options)
        {
            if (opt.Inputs.Any(i => string.Equals(i.Name, key, StringComparison.Ordinal)))
                return optName;
        }
        return null;
    }

    private static bool IsRequiredInputField(string optName, string fieldName) => (optName, fieldName) switch
    {
        ("custom_stage_dungeon", "自定义关卡") => true,
        ("custom_stage_AP", "关卡名称关键词") => true,
        ("custom_stage_Activity", "兑换物种类") => true,
        _ => false
    };

    private static bool IsInputValueValid(CatalogInputField field, string? value)
    {
        var raw = value ?? "";
        if (string.IsNullOrEmpty(field.Verify))
            return true;
        if (string.IsNullOrEmpty(raw) && string.IsNullOrEmpty(field.Default))
            return true;
        return field.Verify switch
        {
            ".+" => raw.Length > 0,
            @".+\.json$" => raw.Length > 5 && raw.EndsWith(".json", StringComparison.Ordinal),
            @"^(0|[1-9]\d*)$" => IsNonNegativeCanonicalInt(raw),
            @"^[1-9]\d*$" => IsPositiveCanonicalInt(raw),
            @"^([1-9]|1[0-5])$" => IsOneToFifteen(raw),
            @"^(?!\d+$).+$" => raw.Length > 0 && !IsAllAsciiDigits(raw),
            _ => SafeVerifyRegex(raw, field.Verify)
        };
    }

    private static bool SafeVerifyRegex(string raw, string pattern)
    {
        try
        {
            return Regex.IsMatch(raw, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(200));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> s)
    {
        foreach (var ch in s)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }
        return true;
    }

    private static bool IsNonNegativeCanonicalInt(ReadOnlySpan<char> s)
        => s.Length == 1 && char.IsAsciiDigit(s[0]) ||
           s.Length > 1 && s[0] is >= '1' and <= '9' && IsAllAsciiDigits(s[1..]);

    private static bool IsPositiveCanonicalInt(ReadOnlySpan<char> s)
        => s.Length >= 1 && s[0] is >= '1' and <= '9' && IsAllAsciiDigits(s[1..]);

    private static bool IsOneToFifteen(ReadOnlySpan<char> s)
        => (s.Length == 1 && s[0] is >= '1' and <= '9') ||
           (s.Length == 2 && s[0] == '1' && s[1] is >= '0' and <= '5');

    private static JsonObject BuildCustomActionParamOverride(string targetNode, string paramVal) => new()
    {
        [targetNode] = new JsonObject
        {
            ["action"] = new JsonObject
            {
                ["param"] = new JsonObject
                {
                    ["custom_action_param"] = paramVal
                }
            }
        }
    };

    private static IReadOnlyDictionary<string, OptionValue> MergeChildScope(
        IReadOnlyDictionary<string, OptionValue> parentScope,
        Dictionary<string, OptionValue>? children)
    {
        if (children is null || children.Count == 0)
            return parentScope;

        var merged = new Dictionary<string, OptionValue>(parentScope, StringComparer.Ordinal);
        foreach (var (k, v) in children)
            merged[k] = v;
        return merged;
    }

    private static JsonNode? SubstitutePlaceholders(
        JsonNode? node,
        IReadOnlyDictionary<string, (string Raw, string PipelineType)> values)
    {
        if (node is null) return null;

        if (node is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var (k, v) in obj)
                copy[k] = SubstitutePlaceholders(v, values);
            return copy;
        }

        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
                copy.Add(SubstitutePlaceholders(item, values));
            return copy;
        }

        if (node is JsonValue val && val.TryGetValue<string>(out var str))
        {
            if (str.Length > 2 && str[0] == '{' && str[^1] == '}' && str.IndexOf('{', 1) < 0)
            {
                var key = str[1..^1];
                if (values.TryGetValue(key, out var entry))
                {
                    return entry.PipelineType switch
                    {
                        "int" when int.TryParse(entry.Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv)
                            => JsonValue.Create(iv),
                        "bool" when bool.TryParse(entry.Raw, out var bv)
                            => JsonValue.Create(bv),
                        _ => JsonValue.Create(entry.Raw)
                    };
                }
            }

            var replaced = str;
            foreach (var (key, entry) in values)
            {
                var token = "{" + key + "}";
                if (replaced.Contains(token, StringComparison.Ordinal))
                    replaced = replaced.Replace(token, entry.Raw, StringComparison.Ordinal);
            }
            return JsonValue.Create(replaced);
        }

        return node.DeepClone();
    }

    public static void DeepMerge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is JsonObject patchObj && target[key] is JsonObject targetObj)
            {
                DeepMerge(targetObj, patchObj);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }

    private static JsonNode SortJsonNode(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            var sorted = new JsonObject();
            foreach (var key in obj.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal))
            {
                var child = obj[key];
                sorted[key] = child is null ? null : SortJsonNode(child);
            }
            return sorted;
        }

        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
                copy.Add(item is null ? null : SortJsonNode(item));
            return copy;
        }

        return node.DeepClone();
    }
}
