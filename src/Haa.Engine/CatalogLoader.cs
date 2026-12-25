using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Loads assets/interface.json (ProjectInterface V2), localized i18n JSON maps,
/// and data/task_capabilities.json without any hard-coded C# stage tables.
/// </summary>
public sealed class CatalogLoader
{
    public const int SupportedCapabilitySchemaVersion = 1;
    public static readonly string TaskCapabilitiesRelativePath = Path.Combine("data", "task_capabilities.json");

    private readonly ConcurrentDictionary<string, CatalogDocument> _cache = new(StringComparer.OrdinalIgnoreCase);

    public CatalogDocument Load(string assetsDirectory, string languageCode = "zh_cn", bool bypassCache = false)
    {
        var fullAssets = Path.GetFullPath(assetsDirectory);
        var lang = string.IsNullOrWhiteSpace(languageCode) ? "zh_cn" : languageCode.Trim().ToLowerInvariant();
        var cacheKey = $"{fullAssets}|{lang}";

        if (!bypassCache && _cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var interfacePath = Path.Combine(fullAssets, "interface.json");
        if (!File.Exists(interfacePath))
            throw new FileNotFoundException($"interface.json not found under '{fullAssets}'.", interfacePath);

        var root = JsonNode.Parse(File.ReadAllText(interfacePath))?.AsObject()
            ?? throw new InvalidDataException($"Invalid JSON object in '{interfacePath}'.");

        var languages = ParseStringDictionary(root["languages"] as JsonObject);
        var i18n = LoadLocalizationMap(fullAssets, languages, lang);

        string Tr(string? raw, string fallback = "")
        {
            if (string.IsNullOrEmpty(raw))
                return fallback;
            if (raw.StartsWith('$'))
            {
                var key = raw[1..];
                if (i18n.TryGetValue(key, out var translated))
                    return translated;
            }
            return raw;
        }

        CatalogAgentConfig? agent = null;
        if (root["agent"] is JsonObject agentNode)
        {
            agent = new CatalogAgentConfig(
                ChildExec: agentNode["child_exec"]?.GetValue<string>() ?? "python",
                ChildArgs: ParseStringArray(agentNode["child_args"] as JsonArray),
                Identifier: agentNode["identifier"]?.GetValue<string>() ?? "HAA");
        }

        var controllers = new List<CatalogControllerConfig>();
        if (root["controller"] is JsonArray ctrlArr)
        {
            foreach (var item in ctrlArr.OfType<JsonObject>())
            {
                controllers.Add(new CatalogControllerConfig(
                    Name: item["name"]?.GetValue<string>() ?? "Android",
                    Description: Tr(item["description"]?.GetValue<string>()),
                    Type: item["type"]?.GetValue<string>() ?? "Adb",
                    DisplayShortSide: item["display_short_side"]?.GetValue<int>() ?? 720,
                    DisplayRaw: item["display_raw"]?.GetValue<bool>() ?? false));
            }
        }

        var resources = new List<CatalogResourceConfig>();
        if (root["resource"] is JsonArray resArr)
        {
            foreach (var item in resArr.OfType<JsonObject>())
            {
                var name = item["name"]?.GetValue<string>() ?? "";
                resources.Add(new CatalogResourceConfig(
                    Name: name,
                    Label: Tr(item["label"]?.GetValue<string>(), name),
                    Description: Tr(item["description"]?.GetValue<string>()),
                    Paths: ParseStringArray(item["path"] as JsonArray),
                    Controllers: ParseStringArray(item["controller"] as JsonArray)));
            }
        }

        var tasks = new List<CatalogTaskSpec>();
        if (root["task"] is JsonArray taskArr)
        {
            foreach (var item in taskArr.OfType<JsonObject>())
            {
                var name = item["name"]?.GetValue<string>() ?? "";
                tasks.Add(new CatalogTaskSpec(
                    Name: name,
                    Label: Tr(item["label"]?.GetValue<string>(), name),
                    Entry: item["entry"]?.GetValue<string>() ?? "",
                    StableId: ReadOptionalNonEmptyString(item["stable_id"]),
                    DefaultCheck: item["default_check"]?.GetValue<bool>() ?? false,
                    Description: Tr(item["description"]?.GetValue<string>()),
                    Options: ParseStringArray(item["option"] as JsonArray)));
            }
        }

        var options = new Dictionary<string, CatalogOptionSpec>(StringComparer.Ordinal);
        if (root["option"] is JsonObject optObj)
        {
            foreach (var (optName, optNode) in optObj)
            {
                if (optNode is not JsonObject obj)
                    continue;

                var type = (obj["type"]?.GetValue<string>() ?? "select").Trim().ToLowerInvariant();
                var label = Tr(obj["label"]?.GetValue<string>(), optName);
                var desc = Tr(obj["description"]?.GetValue<string>());

                string? defaultCase = null;
                var defaultCases = new List<string>();
                if (obj["default_case"] is JsonValue dv && dv.TryGetValue<string>(out var dcStr))
                {
                    defaultCase = dcStr;
                    defaultCases.Add(dcStr);
                }
                else if (obj["default_case"] is JsonArray dcArr)
                {
                    defaultCases.AddRange(ParseStringArray(dcArr));
                    defaultCase = defaultCases.FirstOrDefault();
                }

                var cases = new List<CatalogOptionCase>();
                if (obj["cases"] is JsonArray caseArr)
                {
                    foreach (var c in caseArr.OfType<JsonObject>())
                    {
                        var cName = c["name"]?.GetValue<string>() ?? "";
                        cases.Add(new CatalogOptionCase(
                            Name: cName,
                            Label: Tr(c["label"]?.GetValue<string>(), cName),
                            StableId: ReadOptionalNonEmptyString(c["stable_id"]),
                            Description: Tr(c["description"]?.GetValue<string>()),
                            ChildOptions: ParseStringArray(c["option"] as JsonArray),
                            PipelineOverride: c["pipeline_override"]?.AsObject()?.DeepClone() as JsonObject));
                    }
                }

                var inputs = new List<CatalogInputField>();
                if (obj["inputs"] is JsonArray inArr)
                {
                    foreach (var inp in inArr.OfType<JsonObject>())
                    {
                        var iName = inp["name"]?.GetValue<string>() ?? "";
                        inputs.Add(new CatalogInputField(
                            Name: iName,
                            Label: Tr(inp["label"]?.GetValue<string>(), iName),
                            Description: Tr(inp["description"]?.GetValue<string>()),
                            Default: inp["default"]?.ToString() ?? "",
                            PipelineType: (inp["pipeline_type"]?.GetValue<string>() ?? "string").Trim().ToLowerInvariant(),
                            Verify: inp["verify"]?.GetValue<string>()));
                    }
                }

                var shows = new List<CatalogShowItem>();
                if (obj["shows"] is JsonArray showArr)
                {
                    foreach (var sh in showArr.OfType<JsonObject>())
                    {
                        var sName = sh["name"]?.GetValue<string>() ?? "";
                        shows.Add(new CatalogShowItem(
                            Name: sName,
                            Label: Tr(sh["label"]?.GetValue<string>(), sName),
                            Description: Tr(sh["description"]?.GetValue<string>()),
                            Path: Tr(sh["path"]?.GetValue<string>()),
                            JsonPath: sh["json_path"]?.GetValue<string>() ?? "",
                            Mode: sh["mode"]?.GetValue<string>() ?? "auto"));
                    }
                }

                options[optName] = new CatalogOptionSpec(
                    Name: optName,
                    Type: type,
                    Label: label,
                    Description: desc,
                    DefaultCase: defaultCase,
                    DefaultCases: defaultCases,
                    Bindings: ParseStringArray(obj["binding"] as JsonArray),
                    Cases: cases,
                    Inputs: inputs,
                    Shows: shows,
                    PipelineOverride: obj["pipeline_override"]?.AsObject()?.DeepClone() as JsonObject);
            }
        }

        var capabilities = LoadTaskCapabilities(fullAssets, tasks, options);

        var doc = new CatalogDocument(
            InterfaceVersion: root["interface_version"]?.GetValue<int>() ?? 2,
            Name: root["name"]?.GetValue<string>() ?? "HAA",
            Version: root["version"]?.GetValue<string>() ?? "0.0.0",
            Languages: languages,
            Agent: agent,
            Controllers: controllers,
            Resources: resources,
            Tasks: tasks,
            Options: options,
            AssetsDirectory: fullAssets,
            LanguageCode: lang,
            Capabilities: capabilities);

        _cache[cacheKey] = doc;
        return doc;
    }

    public static CatalogDescribeResult Describe(CatalogDocument doc)
    {
        var taskSummaries = doc.Tasks.Select(t => new CatalogTaskSummary(
            Entry: t.Entry,
            Name: t.Name,
            Label: t.Label,
            StableId: t.StableId,
            DefaultCheck: t.DefaultCheck,
            Options: t.Options,
            Capabilities: doc.GetTaskCapabilities(t.Entry))).ToList();

        var optSummaries = new Dictionary<string, CatalogOptionSummary>(StringComparer.Ordinal);
        foreach (var (optName, opt) in doc.Options)
        {
            optSummaries[optName] = new CatalogOptionSummary(
                Name: opt.Name,
                Type: opt.Type,
                Label: opt.Label,
                DefaultCase: opt.DefaultCase,
                Cases: opt.Cases.Select(c => new CatalogOptionCaseSummary(
                    Name: c.Name,
                    Label: c.Label,
                    StableId: c.StableId,
                    ChildOptions: c.ChildOptions)).ToList(),
                Inputs: opt.Inputs.Select(i => new CatalogInputSummary(
                    Name: i.Name,
                    Label: i.Label,
                    Default: i.Default,
                    PipelineType: i.PipelineType,
                    Verify: i.Verify)).ToList());
        }

        return new CatalogDescribeResult(
            InterfaceVersion: doc.InterfaceVersion,
            Name: doc.Name,
            Version: doc.Version,
            LanguageCode: doc.LanguageCode,
            AvailableLanguages: doc.Languages.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            Tasks: taskSummaries,
            Options: optSummaries,
            Diagnostics: doc.Capabilities.Diagnostics);
    }

    public void ClearCache() => _cache.Clear();

    private static string? ReadOptionalNonEmptyString(JsonNode? node)
    {
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            return s.Trim();
        return null;
    }

    private static Dictionary<string, string> LoadLocalizationMap(
        string assetsDir,
        IReadOnlyDictionary<string, string> languages,
        string lang)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!languages.TryGetValue(lang, out var relPath))
        {
            if (!languages.TryGetValue("zh_cn", out relPath))
                relPath = languages.Values.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(relPath))
            return map;

