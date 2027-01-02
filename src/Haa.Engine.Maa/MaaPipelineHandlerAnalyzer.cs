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

    private readonly record struct PipelineEdge(string Target, bool IsAnchor);

    private sealed class PipelineNodeInfo
    {
        public string? CustomAction { get; set; }
        public string? CustomRecognition { get; set; }
        public List<PipelineEdge> Next { get; set; } = [];
        public List<PipelineEdge> Interrupt { get; set; } = [];
        public List<PipelineEdge> OnError { get; set; } = [];
        public Dictionary<string, string> Anchors { get; set; } = new(StringComparer.Ordinal);

        public PipelineNodeInfo Clone() => new()
        {
            CustomAction = CustomAction,
            CustomRecognition = CustomRecognition,
            Next = [.. Next],
            Interrupt = [.. Interrupt],
            OnError = [.. OnError],
            Anchors = new Dictionary<string, string>(Anchors, StringComparer.Ordinal)
        };
    }

    public static MaaPipelineCoverageReport Analyze(
        IReadOnlyList<string> bundlePaths,
        IReadOnlyList<CompiledTaskCommitment> tasks,
        MaaCustomHandlerRegistry? registry)
        => Analyze(bundlePaths, tasks, registry, taskFailureRecoveryEntry: null, taskFailureRecoveryPipelineOverride: null);

    public static MaaPipelineCoverageReport Analyze(
        IReadOnlyList<string> bundlePaths,
        IReadOnlyList<CompiledTaskCommitment> tasks,
        MaaCustomHandlerRegistry? registry,
        string? taskFailureRecoveryEntry,
        string? taskFailureRecoveryPipelineOverride = null)
    {
        ArgumentNullException.ThrowIfNull(bundlePaths);
        ArgumentNullException.ThrowIfNull(tasks);

        IReadOnlyList<CompiledTaskCommitment> effectiveTasks = tasks;
        if (tasks.Count > 1 && !string.IsNullOrWhiteSpace(taskFailureRecoveryEntry))
        {
            var recoveryEntry = taskFailureRecoveryEntry.Trim();
            var recoveryOverride = string.IsNullOrWhiteSpace(taskFailureRecoveryPipelineOverride)
                ? "{}"
                : taskFailureRecoveryPipelineOverride;
            effectiveTasks =
            [
                .. tasks,
                new CompiledTaskCommitment(
                    Entry: recoveryEntry,
                    StableId: null,
                    Name: recoveryEntry,
                    ResolvedSelections: new Dictionary<string, string>(),
                    PipelineOverrideJson: recoveryOverride)
            ];
        }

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

        if (effectiveTasks.Count > 0 && parsedFileCount == 0 && baseNodes.Count == 0)
        {
            hasUncertain = true;
            diagnostics.Add("No pipeline JSON files were found in the resolved resource bundles.");
        }

        var requiredActions = new SortedSet<string>(StringComparer.Ordinal);
        var requiredRecognizers = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var task in effectiveTasks)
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
            var anchorTargets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var referencedAnchors = new HashSet<string>(StringComparer.Ordinal);
            var expandedActions = new HashSet<string>(StringComparer.Ordinal);
            var expandedRecognizers = new HashSet<string>(StringComparer.Ordinal);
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
                {
                    requiredActions.Add(info.CustomAction);
                    ExpandActionDependencies(
                        info.CustomAction,
                        registry,
                        taskNodes,
                        visited,
                        queue,
                        requiredActions,
                        requiredRecognizers,
                        expandedActions,
                        expandedRecognizers,
                        diagnostics,
                        ref hasUncertain);
                }

                if (!string.IsNullOrWhiteSpace(info.CustomRecognition))
                {
                    requiredRecognizers.Add(info.CustomRecognition);
                    ExpandRecognitionDependencies(
                        info.CustomRecognition,
                        registry,
                        taskNodes,
                        visited,
                        queue,
                        requiredActions,
                        requiredRecognizers,
                        expandedActions,
                        expandedRecognizers,
                        diagnostics,
                        ref hasUncertain);
                }

                foreach (var (anchorName, targetNode) in info.Anchors)
                {
                    if (string.IsNullOrWhiteSpace(anchorName) || string.IsNullOrWhiteSpace(targetNode))
                        continue;

                    if (!anchorTargets.TryGetValue(anchorName, out var targets))
                    {
                        targets = new HashSet<string>(StringComparer.Ordinal);
                        anchorTargets[anchorName] = targets;
                    }

                    if (targets.Add(targetNode) && referencedAnchors.Contains(anchorName) && visited.Add(targetNode))
                    {
                        queue.Enqueue(targetNode);
                    }
                }

                EnqueueEdges(info.Next, visited, queue, anchorTargets, referencedAnchors);
                EnqueueEdges(info.Interrupt, visited, queue, anchorTargets, referencedAnchors);
                EnqueueEdges(info.OnError, visited, queue, anchorTargets, referencedAnchors);
            }

            foreach (var anchorName in referencedAnchors)
            {
                if (!anchorTargets.TryGetValue(anchorName, out var targets) || targets.Count == 0)
                {
                    hasUncertain = true;
                    diagnostics.Add($"Referenced anchor '{anchorName}' has no resolved target node in reachable pipeline JSON.");
                }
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

    private static void ExpandActionDependencies(
        string actionName,
        MaaCustomHandlerRegistry? registry,
        Dictionary<string, PipelineNodeInfo> taskNodes,
        HashSet<string> visited,
        Queue<string> queue,
        SortedSet<string> requiredActions,
        SortedSet<string> requiredRecognizers,
        HashSet<string> expandedActions,
        HashSet<string> expandedRecognizers,
        List<string> diagnostics,
        ref bool hasUncertain)
    {
        if (registry is null || !expandedActions.Add(actionName))
            return;

        if (!registry.TryGetActionDependencies(actionName, out var deps) || deps is null)
            return;

        ExpandDependencyMetadata(
            handlerKind: "action",
            handlerName: actionName,
            deps: deps,
            registry: registry,
            taskNodes: taskNodes,
            visited: visited,
            queue: queue,
            requiredActions: requiredActions,
            requiredRecognizers: requiredRecognizers,
            expandedActions: expandedActions,
            expandedRecognizers: expandedRecognizers,
            diagnostics: diagnostics,
            hasUncertain: ref hasUncertain);
    }

    private static void ExpandRecognitionDependencies(
        string recognitionName,
        MaaCustomHandlerRegistry? registry,
        Dictionary<string, PipelineNodeInfo> taskNodes,
        HashSet<string> visited,
        Queue<string> queue,
        SortedSet<string> requiredActions,
        SortedSet<string> requiredRecognizers,
        HashSet<string> expandedActions,
        HashSet<string> expandedRecognizers,
        List<string> diagnostics,
        ref bool hasUncertain)
    {
        if (registry is null || !expandedRecognizers.Add(recognitionName))
            return;

        if (!registry.TryGetRecognitionDependencies(recognitionName, out var deps) || deps is null)
            return;

        ExpandDependencyMetadata(
            handlerKind: "recognizer",
            handlerName: recognitionName,
            deps: deps,
            registry: registry,
            taskNodes: taskNodes,
            visited: visited,
            queue: queue,
            requiredActions: requiredActions,
            requiredRecognizers: requiredRecognizers,
            expandedActions: expandedActions,
            expandedRecognizers: expandedRecognizers,
            diagnostics: diagnostics,
            hasUncertain: ref hasUncertain);
    }

    private static void ExpandDependencyMetadata(
        string handlerKind,
        string handlerName,
        MaaHandlerDependencyMetadata deps,
        MaaCustomHandlerRegistry registry,
        Dictionary<string, PipelineNodeInfo> taskNodes,
        HashSet<string> visited,
        Queue<string> queue,
        SortedSet<string> requiredActions,
        SortedSet<string> requiredRecognizers,
        HashSet<string> expandedActions,
        HashSet<string> expandedRecognizers,
        List<string> diagnostics,
        ref bool hasUncertain)
    {
        if (deps.HasUnresolvableDynamicTargets)
        {
            hasUncertain = true;
            var reason = string.IsNullOrWhiteSpace(deps.DynamicTargetReason)
                ? "declares unresolvable dynamic runtime targets"
                : deps.DynamicTargetReason.Trim();
            diagnostics.Add($"Custom {handlerKind} '{handlerName}' {reason}.");
        }

        EnqueueDynamicTargets(deps.EffectiveRunTaskTargets, visited, queue);
        EnqueueDynamicTargets(deps.EffectiveRunRecognitionTargets, visited, queue);
        EnqueueDynamicTargets(deps.EffectiveRunActionTargets, visited, queue);
        EnqueueOptionalTargets(deps.EffectiveOptionalRunTargets, taskNodes, visited, queue);

        foreach (var rawAct in deps.EffectiveDirectActionHandlers)
        {
            var act = (rawAct ?? "").Trim();
            if (string.IsNullOrEmpty(act))
                continue;
            requiredActions.Add(act);
            if (taskNodes.ContainsKey(act) && visited.Add(act))
                queue.Enqueue(act);
            ExpandActionDependencies(
                act, registry, taskNodes, visited, queue,
                requiredActions, requiredRecognizers, expandedActions, expandedRecognizers,
                diagnostics, ref hasUncertain);
        }

        foreach (var rawReco in deps.EffectiveDirectRecognitionHandlers)
        {
            var reco = (rawReco ?? "").Trim();
            if (string.IsNullOrEmpty(reco))
                continue;
            requiredRecognizers.Add(reco);
            if (taskNodes.ContainsKey(reco) && visited.Add(reco))
                queue.Enqueue(reco);
            ExpandRecognitionDependencies(
                reco, registry, taskNodes, visited, queue,
                requiredActions, requiredRecognizers, expandedActions, expandedRecognizers,
                diagnostics, ref hasUncertain);
        }
    }

    private static void EnqueueDynamicTargets(
        IReadOnlyList<string> targets,
        HashSet<string> visited,
        Queue<string> queue)
    {
        foreach (var raw in targets)
        {
            var target = (raw ?? "").Trim();
            if (!string.IsNullOrEmpty(target) && visited.Add(target))
                queue.Enqueue(target);
        }
    }

    private static void EnqueueOptionalTargets(
        IReadOnlyList<string> targets,
        Dictionary<string, PipelineNodeInfo> taskNodes,
        HashSet<string> visited,
        Queue<string> queue)
    {
        foreach (var raw in targets)
        {
            var target = (raw ?? "").Trim();
            if (!string.IsNullOrEmpty(target) && taskNodes.ContainsKey(target) && visited.Add(target))
                queue.Enqueue(target);
        }
    }

    private static void EnqueueEdges(
        List<PipelineEdge> edges,
        HashSet<string> visited,
        Queue<string> queue,
        Dictionary<string, HashSet<string>> anchorTargets,
        HashSet<string> referencedAnchors)
    {
        foreach (var edge in edges)
        {
            if (string.IsNullOrWhiteSpace(edge.Target))
                continue;

            if (edge.IsAnchor)
            {
                referencedAnchors.Add(edge.Target);
                if (anchorTargets.TryGetValue(edge.Target, out var targets))
                {
                    foreach (var target in targets)
                    {
                        if (visited.Add(target))
                            queue.Enqueue(target);
                    }
                }
            }
            else if (visited.Add(edge.Target))
            {
                queue.Enqueue(edge.Target);
            }
        }
    }

    private static PipelineEdge ParseEdgeTarget(string raw, bool explicitAnchor = false)
    {
        var s = (raw ?? "").Trim();
        var isAnchor = explicitAnchor;
        // Strip MaaFramework v5+ node attribute prefixes like [JumpBack] or [Anchor]
        while (s.StartsWith('[') && s.IndexOf(']') is var closeIdx && closeIdx > 0)
        {
            var tag = s[1..closeIdx].Trim();
            if (string.Equals(tag, "Anchor", StringComparison.OrdinalIgnoreCase))
                isAnchor = true;
            s = s[(closeIdx + 1)..].Trim();
        }
        return new PipelineEdge(s, isAnchor);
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

            ApplyNodeElement(prop.Value, info, nodeName);
        }
    }

    private static void ApplyNodeElement(JsonElement nodeEl, PipelineNodeInfo info, string nodeName)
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

        if (nodeEl.TryGetProperty("anchor", out var anchorEl))
            ApplyAnchorElement(anchorEl, info.Anchors, nodeName);

        if (nodeEl.TryGetProperty("next", out var nextEl))
            info.Next = ReadEdgeList(nextEl);

        if (nodeEl.TryGetProperty("interrupt", out var interruptEl))
            info.Interrupt = ReadEdgeList(interruptEl);

        if (nodeEl.TryGetProperty("on_error", out var onErrorEl))
            info.OnError = ReadEdgeList(onErrorEl);
    }

    private static void ApplyAnchorElement(JsonElement anchorEl, Dictionary<string, string> anchors, string currentNodeName)
    {
        if (anchorEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in anchorEl.EnumerateObject())
            {
                var anchorName = prop.Name.Trim();
                if (string.IsNullOrEmpty(anchorName))
                    continue;
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var target = prop.Value.GetString()?.Trim() ?? "";
                    if (string.IsNullOrEmpty(target))
                        anchors.Remove(anchorName);
                    else
                        anchors[anchorName] = target;
                }
            }
        }
        else if (anchorEl.ValueKind == JsonValueKind.String)
        {
            var anchorName = anchorEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(anchorName))
                anchors[anchorName] = currentNodeName;
        }
        else if (anchorEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in anchorEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var anchorName = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(anchorName))
                        anchors[anchorName] = currentNodeName;
                }
            }
        }
    }

    private static List<PipelineEdge> ReadEdgeList(JsonElement el)
    {
        var list = new List<PipelineEdge>();
        if (el.ValueKind == JsonValueKind.String)
        {
            var edge = ParseEdgeTarget(el.GetString() ?? "");
            if (!string.IsNullOrEmpty(edge.Target))
                list.Add(edge);
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var edge = ParseEdgeTarget(item.GetString() ?? "");
                    if (!string.IsNullOrEmpty(edge.Target))
                        list.Add(edge);
                }
                else if (item.ValueKind == JsonValueKind.Object &&
                         item.TryGetProperty("name", out var nameEl) &&
                         nameEl.ValueKind == JsonValueKind.String)
                {
                    var explicitAnchor = item.TryGetProperty("anchor", out var anchorProp) &&
                                         anchorProp.ValueKind == JsonValueKind.True;
                    var edge = ParseEdgeTarget(nameEl.GetString() ?? "", explicitAnchor);
                    if (!string.IsNullOrEmpty(edge.Target))
                        list.Add(edge);
                }
            }
        }
        return list;
    }
}
