using System.Text;
using System.Text.Json;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Maa;

public sealed record MaaPipelineCoverageReport(
    bool IsComplete,
    bool HasUncertainCoverage,
    IReadOnlyList<string> RequiredActions,
    IReadOnlyList<string> RequiredRecognizers,
    IReadOnlyList<string> MissingActions,
    IReadOnlyList<string> MissingRecognizers,
    IReadOnlyList<string> MissingHandlers,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Zero-dependency, NativeAOT-safe static analyzer for MaaFramework pipeline JSON bundles
/// and CompiledTaskCommitment.PipelineOverrideJson. Traverses reachable nodes from each task
/// entry across next, interrupt, and on_error edges to determine whether all required custom
/// actions and custom recognizers are covered by in-process native handlers.
/// </summary>
public static class MaaPipelineHandlerAnalyzer
{
    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private sealed class PipelineNodeInfo
    {
        public string? CustomAction { get; set; }
        public string? CustomRecognition { get; set; }
        public List<string> Next { get; set; } = [];
        public List<string> Interrupt { get; set; } = [];
        public List<string> OnError { get; set; } = [];

        public PipelineNodeInfo Clone() => new()
        {
            CustomAction = CustomAction,
            CustomRecognition = CustomRecognition,
            Next = [.. Next],
            Interrupt = [.. Interrupt],
            OnError = [.. OnError]
        };
    }

    public static MaaPipelineCoverageReport Analyze(
        IReadOnlyList<string> bundlePaths,
        IReadOnlyList<CompiledTaskCommitment> tasks,
        MaaCustomHandlerRegistry? registry)
    {
        ArgumentNullException.ThrowIfNull(bundlePaths);
        ArgumentNullException.ThrowIfNull(tasks);

        var diagnostics = new List<string>();
        var hasUncertain = false;
        var baseNodes = new Dictionary<string, PipelineNodeInfo>(StringComparer.Ordinal);
        var parsedFileCount = 0;

        foreach (var bundlePath in bundlePaths)
        {
            if (string.IsNullOrWhiteSpace(bundlePath))
                continue;

            var pipelineDir = Path.Combine(bundlePath, "pipeline");
            if (!Directory.Exists(pipelineDir))
                continue;

            string[] jsonFiles;
            try
            {
                jsonFiles = Directory.GetFiles(pipelineDir, "*.json", SearchOption.AllDirectories);
                Array.Sort(jsonFiles, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                hasUncertain = true;
                diagnostics.Add($"Failed to enumerate pipeline directory '{pipelineDir}': {ex.Message}");
                continue;
            }

            foreach (var file in jsonFiles)
            {
                try
                {
                    var text = File.ReadAllText(file, Encoding.UTF8);
                    MergePipelineJson(text, baseNodes, diagnostics, ref hasUncertain, file);
                    parsedFileCount++;
                }
                catch (Exception ex)
                {
                    hasUncertain = true;
                    diagnostics.Add($"Failed to parse pipeline file '{file}': {ex.Message}");
                }
            }
        }

        if (tasks.Count > 0 && parsedFileCount == 0 && baseNodes.Count == 0)
        {
            hasUncertain = true;
            diagnostics.Add("No pipeline JSON files were found in the resolved resource bundles.");
        }

        var requiredActions = new SortedSet<string>(StringComparer.Ordinal);
        var requiredRecognizers = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var task in tasks)
        {
            if (string.IsNullOrWhiteSpace(task.Entry))
                continue;

            var taskNodes = baseNodes;
            if (!string.IsNullOrWhiteSpace(task.PipelineOverrideJson) &&
                !string.Equals(task.PipelineOverrideJson.Trim(), "{}", StringComparison.Ordinal))
            {
                taskNodes = new Dictionary<string, PipelineNodeInfo>(baseNodes.Count, StringComparer.Ordinal);
                foreach (var (k, v) in baseNodes)
                    taskNodes[k] = v.Clone();

                try
                {
                    MergePipelineJson(task.PipelineOverrideJson, taskNodes, diagnostics, ref hasUncertain, $"override:{task.Entry}");
                }
                catch (Exception ex)
                {
                    hasUncertain = true;
                    diagnostics.Add($"Failed to parse pipeline override for '{task.Entry}': {ex.Message}");
                }
            }

            var entry = task.Entry.Trim();
            if (!taskNodes.ContainsKey(entry))
            {
                hasUncertain = true;
                diagnostics.Add($"Entry node '{entry}' was not found in resolved pipeline JSON.");
                continue;
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            visited.Add(entry);
            queue.Enqueue(entry);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!taskNodes.TryGetValue(current, out var info))
                {
                    hasUncertain = true;
                    diagnostics.Add($"Referenced node '{current}' was not found in resolved pipeline JSON.");
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(info.CustomAction))
                    requiredActions.Add(info.CustomAction);

                if (!string.IsNullOrWhiteSpace(info.CustomRecognition))
                    requiredRecognizers.Add(info.CustomRecognition);

                EnqueueEdges(info.Next, visited, queue);
                EnqueueEdges(info.Interrupt, visited, queue);
                EnqueueEdges(info.OnError, visited, queue);
            }
        }

        var missingActions = new List<string>();
        foreach (var act in requiredActions)
        {
            if (registry is null || !registry.TryGetAction(act, out _))
                missingActions.Add(act);
        }

        var missingRecognizers = new List<string>();
        foreach (var reco in requiredRecognizers)
        {
            if (registry is null || !registry.TryGetRecognition(reco, out _))
                missingRecognizers.Add(reco);
        }

        var missingUnion = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var a in missingActions) missingUnion.Add(a);
        foreach (var r in missingRecognizers) missingUnion.Add(r);

        var isComplete = !hasUncertain && missingActions.Count == 0 && missingRecognizers.Count == 0;

        return new MaaPipelineCoverageReport(
            IsComplete: isComplete,
            HasUncertainCoverage: hasUncertain,
            RequiredActions: [.. requiredActions],
            RequiredRecognizers: [.. requiredRecognizers],
            MissingActions: missingActions,
            MissingRecognizers: missingRecognizers,
            MissingHandlers: [.. missingUnion],
            Diagnostics: diagnostics);
    }

    private static void EnqueueEdges(List<string> edges, HashSet<string> visited, Queue<string> queue)
    {
        foreach (var raw in edges)
        {
            var name = NormalizeEdgeTarget(raw);
            if (!string.IsNullOrWhiteSpace(name) && visited.Add(name))
                queue.Enqueue(name);
        }
    }

    private static string NormalizeEdgeTarget(string raw)
    {
        var s = (raw ?? "").Trim();
        // Strip MaaFramework v5+ node attribute prefixes like [JumpBack] or [Anchor]
        while (s.StartsWith('[') && s.IndexOf(']') is var closeIdx && closeIdx > 0)
        {
            s = s[(closeIdx + 1)..].Trim();
        }
        return s;
    }

    private static void MergePipelineJson(
        string jsonText,
        Dictionary<string, PipelineNodeInfo> nodes,
        List<string> diagnostics,
        ref bool hasUncertain,
        string sourceLabel)
    {
        using var doc = JsonDocument.Parse(jsonText, ParseOptions);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            hasUncertain = true;
            diagnostics.Add($"Pipeline JSON '{sourceLabel}' root is not an object.");
            return;
        }

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
                continue;

            var nodeName = prop.Name;
            if (!nodes.TryGetValue(nodeName, out var info))
            {
                info = new PipelineNodeInfo();
                nodes[nodeName] = info;
            }

            ApplyNodeElement(prop.Value, info);
        }
    }

    private static void ApplyNodeElement(JsonElement nodeEl, PipelineNodeInfo info)
    {
        // Support both flat MaaFramework syntax ("action": "Custom", "custom_action": "Foo")
        // and nested v5/v6 syntax ("action": { "type": "Custom", "param": { "custom_action": "Foo" } }).
        if (nodeEl.TryGetProperty("action", out var actionEl))
        {
            if (actionEl.ValueKind == JsonValueKind.String)
            {
                var actionType = actionEl.GetString();
                if (!string.Equals(actionType, "Custom", StringComparison.OrdinalIgnoreCase))
                    info.CustomAction = null;
            }
            else if (actionEl.ValueKind == JsonValueKind.Object)
            {
                var actionType = actionEl.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;
                if (string.Equals(actionType, "Custom", StringComparison.OrdinalIgnoreCase))
                {
                    if (actionEl.TryGetProperty("param", out var p) &&
                        p.ValueKind == JsonValueKind.Object &&
                        p.TryGetProperty("custom_action", out var ca) &&
                        ca.ValueKind == JsonValueKind.String)
                    {
                        var val = ca.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(val))
                            info.CustomAction = val;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(actionType))
                {
                    info.CustomAction = null;
                }
            }
        }

        if (nodeEl.TryGetProperty("custom_action", out var flatAction) && flatAction.ValueKind == JsonValueKind.String)
        {
            var val = flatAction.GetString()?.Trim();
            info.CustomAction = string.IsNullOrEmpty(val) ? null : val;
        }

        if (nodeEl.TryGetProperty("recognition", out var recoEl))
        {
            if (recoEl.ValueKind == JsonValueKind.String)
            {
                var recoType = recoEl.GetString();
                if (!string.Equals(recoType, "Custom", StringComparison.OrdinalIgnoreCase))
                    info.CustomRecognition = null;
            }
            else if (recoEl.ValueKind == JsonValueKind.Object)
            {
                var recoType = recoEl.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()
                    : null;
                if (string.Equals(recoType, "Custom", StringComparison.OrdinalIgnoreCase))
                {
                    if (recoEl.TryGetProperty("param", out var p) &&
                        p.ValueKind == JsonValueKind.Object &&
                        p.TryGetProperty("custom_recognition", out var cr) &&
                        cr.ValueKind == JsonValueKind.String)
                    {
                        var val = cr.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(val))
                            info.CustomRecognition = val;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(recoType))
                {
                    info.CustomRecognition = null;
                }
            }
        }

        if (nodeEl.TryGetProperty("custom_recognition", out var flatReco) && flatReco.ValueKind == JsonValueKind.String)
        {
            var val = flatReco.GetString()?.Trim();
            info.CustomRecognition = string.IsNullOrEmpty(val) ? null : val;
        }

        if (nodeEl.TryGetProperty("next", out var nextEl))
            info.Next = ReadEdgeList(nextEl);

        if (nodeEl.TryGetProperty("interrupt", out var interruptEl))
            info.Interrupt = ReadEdgeList(interruptEl);

        if (nodeEl.TryGetProperty("on_error", out var onErrorEl))
            info.OnError = ReadEdgeList(onErrorEl);
    }

    private static List<string> ReadEdgeList(JsonElement el)
    {
        var list = new List<string>();
        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString()?.Trim();
            if (!string.IsNullOrEmpty(s))
                list.Add(s);
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s))
                        list.Add(s);
                }
                else if (item.ValueKind == JsonValueKind.Object &&
                         item.TryGetProperty("name", out var nameEl) &&
                         nameEl.ValueKind == JsonValueKind.String)
                {
                    var s = nameEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s))
                        list.Add(s);
                }
            }
        }
        return list;
    }
}
