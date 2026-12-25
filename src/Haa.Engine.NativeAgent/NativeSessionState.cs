using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent;

/// <summary>
/// Per-session mutable runtime state for native in-process handlers.
/// Matches Python InfoShare / SessionState field names and reset semantics.
/// </summary>
public sealed class NativeSessionState
{
    public bool IsFirstRun { get; set; }
    public bool CombatSet { get; set; }
    public bool SelectSupportFast { get; set; }
    public bool AutoCombatMode { get; set; }
    public string CurrentLang { get; set; } = "";
    public string CurrentQuestName { get; set; } = "";
    public bool ShowSupport { get; set; }
    public int Counter { get; set; } = 1;
    public int CompletedRuns { get; set; }
    public int StageApCost { get; set; }
    public int ConsumedAp { get; set; }
    public int? RemainingAp { get; set; }
    public int ApUpperLimit { get; set; }
    public string LastLootSummary { get; set; } = "";
    public int LastLootRunIndex { get; set; }
    public string ChallengeGoalMode { get; set; } = "";
    public int ChallengeGoalValue { get; set; }
    public List<int> LeaderPos { get; set; } = [];
    public Dictionary<string, int> DrinkTimes { get; set; } = CreateDefaultDrinkTimes();

    public static Dictionary<string, int> CreateDefaultDrinkTimes() => new(StringComparer.Ordinal)
    {
        ["All"] = 0,
        ["Half"] = 0,
        ["Mini"] = 0,
        ["Ranpoil"] = 0
    };

    public void ResetBattleState()
    {
        CombatSet = false;
        AutoCombatMode = false;
        LeaderPos = [];
        Counter = 1;
        CompletedRuns = 0;
        StageApCost = 0;
        ConsumedAp = 0;
        RemainingAp = null;
        ApUpperLimit = 0;
        LastLootSummary = "";
        LastLootRunIndex = 0;
        ChallengeGoalMode = "";
        ChallengeGoalValue = 0;
        DrinkTimes = CreateDefaultDrinkTimes();
    }

    public void ResetAll()
    {
        ResetBattleState();
        SelectSupportFast = false;
        CurrentLang = "";
        CurrentQuestName = "";
        ShowSupport = false;
    }

    public JsonObject ToJsonObject()
    {
        var leaderArr = new JsonArray();
        foreach (var v in LeaderPos)
            leaderArr.Add((JsonNode?)JsonValue.Create(v));

        var drinkObj = new JsonObject();
        foreach (var (k, v) in DrinkTimes)
            drinkObj[k] = v;

        return new JsonObject
        {
            ["is_first_run"] = IsFirstRun,
            ["combat_set"] = CombatSet,
            ["select_support_fast"] = SelectSupportFast,
            ["auto_combat_mode"] = AutoCombatMode,
            ["current_lang"] = CurrentLang,
            ["current_quest_name"] = CurrentQuestName,
            ["show_support"] = ShowSupport,
            ["counter"] = Counter,
            ["completed_runs"] = CompletedRuns,
            ["stage_ap_cost"] = StageApCost,
            ["consumed_ap"] = ConsumedAp,
            ["remaining_ap"] = RemainingAp.HasValue ? JsonValue.Create(RemainingAp.Value) : null,
            ["ap_upper_limit"] = ApUpperLimit,
            ["last_loot_summary"] = LastLootSummary,
            ["last_loot_run_index"] = LastLootRunIndex,
            ["challenge_goal_mode"] = ChallengeGoalMode,
            ["challenge_goal_value"] = ChallengeGoalValue,
            ["leader_pos"] = leaderArr,
            ["drink_times"] = drinkObj
        };
    }

    public void ApplyFromJsonObject(JsonObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);