        if (!TryResolveContainedFilePath(assetsDir, relPath, out var fullPath))
            return map;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(fullPath));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        map[prop.Name] = prop.Value.GetString() ?? "";
                }
            }
        }
        catch
        {
            // Keep fallback to raw keys if locale file is malformed.
        }

        return map;
    }

    private static bool TryResolveContainedFilePath(string baseDirectory, string rawRelativePath, out string fullPath)
    {
        fullPath = string.Empty;
        var trimmed = rawRelativePath.Trim();
        var norm = trimmed.Replace('\\', '/');
        while (norm.StartsWith("./", StringComparison.Ordinal))
            norm = norm[2..];
        norm = norm.TrimEnd('/');

        if (string.IsNullOrWhiteSpace(norm) ||
            norm.StartsWith('/') ||
            norm.Contains(':') ||
            Path.IsPathRooted(trimmed) ||
            Path.IsPathRooted(norm) ||
            norm.Split('/').Any(seg => seg is "" or "." or ".."))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var fullBase = Path.GetFullPath(baseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = fullBase + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullBase, norm.Replace('/', Path.DirectorySeparatorChar)));

        if (!candidate.StartsWith(prefix, comparison) || !File.Exists(candidate))
            return false;

        fullPath = candidate;
        return true;
    }

    private static TaskCapabilityCatalog LoadTaskCapabilities(
        string assetsDir,
        IReadOnlyList<CatalogTaskSpec> tasks,
        IReadOnlyDictionary<string, CatalogOptionSpec> options)
    {
        var diagnostics = new List<TaskCapabilityDiagnostic>();
        var parsedTasks = new Dictionary<string, TaskCapabilitySpec>(StringComparer.Ordinal);
        var capPath = Path.Combine(assetsDir, TaskCapabilitiesRelativePath);

        if (!File.Exists(capPath))
        {
            diagnostics.Add(new TaskCapabilityDiagnostic(
                Code: "CapabilityFileMissing",
                Severity: TaskCapabilityDiagnosticSeverity.Warning,
                TaskEntry: null,
                PropertyName: null,
                Message: $"Task capability metadata file not found: '{capPath}'."));
            return new TaskCapabilityCatalog(SupportedCapabilitySchemaVersion, parsedTasks, diagnostics);
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(capPath)) as JsonObject;
            if (root is null)
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "CapabilityJsonInvalid",
                    Severity: TaskCapabilityDiagnosticSeverity.Error,
                    TaskEntry: null,
                    PropertyName: null,
                    Message: $"Root element of '{capPath}' must be a JSON object."));
                return new TaskCapabilityCatalog(SupportedCapabilitySchemaVersion, parsedTasks, diagnostics);
            }
        }
        catch (Exception ex)
        {
            diagnostics.Add(new TaskCapabilityDiagnostic(
                Code: "CapabilityJsonInvalid",
                Severity: TaskCapabilityDiagnosticSeverity.Error,
                TaskEntry: null,
                PropertyName: null,
                Message: $"Failed to parse '{capPath}': {ex.Message}"));
            return new TaskCapabilityCatalog(SupportedCapabilitySchemaVersion, parsedTasks, diagnostics);
        }

        var schemaVersion = root["schemaVersion"]?.GetValue<int>() ?? SupportedCapabilitySchemaVersion;
        if (root["tasks"] is not JsonObject tasksObj)
        {
            diagnostics.Add(new TaskCapabilityDiagnostic(
                Code: "InvalidTasksSection",
                Severity: TaskCapabilityDiagnosticSeverity.Error,
                TaskEntry: null,
                PropertyName: "tasks",
                Message: "Property 'tasks' is required and must be a JSON object in task_capabilities.json."));
            return new TaskCapabilityCatalog(schemaVersion, parsedTasks, diagnostics);
        }

        var knownTaskEntries = new HashSet<string>(
            tasks.Select(t => t.Entry).Where(e => !string.IsNullOrWhiteSpace(e)),
            StringComparer.Ordinal);

        foreach (var (entryKey, entryNode) in tasksObj)
        {
            if (entryNode is not JsonObject entryObj)
                continue;

            if (knownTaskEntries.Count > 0 && !knownTaskEntries.Contains(entryKey))
            {
                diagnostics.Add(new TaskCapabilityDiagnostic(
                    Code: "UnknownTaskEntry",
                    Severity: TaskCapabilityDiagnosticSeverity.Warning,
                    TaskEntry: entryKey,
                    PropertyName: null,
                    Message: $"Task capability entry '{entryKey}' does not match any task declared in interface.json."));
            }

            var replaced = ParseStringArray(entryObj["replacedHiddenOptions"] as JsonArray);
            var advanced = ParseStringArray(entryObj["advancedOptions"] as JsonArray);

            foreach (var opt in replaced)
            {
                if (options.Count > 0 && !options.ContainsKey(opt))
                {
                    diagnostics.Add(new TaskCapabilityDiagnostic(
                        Code: "UnknownOptionReference",
                        Severity: TaskCapabilityDiagnosticSeverity.Warning,
                        TaskEntry: entryKey,
                        PropertyName: "replacedHiddenOptions",
                        Message: $"Task '{entryKey}' references unknown option '{opt}'."));
                }
            }

            parsedTasks[entryKey] = new TaskCapabilitySpec(
                Entry: entryKey,
                IsStartupPanel: entryObj["isStartupPanel"]?.GetValue<bool>() ?? false,
                SupportsFormation: entryObj["supportsFormation"]?.GetValue<bool>() ?? false,
                SupportsCombatScript: entryObj["supportsCombatScript"]?.GetValue<bool>() ?? false,
                CombatScriptTargetNode: ReadOptionalNonEmptyString(entryObj["combatScriptTargetNode"]),
                TeamOption: ReadOptionalNonEmptyString(entryObj["teamOption"]),
                ReplacedHiddenOptions: replaced,
                AdvancedOptions: advanced,
                FormationTargetNode: ReadOptionalNonEmptyString(entryObj["formationTargetNode"]),
                SupportTargetNode: ReadOptionalNonEmptyString(entryObj["supportTargetNode"]));
        }

        return new TaskCapabilityCatalog(schemaVersion, parsedTasks, diagnostics);
    }

    private static Dictionary<string, string> ParseStringDictionary(JsonObject? obj)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (obj is null) return result;
        foreach (var (k, v) in obj)
        {
            if (v is JsonValue jv && jv.TryGetValue<string>(out var s))
                result[k] = s;
        }
        return result;
    }

    private static List<string> ParseStringArray(JsonArray? arr)
    {
        var list = new List<string>();
        if (arr is null) return list;
        foreach (var item in arr)
        {
            if (item is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                list.Add(s);
        }
        return list;
    }
}
