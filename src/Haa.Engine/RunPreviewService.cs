using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Pure preview/commitment compiler. Validates drafts, strips unsafe execution policy
/// fields, injects budget guard overrides, and produces SHA-256 content-addressed
/// immutable CompiledCommitment records.
/// </summary>
public sealed class RunPreviewService
{
    private readonly CatalogLoader _catalogLoader;
    private readonly string _assetsDirectory;
    private readonly TimeSpan _previewTtl;
    private readonly ConcurrentDictionary<string, CompiledCommitment> _previewsByDigest = new(StringComparer.Ordinal);
    private readonly object _diskLock = new();
    private string? _previewsDirectory;

    public RunPreviewService(
        CatalogLoader catalogLoader,
        string assetsDirectory,
        TimeSpan? previewTtl = null,
        string? rootDirectory = null)
    {
        _catalogLoader = catalogLoader;
        _assetsDirectory = Path.GetFullPath(assetsDirectory);
        _previewTtl = previewTtl ?? TimeSpan.FromMinutes(30);
        if (!string.IsNullOrWhiteSpace(rootDirectory))
        {
            _previewsDirectory = Path.Combine(Path.GetFullPath(rootDirectory), "data", "execution", "previews");
        }
    }

    public string? PreviewsDirectory => _previewsDirectory;

    internal void BindWorkspaceRoot(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            return;

        lock (_diskLock)
        {
            _previewsDirectory ??= Path.Combine(Path.GetFullPath(rootDirectory), "data", "execution", "previews");
        }
    }

    public RunPreviewResult Preview(RunDraft draft, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var errors = new List<CompileIssue>();
        var warnings = new List<CompileIssue>();

        if (draft.Tasks is null || draft.Tasks.Count == 0)
        {
            errors.Add(new CompileIssue(
                Code: "EMPTY_TASK_LIST",
                Severity: CompileIssueSeverity.Error,
                TaskEntry: null,
                OptionName: null,
                FieldName: null,
                Message: "RunDraft must contain at least one task."));
            return new RunPreviewResult(false, null, errors, warnings);
        }

        var budget = draft.Budget ?? new RunBudget();
        ValidateBudget(budget, errors);

        var sanitizedPolicy = SanitizePolicy(draft.Policy, warnings);

        var lang = string.IsNullOrWhiteSpace(draft.LanguageCode) ? "zh_cn" : draft.LanguageCode.Trim().ToLowerInvariant();
        CatalogDocument doc;
        try
        {
            doc = _catalogLoader.Load(_assetsDirectory, lang);
        }
        catch (Exception ex)
        {
            errors.Add(new CompileIssue(
                Code: "CATALOG_LOAD_FAILED",
                Severity: CompileIssueSeverity.Error,
                TaskEntry: null,
                OptionName: null,
                FieldName: null,
                Message: $"Failed to load catalog: {ex.Message}"));
            return new RunPreviewResult(false, null, errors, warnings);
        }

        var compiledTasks = new List<CompiledTaskCommitment>();
        foreach (var taskDraft in draft.Tasks)
        {
            ValidateTaskDraftBudget(taskDraft, errors);
            var compiled = StrictOptionCompiler.CompileTask(doc, taskDraft);
            errors.AddRange(compiled.Errors);
            warnings.AddRange(compiled.Warnings);

            if (compiled.Ok && compiled.Task is not null)
            {
                var effectiveTaskBudget = ResolveEffectiveTaskBudget(budget, taskDraft);
                ApplyTaskBudgetOverrides(taskDraft, effectiveTaskBudget, compiled.PipelineOverride);
                InjectBudgetOverride(compiled.PipelineOverride, effectiveTaskBudget);
                var canonicalOverride = StrictOptionCompiler.ToCanonicalJson(compiled.PipelineOverride);

                compiledTasks.Add(new CompiledTaskCommitment(
                    Entry: compiled.Task.Entry,
                    StableId: compiled.Task.StableId,
                    Name: compiled.Task.Name,
                    ResolvedSelections: compiled.ResolvedSelections,
                    PipelineOverrideJson: canonicalOverride));
            }
        }

        if (errors.Count > 0)
            return new RunPreviewResult(false, null, errors, warnings);

        var playerSpaceId = string.IsNullOrWhiteSpace(draft.PlayerSpaceId) ? "default" : draft.PlayerSpaceId.Trim();
        var digest = ComputeCommitmentDigest(
            doc.Version,
            doc.LanguageCode,
            draft.DeviceId,
            playerSpaceId,
            compiledTasks,
            budget,
            sanitizedPolicy);

        var commitment = new CompiledCommitment(
            PreviewId: $"prv_{Guid.NewGuid():N}",
            ContentDigest: digest,
            InterfaceVersion: doc.Version,
            LanguageCode: doc.LanguageCode,
            DeviceId: draft.DeviceId,
            PlayerSpaceId: playerSpaceId,
            Tasks: compiledTasks,
            Budget: budget,
            Policy: sanitizedPolicy,
            Warnings: warnings,
            CreatedAtUtc: now,
            ExpiresAtUtc: now.Add(_previewTtl));

        _previewsByDigest[digest] = commitment;
        PersistCommitment(commitment, now);
        return new RunPreviewResult(true, commitment, errors, warnings);
    }

