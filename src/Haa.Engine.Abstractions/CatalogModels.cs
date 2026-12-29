using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Haa.Engine.Abstractions;

public sealed class OptionValue
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Value { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SelectedCases { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Inputs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, OptionValue>? Children { get; set; }
}

public sealed record CatalogAgentConfig(
    string ChildExec,
    IReadOnlyList<string> ChildArgs,
    string Identifier);

public sealed record CatalogControllerConfig(
    string Name,
    string Description,
    string Type,
    int DisplayShortSide,
    bool DisplayRaw);

public sealed record CatalogResourceConfig(
    string Name,
    string Label,
    string Description,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Controllers);

public sealed record CatalogTaskSpec(
    string Name,
    string Label,
    string Entry,
    string? StableId,
    bool DefaultCheck,
    string Description,
    IReadOnlyList<string> Options);

public sealed record CatalogOptionCase(
    string Name,
    string Label,
    string? StableId,
    string Description,
    IReadOnlyList<string> ChildOptions,
    JsonObject? PipelineOverride);

public sealed record CatalogInputField(
    string Name,
    string Label,
    string Description,
    string Default,
    string PipelineType,
    string? Verify);

public sealed record CatalogShowItem(
    string Name,
    string Label,
    string Description,
    string Path,
    string JsonPath,
    string Mode);

public sealed record CatalogOptionSpec(
    string Name,
    string Type,
    string Label,
    string Description,
    string? DefaultCase,
    IReadOnlyList<string> DefaultCases,
    IReadOnlyList<string> Bindings,
    IReadOnlyList<CatalogOptionCase> Cases,
    IReadOnlyList<CatalogInputField> Inputs,
    IReadOnlyList<CatalogShowItem> Shows,
    JsonObject? PipelineOverride);

public enum TaskCapabilityDiagnosticSeverity
{
    Warning,
    Error
}

public sealed record TaskCapabilityDiagnostic(
    string Code,
    TaskCapabilityDiagnosticSeverity Severity,
    string? TaskEntry,
    string? PropertyName,
    string Message);

public sealed record TaskCapabilitySpec(
    string Entry,
    bool IsStartupPanel = false,
    bool SupportsFormation = false,
    bool SupportsCombatScript = false,
    string? CombatScriptTargetNode = null,
    string? TeamOption = null,
    IReadOnlyList<string>? ReplacedHiddenOptions = null,
    IReadOnlyList<string>? AdvancedOptions = null,
    string? FormationTargetNode = null,
    string? SupportTargetNode = null)
{
    public static readonly TaskCapabilitySpec None = new(Entry: "");
}

public sealed record TaskCapabilityCatalog(
    int SchemaVersion,
    IReadOnlyDictionary<string, TaskCapabilitySpec> Tasks,
    IReadOnlyList<TaskCapabilityDiagnostic> Diagnostics)
{
    public static readonly TaskCapabilityCatalog Empty = new(
        SchemaVersion: 1,
        Tasks: new Dictionary<string, TaskCapabilitySpec>(StringComparer.Ordinal),
        Diagnostics: []);

    public TaskCapabilitySpec GetForEntry(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
            return TaskCapabilitySpec.None;
        return Tasks.TryGetValue(entry, out var spec) ? spec : TaskCapabilitySpec.None;
    }
}

public sealed record CatalogDocument(
    int InterfaceVersion,
    string Name,
    string Version,
    IReadOnlyDictionary<string, string> Languages,
    CatalogAgentConfig? Agent,
    IReadOnlyList<CatalogControllerConfig> Controllers,
    IReadOnlyList<CatalogResourceConfig> Resources,
    IReadOnlyList<CatalogTaskSpec> Tasks,
    IReadOnlyDictionary<string, CatalogOptionSpec> Options,
    string AssetsDirectory,
    string LanguageCode,
    TaskCapabilityCatalog Capabilities)
{
    public TaskCapabilitySpec GetTaskCapabilities(string? entry) => Capabilities.GetForEntry(entry);
}

public sealed record CatalogTaskSummary(
    string Entry,
    string Name,
    string Label,
    string? StableId,
    bool DefaultCheck,
    IReadOnlyList<string> Options,
    TaskCapabilitySpec Capabilities);

public sealed record CatalogOptionCaseSummary(
    string Name,
    string Label,
    string? StableId,
    IReadOnlyList<string> ChildOptions);

public sealed record CatalogInputSummary(
    string Name,
    string Label,
    string Default,
    string PipelineType,
    string? Verify);

public sealed record CatalogOptionSummary(
    string Name,
    string Type,
    string Label,
    string? DefaultCase,
    IReadOnlyList<CatalogOptionCaseSummary> Cases,
    IReadOnlyList<CatalogInputSummary> Inputs,
    IReadOnlyList<string>? DefaultCases = null);

public sealed record CatalogDescribeResult(
    int InterfaceVersion,
    string Name,
    string Version,
    string LanguageCode,
    IReadOnlyList<string> AvailableLanguages,
    IReadOnlyList<CatalogTaskSummary> Tasks,
    IReadOnlyDictionary<string, CatalogOptionSummary> Options,
    IReadOnlyList<TaskCapabilityDiagnostic> Diagnostics);