        if (TryGetBool(obj["is_first_run"], out var isFirstRun)) IsFirstRun = isFirstRun;
        if (TryGetBool(obj["combat_set"], out var combatSet)) CombatSet = combatSet;
        if (TryGetBool(obj["select_support_fast"], out var selectSupportFast)) SelectSupportFast = selectSupportFast;
        if (TryGetBool(obj["auto_combat_mode"], out var autoCombatMode)) AutoCombatMode = autoCombatMode;
        if (TryGetString(obj["current_lang"], out var currentLang)) CurrentLang = currentLang;
        if (TryGetString(obj["current_quest_name"], out var currentQuestName)) CurrentQuestName = currentQuestName;
        if (TryGetBool(obj["show_support"], out var showSupport)) ShowSupport = showSupport;
        if (TryGetInt(obj["counter"], out var counter)) Counter = counter;
        if (TryGetInt(obj["completed_runs"], out var completedRuns)) CompletedRuns = completedRuns;
        if (TryGetInt(obj["stage_ap_cost"], out var stageApCost)) StageApCost = stageApCost;
        if (TryGetInt(obj["consumed_ap"], out var consumedAp)) ConsumedAp = consumedAp;

        if (obj.ContainsKey("remaining_ap"))
        {
            if (obj["remaining_ap"] is null)
                RemainingAp = null;
            else if (TryGetInt(obj["remaining_ap"], out var remAp))
                RemainingAp = remAp;
        }

        if (TryGetInt(obj["ap_upper_limit"], out var apUpperLimit)) ApUpperLimit = apUpperLimit;
        if (TryGetString(obj["last_loot_summary"], out var lastLootSummary)) LastLootSummary = lastLootSummary;
        if (TryGetInt(obj["last_loot_run_index"], out var lastLootRunIndex)) LastLootRunIndex = lastLootRunIndex;
        if (TryGetString(obj["challenge_goal_mode"], out var challengeGoalMode)) ChallengeGoalMode = challengeGoalMode;
        if (TryGetInt(obj["challenge_goal_value"], out var challengeGoalValue)) ChallengeGoalValue = challengeGoalValue;

        if (obj["leader_pos"] is JsonArray leaderArr)
        {
            var coords = new List<int>(leaderArr.Count);
            foreach (var el in leaderArr)
            {
                if (TryGetInt(el, out var c))
                    coords.Add(c);
            }
            LeaderPos = coords;
        }

        if (obj["drink_times"] is JsonObject drinkObj)
        {
            var drinks = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (dk, dv) in drinkObj)
            {
                if (TryGetInt(dv, out var cnt))
                    drinks[dk] = cnt;
            }
            DrinkTimes = drinks;
        }
    }

    private static bool TryGetBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            value = jv.GetValue<bool>();
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
        {
            value = jv.GetValue<string>();
            return true;
        }
        value = "";
        return false;
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number && jv.TryGetValue<int>(out value))
            return true;
        value = 0;
        return false;
    }
}