    public bool TryGetCommitment(string contentDigest, out CompiledCommitment commitment)
    {
        if (string.IsNullOrWhiteSpace(contentDigest))
        {
            commitment = null!;
            return false;
        }

        var normalizedDigest = contentDigest.Trim();
        if (_previewsByDigest.TryGetValue(normalizedDigest, out commitment!))
            return true;

        if (!TryGetPreviewFilePath(normalizedDigest, out var filePath))
        {
            commitment = null!;
            return false;
        }

        CompiledCommitment? loaded = null;
        lock (_diskLock)
        {
            if (File.Exists(filePath))
            {
                try
                {
                    var json = File.ReadAllText(filePath, Encoding.UTF8);
                    loaded = JsonSerializer.Deserialize(json, EngineJsonContext.Default.CompiledCommitment);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    loaded = null;
                }
            }

            PruneExpiredPreviewsLocked(DateTimeOffset.UtcNow, excludeFilePath: filePath);
        }

        if (loaded is null)
        {
            commitment = null!;
            return false;
        }

        // Only cache verified, untampered commitments in memory; still return tampered ones
        // so RunCoordinator.SubmitAsync rejects them with COMMITMENT_DIGEST_MISMATCH.
        var recomputed = ComputeCommitmentDigest(loaded);
        if (string.Equals(recomputed, loaded.ContentDigest, StringComparison.Ordinal) &&
            string.Equals(loaded.ContentDigest, normalizedDigest, StringComparison.Ordinal))
        {
            _previewsByDigest[normalizedDigest] = loaded;
        }

        commitment = loaded;
        return true;
    }

    public int PruneExpiredPreviews(DateTimeOffset? nowUtc = null)
    {
        lock (_diskLock)
        {
            return PruneExpiredPreviewsLocked(nowUtc ?? DateTimeOffset.UtcNow, excludeFilePath: null);
        }
    }

    private void PersistCommitment(CompiledCommitment commitment, DateTimeOffset nowUtc)
    {
        if (!TryGetPreviewFilePath(commitment.ContentDigest, out var filePath))
            return;

        lock (_diskLock)
        {
            var json = JsonSerializer.Serialize(commitment, EngineJsonContext.Default.CompiledCommitment);
            AtomicFileWriter.WriteAllTextAtomic(filePath, json);
            PruneExpiredPreviewsLocked(nowUtc, excludeFilePath: filePath);
        }
    }

    private bool TryGetPreviewFilePath(string contentDigest, out string filePath)
    {
        filePath = "";
        var dir = _previewsDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            return false;

        const string prefix = "sha256:";
        if (!contentDigest.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var hex = contentDigest.AsSpan(prefix.Length);
        if (hex.Length != 64)
            return false;

        for (var i = 0; i < hex.Length; i++)
        {
            var c = hex[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }

        filePath = Path.Combine(dir, $"{hex}.json");
        return true;
    }

    private int PruneExpiredPreviewsLocked(DateTimeOffset nowUtc, string? excludeFilePath)
    {
        var dir = _previewsDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return 0;

        string? normalizedExclude = string.IsNullOrWhiteSpace(excludeFilePath)
            ? null
            : Path.GetFullPath(excludeFilePath);

        var pruned = 0;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        foreach (var file in files)
        {
            try
            {
                if (normalizedExclude is not null &&
                    string.Equals(Path.GetFullPath(file), normalizedExclude, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var json = File.ReadAllText(file, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize(json, EngineJsonContext.Default.CompiledCommitment);
                if (parsed is not null && nowUtc > parsed.ExpiresAtUtc)
                {
                    File.Delete(file);
                    var bakPath = file + ".bak";
                    if (File.Exists(bakPath))
                    {
                        try { File.Delete(bakPath); } catch { }
                    }
                    _previewsByDigest.TryRemove(parsed.ContentDigest, out _);
                    pruned++;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Best-effort opportunistic pruning.
            }
        }

        return pruned;
    }

    public static string ComputeCommitmentDigest(CompiledCommitment commitment)
        => ComputeCommitmentDigest(
            commitment.InterfaceVersion,
            commitment.LanguageCode,
            commitment.DeviceId,
            commitment.PlayerSpaceId,
            commitment.Tasks,
            commitment.Budget,
            commitment.Policy);

    private static string ComputeCommitmentDigest(
        string interfaceVersion,
        string languageCode,
        string? deviceId,
        string playerSpaceId,
        IReadOnlyList<CompiledTaskCommitment> tasks,
        RunBudget budget,
        SanitizedExecutionPolicy policy)
    {
        var canonicalPayload = new JsonObject
        {
            ["interfaceVersion"] = interfaceVersion,
            ["languageCode"] = languageCode,
            ["deviceId"] = deviceId ?? "",
            ["playerSpaceId"] = playerSpaceId,
            ["budget"] = new JsonObject
            {
                ["maxSpentAp"] = budget.MaxSpentAp,
                ["maxRuns"] = budget.MaxRuns,
                ["allowPremium"] = budget.AllowPremium,
                ["maxMiniPotions"] = budget.MaxMiniPotions,
                ["maxHalfPotions"] = budget.MaxHalfPotions,
                ["maxFullPotions"] = budget.MaxFullPotions
            },
            ["policy"] = new JsonObject
            {
                ["strictMode"] = policy.StrictMode,
                ["closeController"] = policy.CloseController,
                ["scriptsStripped"] = policy.ScriptsStripped
            },
            ["tasks"] = new JsonArray(tasks.Select(t => (JsonNode)new JsonObject
            {
                ["entry"] = t.Entry,
                ["stableId"] = t.StableId ?? "",
                ["pipelineOverrideJson"] = t.PipelineOverrideJson
            }).ToArray())
        };

        var canonical = StrictOptionCompiler.ToCanonicalJson(canonicalPayload);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ValidateBudget(RunBudget budget, List<CompileIssue> errors)
    {
        if (budget.AllowPremium)
        {
            errors.Add(new CompileIssue(
                Code: "PREMIUM_SPEND_FORBIDDEN",
                Severity: CompileIssueSeverity.Error,
                TaskEntry: null,
                OptionName: "budget",
                FieldName: "allowPremium",
                Message: "allowPremium=true is permanently forbidden by engine budget safety policy."));
        }

        if (budget.MaxSpentAp is < 0)
            AddBudgetError("maxSpentAp", "maxSpentAp must be >= 0.", errors);
        if (budget.MaxRuns is < 0)
            AddBudgetError("maxRuns", "maxRuns must be >= 0.", errors);
        if (budget.MaxMiniPotions < 0)
            AddBudgetError("maxMiniPotions", "maxMiniPotions must be >= 0.", errors);
        if (budget.MaxHalfPotions < 0)
            AddBudgetError("maxHalfPotions", "maxHalfPotions must be >= 0.", errors);
        if (budget.MaxFullPotions < 0)
            AddBudgetError("maxFullPotions", "maxFullPotions must be >= 0.", errors);
    }

    private static void AddBudgetError(string field, string msg, List<CompileIssue> errors)
    {
        errors.Add(new CompileIssue(
            Code: "INVALID_BUDGET",
            Severity: CompileIssueSeverity.Error,
            TaskEntry: null,
            OptionName: "budget",
            FieldName: field,
            Message: msg));
    }

    private static SanitizedExecutionPolicy SanitizePolicy(
        RequestedExecutionPolicy? requested,
        List<CompileIssue> warnings)
    {
        var stripped = new List<string>();
        if (requested is not null)
        {
            // Whitelist policy always strips host-level shell scripts, program launch, and shutdown.
            if (!string.IsNullOrWhiteSpace(requested.PreRunScript))
                stripped.Add("PreRunScript");
            if (!string.IsNullOrWhiteSpace(requested.PostRunScript))
                stripped.Add("PostRunScript");
            if (requested.RunProgram)
                stripped.Add("RunProgram");
            if (requested.Shutdown)
                stripped.Add("Shutdown");
        }

        foreach (var field in stripped)
        {
            warnings.Add(new CompileIssue(
                Code: "POLICY_FIELD_STRIPPED",
                Severity: CompileIssueSeverity.Warning,
                TaskEntry: null,
                OptionName: "policy",
                FieldName: field,
                Message: $"Execution policy field '{field}' was stripped by whitelist safety policy."));
        }

        return new SanitizedExecutionPolicy(
            StrictMode: requested?.StrictMode ?? true,
            CloseController: requested?.CloseController ?? false,
            ScriptsStripped: true,
            StrippedFields: stripped);
    }

    private static void ValidateTaskDraftBudget(TaskDraft taskDraft, List<CompileIssue> errors)
    {
        if (taskDraft.MaxRuns is <= 0)
        {
            errors.Add(new CompileIssue(
                Code: "INVALID_TASK_BUDGET",
                Severity: CompileIssueSeverity.Error,
                TaskEntry: taskDraft.TaskEntry,
                OptionName: null,
                FieldName: "maxRuns",
                Message: $"Task '{taskDraft.TaskEntry}' maxRuns ({taskDraft.MaxRuns}) must be >= 1."));
        }

        if (taskDraft.MaxSpentAp is < 0)
        {
            errors.Add(new CompileIssue(
                Code: "INVALID_TASK_BUDGET",
                Severity: CompileIssueSeverity.Error,
                TaskEntry: taskDraft.TaskEntry,
                OptionName: null,
                FieldName: "maxSpentAp",
                Message: $"Task '{taskDraft.TaskEntry}' maxSpentAp ({taskDraft.MaxSpentAp}) must be >= 0."));
        }
    }

    private static RunBudget ResolveEffectiveTaskBudget(RunBudget globalBudget, TaskDraft taskDraft)
        => globalBudget with
        {
            MaxRuns = MinNullable(globalBudget.MaxRuns, taskDraft.MaxRuns),
            MaxSpentAp = MinNullable(globalBudget.MaxSpentAp, taskDraft.MaxSpentAp)
        };

    private static int? MinNullable(int? left, int? right)
        => (left, right) switch
        {
            (int a, int b) => Math.Min(a, b),
            (int a, null) => a,
            (null, int b) => b,
            (null, null) => null
        };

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

        if (taskDraft.MaxRuns.HasValue && effectiveBudget.MaxRuns.HasValue)
        {
            var runLimit = effectiveBudget.MaxRuns.Value;
            SetCustomActionParam(pipelineOverride, "Global.AutoCombat.Count", JsonValue.Create(runLimit));
            SetCustomActionParam(
                pipelineOverride,
                "Global.AutoCombat.PreDrink",
                new JsonObject
                {
                    ["challenge_goal_mode"] = "challenge_count",
                    ["challenge_goal_value"] = runLimit
                });
            SetCustomActionParam(
                pipelineOverride,
                "Global.AutoCombat.Drink1",
                new JsonObject
                {
                    ["challenge_goal_mode"] = "challenge_count",
                    ["challenge_goal_value"] = runLimit
                });
        }
        else if (taskDraft.MaxSpentAp.HasValue && effectiveBudget.MaxSpentAp.HasValue)
        {
            var apLimit = effectiveBudget.MaxSpentAp.Value;
            SetCustomActionParam(
                pipelineOverride,
                "Global.AutoCombat.PreDrink",
                new JsonObject
                {
                    ["challenge_goal_mode"] = "consume_ap",
                    ["challenge_goal_value"] = apLimit,
                    ["target_ap"] = apLimit
                });
            SetCustomActionParam(
                pipelineOverride,
                "Global.AutoCombat.Drink1",
                new JsonObject
                {
                    ["challenge_goal_mode"] = "consume_ap",
                    ["challenge_goal_value"] = apLimit,
                    ["target_ap"] = apLimit
                });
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

        StrictOptionCompiler.DeepMerge(pipelineOverride, patch);
    }
}