/// <summary>
/// Thread-safe session state store isolated by IMaaActionContext.SessionKey (run intentId)
/// with optional run-scoped atomic JSON file backing for cross-process coexistence with Python AgentServer.
/// </summary>
public sealed class NativeSessionStore : IMaaRunSessionLifecycle
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private const int MaxIoAttempts = 5;
    private const int IoRetryDelayMs = 15;

    private readonly object _fileIoLock = new();
    private readonly ConcurrentDictionary<string, NativeSessionState> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sessionFilePaths = new(StringComparer.Ordinal);
    private readonly NativeSessionState _singleSession = new();

    public bool SingleSessionMode { get; set; }
    public bool DefaultIsFirstRun { get; set; }
    public int ActiveSessionCount => _sessions.Count;

    public void BeginRun(string sessionKey, string sessionStateFilePath)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) || string.IsNullOrWhiteSpace(sessionStateFilePath))
            return;

        var key = sessionKey.Trim();
        var fullPath = Path.GetFullPath(sessionStateFilePath);
        _sessionFilePaths[key] = fullPath;

        var fresh = new NativeSessionState { IsFirstRun = DefaultIsFirstRun };
        _sessions[key] = fresh;
        PersistAtomic(fullPath, fresh);
    }

    public void EndRun(string sessionKey)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
            return;

        var key = sessionKey.Trim();
        ClearSession(key);

        if (_sessionFilePaths.TryRemove(key, out var path) && !string.IsNullOrWhiteSpace(path))
        {
            TryDeleteFile(path);
        }
    }

    public string? GetSessionFilePath(string? sessionKey)
        => !string.IsNullOrWhiteSpace(sessionKey) && _sessionFilePaths.TryGetValue(sessionKey.Trim(), out var path)
            ? path
            : null;

    public NativeSessionState GetOrCreate(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
            return _singleSession;

        var key = sessionKey.Trim();
        var state = _sessions.GetOrAdd(key, _ => new NativeSessionState { IsFirstRun = DefaultIsFirstRun });
        if (_sessionFilePaths.TryGetValue(key, out var path))
        {
            TryLoadFromFile(path, state);
        }
        return state;
    }

    public void Save(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
            return;

        var key = sessionKey.Trim();
        if (_sessionFilePaths.TryGetValue(key, out var path) &&
            _sessions.TryGetValue(key, out var state))
        {
            PersistAtomic(path, state);
        }
    }

    public bool HasSession(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
            return true;
        return _sessions.ContainsKey(sessionKey.Trim());
    }

    public bool ClearSession(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
        {
            _singleSession.ResetAll();
            return false;
        }
        var key = sessionKey.Trim();
        if (_sessions.TryRemove(key, out var state))
        {
            state.ResetAll();
            return true;
        }
        return false;
    }

    public int ClearAll()
    {
        var count = _sessions.Count;
        foreach (var kv in _sessions)
            kv.Value.ResetAll();
        _sessions.Clear();
        foreach (var kv in _sessionFilePaths)
            TryDeleteFile(kv.Value);
        _sessionFilePaths.Clear();
        _singleSession.ResetAll();
        return count;
    }

    private void TryLoadFromFile(string filePath, NativeSessionState target)
    {
        lock (_fileIoLock)
        {
            if (!File.Exists(filePath))
                return;

            for (var attempt = 0; attempt < MaxIoAttempts; attempt++)
            {
                try
                {
                    using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    var raw = sr.ReadToEnd();
                    if (string.IsNullOrWhiteSpace(raw))
                        return;

                    if (JsonNode.Parse(raw) is JsonObject obj)
                        target.ApplyFromJsonObject(obj);
                    return;
                }
                catch (FileNotFoundException)
                {
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt + 1 < MaxIoAttempts)
                {
                    Thread.Sleep(IoRetryDelayMs);
                }
                catch
                {
                    return;
                }
            }
        }
    }

    private void PersistAtomic(string filePath, NativeSessionState state)
    {
        lock (_fileIoLock)
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var json = state.ToJsonObject().ToJsonString(WriteOptions);
            var bytes = new UTF8Encoding(false).GetBytes(json);

            for (var attempt = 0; attempt < MaxIoAttempts; attempt++)
            {
                var tmpPath = Path.Combine(dir ?? ".", $".session.{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    if (File.Exists(filePath))
                    {
                        try
                        {
                            File.Replace(tmpPath, filePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                        }
                        catch (PlatformNotSupportedException)
                        {
                            File.Move(tmpPath, filePath, overwrite: true);
                        }
                    }
                    else
                    {
                        File.Move(tmpPath, filePath, overwrite: true);
                    }
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt + 1 < MaxIoAttempts)
                {
                    Thread.Sleep(IoRetryDelayMs);
                }
                finally
                {
                    if (File.Exists(tmpPath))
                    {
                        try { File.Delete(tmpPath); } catch { }
                    }
                }
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        for (var attempt = 0; attempt < MaxIoAttempts; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt + 1 < MaxIoAttempts)
            {
                Thread.Sleep(IoRetryDelayMs);
            }
            catch
            {
                return;
            }
        }
    }
}

/// <summary>
/// Thread-safe per-node timeout monitor matching Python TimeoutUtils.
/// </summary>
public sealed class NativeTimeoutGuard
{
    public const int DefaultTimeoutSeconds = 300;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _startedAt = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;

    public NativeTimeoutGuard(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool CheckTimeout(string nodeName, int timeoutSeconds = DefaultTimeoutSeconds)
    {
        var key = nodeName ?? "";
        var now = _clock();
        var start = _startedAt.GetOrAdd(key, now);
        return (now - start).TotalSeconds > timeoutSeconds;
    }

    public void StopMonitoring(string nodeName)
    {
        _startedAt.TryRemove(nodeName ?? "", out _);
    }
}
