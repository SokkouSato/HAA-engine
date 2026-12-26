using System.Collections.Concurrent;
using System.Diagnostics;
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

    public NativeSessionState Clone() => new()
    {
        IsFirstRun = IsFirstRun,
        CombatSet = CombatSet,
        SelectSupportFast = SelectSupportFast,
        AutoCombatMode = AutoCombatMode,
        CurrentLang = CurrentLang,
        CurrentQuestName = CurrentQuestName,
        ShowSupport = ShowSupport,
        Counter = Counter,
        CompletedRuns = CompletedRuns,
        StageApCost = StageApCost,
        ConsumedAp = ConsumedAp,
        RemainingAp = RemainingAp,
        ApUpperLimit = ApUpperLimit,
        LastLootSummary = LastLootSummary,
        LastLootRunIndex = LastLootRunIndex,
        ChallengeGoalMode = ChallengeGoalMode,
        ChallengeGoalValue = ChallengeGoalValue,
        LeaderPos = [.. LeaderPos],
        DrinkTimes = new Dictionary<string, int>(DrinkTimes, StringComparer.Ordinal)
    };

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
/// Thread-safe, cross-process synchronized session state store isolated by IMaaActionContext.SessionKey
/// (run intentId) with optional run-scoped atomic JSON file backing, exclusive per-session lock files,
/// fail-closed JSON validation, transactional read/update operations, and run-scoped budget.v1 binding.
/// </summary>
public sealed class NativeSessionStore : IMaaRunSessionLifecycle
{
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultInitialRetryDelay = TimeSpan.FromMilliseconds(10);
    public static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromMilliseconds(100);
    public const int DefaultMaxIoRetries = 6;

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TimeSpan _lockTimeout;
    private readonly int _maxIoRetries;
    private readonly TimeSpan _initialRetryDelay;
    private readonly TimeSpan _maxRetryDelay;
    private readonly Action<string>? _log;

    private readonly object _singleSessionLock = new();
    private readonly ConcurrentDictionary<string, object> _sessionLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NativeSessionState> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sessionFilePaths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BudgetV1Document> _sessionBudgets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sessionBudgetFilePaths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<NativeTimeoutGuard, byte> _attachedTimeoutGuards = new(ReferenceEqualityComparer.Instance);
    private readonly NativeSessionState _singleSession = new();
    private BudgetV1Document? _singleBudget;
    private string? _singleBudgetFilePath;

    public NativeSessionStore()
        : this(DefaultLockTimeout, DefaultMaxIoRetries, DefaultInitialRetryDelay, log: null)
    {
    }

    public NativeSessionStore(
        TimeSpan lockTimeout,
        int maxIoRetries = DefaultMaxIoRetries,
        TimeSpan? initialRetryDelay = null,
        Action<string>? log = null)
    {
        if (lockTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lockTimeout), "Lock timeout must be non-negative.");
        if (maxIoRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxIoRetries), "Max I/O retries must be non-negative.");

        var delay = initialRetryDelay ?? DefaultInitialRetryDelay;
        if (delay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(initialRetryDelay), "Initial retry delay must be positive.");

        _lockTimeout = lockTimeout;
        _maxIoRetries = maxIoRetries;
        _initialRetryDelay = delay;
        _maxRetryDelay = delay > DefaultMaxRetryDelay ? delay : DefaultMaxRetryDelay;
        _log = log;
    }

    public bool SingleSessionMode { get; set; }
    public bool DefaultIsFirstRun { get; set; }
    public int ActiveSessionCount => _sessions.Count;

    public static string GetLockFilePath(string sessionStateFilePath)
    {
        if (string.IsNullOrWhiteSpace(sessionStateFilePath))
            throw new ArgumentException("Session state file path is required.", nameof(sessionStateFilePath));
        return Path.GetFullPath(sessionStateFilePath) + ".lock";
    }

    public void AttachTimeoutGuard(NativeTimeoutGuard timeoutGuard)
    {
        ArgumentNullException.ThrowIfNull(timeoutGuard);
        _attachedTimeoutGuards.TryAdd(timeoutGuard, 0);
    }

    public void BeginRun(string sessionKey, string? sessionStateFilePath)
        => BeginRun(sessionKey, sessionStateFilePath, budget: null, budgetFilePath: null);

    public void BeginRun(
        string sessionKey,
        string? sessionStateFilePath,
        BudgetV1Document? budget,
        string? budgetFilePath = null)
    {
        if (budget is not null && budget.AllowPremium)
            throw new InvalidOperationException("allowPremium=true is permanently forbidden by budget.v1 safety policy.");

        if (string.IsNullOrWhiteSpace(sessionKey))
            return;

        var key = sessionKey.Trim();
        var hasDiskFile = !string.IsNullOrWhiteSpace(sessionStateFilePath);
        var fullPath = hasDiskFile ? Path.GetFullPath(sessionStateFilePath!) : null;
        var sessionLock = GetSessionLock(key);

        lock (sessionLock)
        {
            if (budget is not null)
                _sessionBudgets[key] = budget;
            else
                _sessionBudgets.TryRemove(key, out _);

            if (!string.IsNullOrWhiteSpace(budgetFilePath))
                _sessionBudgetFilePaths[key] = Path.GetFullPath(budgetFilePath);
            else
                _sessionBudgetFilePaths.TryRemove(key, out _);

            if (SingleSessionMode)
            {
                lock (_singleSessionLock)
                {
                    _singleBudget = budget;
                    _singleBudgetFilePath = string.IsNullOrWhiteSpace(budgetFilePath) ? null : Path.GetFullPath(budgetFilePath);
                }
            }

            var fresh = new NativeSessionState { IsFirstRun = DefaultIsFirstRun };
            _sessions[key] = fresh;

            if (hasDiskFile && fullPath is not null)
            {
                _sessionFilePaths[key] = fullPath;
                using var crossProcessLock = AcquireCrossProcessLock(fullPath);
                PersistAtomicUnsafe(fullPath, fresh);
            }
            else
            {
                _sessionFilePaths.TryRemove(key, out _);
            }
        }
    }

    public void EndRun(string sessionKey)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
            return;

        var key = sessionKey.Trim();
        var sessionLock = GetSessionLock(key);

        lock (sessionLock)
        {
            ClearSessionUnsafe(key);

            if (SingleSessionMode)
            {
                lock (_singleSessionLock)
                {
                    _singleBudget = null;
                    _singleBudgetFilePath = null;
                }
            }

            if (_sessionFilePaths.TryRemove(key, out var path) && !string.IsNullOrWhiteSpace(path))
            {
                TryDeleteFile(path);
                TryDeleteFile(GetLockFilePath(path));
            }
        }

        foreach (var guard in _attachedTimeoutGuards.Keys)
        {
            try { guard.ClearSession(key); } catch { }
        }

        _sessionLocks.TryRemove(key, out _);
    }

    public string? GetSessionFilePath(string? sessionKey)
        => !string.IsNullOrWhiteSpace(sessionKey) && _sessionFilePaths.TryGetValue(sessionKey.Trim(), out var path)
            ? path
            : null;

    public BudgetV1Document? GetBudget(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
        {
            lock (_singleSessionLock)
                return _singleBudget;
        }
        return _sessionBudgets.TryGetValue(sessionKey.Trim(), out var budget) ? budget : null;
    }

    public bool TryGetBudget(string? sessionKey, out BudgetV1Document? budget)
    {
        budget = GetBudget(sessionKey);
        return budget is not null;
    }

    public string? GetBudgetFilePath(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
        {
            lock (_singleSessionLock)
                return _singleBudgetFilePath;
        }
        return _sessionBudgetFilePaths.TryGetValue(sessionKey.Trim(), out var path) ? path : null;
    }

    public T Read<T>(string? sessionKey, Func<NativeSessionState, T> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
        {
            lock (_singleSessionLock)
                return reader(_singleSession);
        }

        var key = sessionKey.Trim();
        var sessionLock = GetSessionLock(key);
        lock (sessionLock)
        {
            var state = _sessions.GetOrAdd(key, _ => new NativeSessionState { IsFirstRun = DefaultIsFirstRun });
            if (_sessionFilePaths.TryGetValue(key, out var path))
            {
                using var crossProcessLock = AcquireCrossProcessLock(path);
                LoadFromFileUnsafe(path, state);
            }
            return reader(state);
        }
    }

    public NativeSessionState GetSnapshot(string? sessionKey)
        => Read(sessionKey, static s => s.Clone());

    public void Update(string? sessionKey, Action<NativeSessionState> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        Update(sessionKey, state =>
        {
            mutator(state);
            return 0;
        });
    }

    public T Update<T>(string? sessionKey, Func<NativeSessionState, T> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
        {
            lock (_singleSessionLock)
                return mutator(_singleSession);
        }

        var key = sessionKey.Trim();
        var sessionLock = GetSessionLock(key);
        lock (sessionLock)
        {
            var state = _sessions.GetOrAdd(key, _ => new NativeSessionState { IsFirstRun = DefaultIsFirstRun });
            if (_sessionFilePaths.TryGetValue(key, out var path))
            {
                using var crossProcessLock = AcquireCrossProcessLock(path);
                LoadFromFileUnsafe(path, state);
                var result = mutator(state);
                PersistAtomicUnsafe(path, state);
                return result;
            }
            return mutator(state);
        }
    }

    public NativeSessionState GetOrCreate(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
            return _singleSession;

        var key = sessionKey.Trim();
        var sessionLock = GetSessionLock(key);
        lock (sessionLock)
        {
            var state = _sessions.GetOrAdd(key, _ => new NativeSessionState { IsFirstRun = DefaultIsFirstRun });
            if (_sessionFilePaths.TryGetValue(key, out var path))
            {
                using var crossProcessLock = AcquireCrossProcessLock(path);
                LoadFromFileUnsafe(path, state);
            }
            return state;
        }
    }

    public void Save(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
            return;

        var key = sessionKey.Trim();
        var sessionLock = GetSessionLock(key);
        lock (sessionLock)
        {
            if (_sessionFilePaths.TryGetValue(key, out var path) &&
                _sessions.TryGetValue(key, out var state))
            {
                using var crossProcessLock = AcquireCrossProcessLock(path);
                PersistAtomicUnsafe(path, state);
            }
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
            lock (_singleSessionLock)
            {
                _singleSession.ResetAll();
                _singleBudget = null;
                _singleBudgetFilePath = null;
            }
            return false;
        }

        var key = sessionKey.Trim();
        var sessionLock = GetSessionLock(key);
        lock (sessionLock)
        {
            return ClearSessionUnsafe(key);
        }
    }

    public int ClearAll()
    {
        var count = _sessions.Count;
        foreach (var kv in _sessions)
        {
            var sessionLock = GetSessionLock(kv.Key);
            lock (sessionLock)
                kv.Value.ResetAll();
        }
        _sessions.Clear();
        _sessionBudgets.Clear();
        _sessionBudgetFilePaths.Clear();
        foreach (var kv in _sessionFilePaths)
        {
            TryDeleteFile(kv.Value);
            TryDeleteFile(GetLockFilePath(kv.Value));
        }
        _sessionFilePaths.Clear();
        _sessionLocks.Clear();
        foreach (var guard in _attachedTimeoutGuards.Keys)
        {
            try { guard.ClearAll(); } catch { }
        }
        lock (_singleSessionLock)
        {
            _singleSession.ResetAll();
            _singleBudget = null;
            _singleBudgetFilePath = null;
        }
        return count;
    }

    private object GetSessionLock(string normalizedKey)
        => _sessionLocks.GetOrAdd(normalizedKey, static _ => new object());

    private bool ClearSessionUnsafe(string normalizedKey)
    {
        _sessionBudgets.TryRemove(normalizedKey, out _);
        _sessionBudgetFilePaths.TryRemove(normalizedKey, out _);
        if (_sessions.TryRemove(normalizedKey, out var state))
        {
            state.ResetAll();
            return true;
        }
        return false;
    }

    private FileStream AcquireCrossProcessLock(string sessionFilePath)
    {
        var lockFilePath = GetLockFilePath(sessionFilePath);
        var dir = Path.GetDirectoryName(lockFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var sw = Stopwatch.StartNew();
        var delayMs = _initialRetryDelay.TotalMilliseconds;
        var maxDelayMs = _maxRetryDelay.TotalMilliseconds;
        Exception? lastError = null;

        while (true)
        {
            try
            {
                // Keep lock file on disk across releases to avoid POSIX unlink-inode lock races.
                return new FileStream(
                    lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException ex)
            {
                lastError = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
            }

            var remaining = _lockTimeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                var msg = $"Timed out after {_lockTimeout.TotalMilliseconds:F0}ms acquiring cross-process session lock '{lockFilePath}'.";
                _log?.Invoke($"[NativeSessionStore] {msg}");
                throw new IOException(msg, lastError);
            }

            var sleepMs = Math.Min(delayMs, remaining.TotalMilliseconds);
            if (sleepMs > 0)
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(sleepMs)));

            delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
        }
    }

    private void LoadFromFileUnsafe(string filePath, NativeSessionState target)
    {
        if (!File.Exists(filePath))
            return;

        var delayMs = _initialRetryDelay.TotalMilliseconds;
        var maxDelayMs = _maxRetryDelay.TotalMilliseconds;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                string raw;
                using (var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    raw = sr.ReadToEnd();
                }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    throw new InvalidDataException(
                        $"Session state file '{filePath}' is empty; refusing to silently fall back.");
                }

                JsonNode? parsed;
                try
                {
                    parsed = JsonNode.Parse(raw);
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException(
                        $"Session state file '{filePath}' contains malformed JSON; refusing to silently fall back.",
                        ex);
                }

                if (parsed is not JsonObject obj)
                {
                    throw new InvalidDataException(
                        $"Session state file '{filePath}' root is not a JSON object; refusing to silently fall back.");
                }

                target.ApplyFromJsonObject(obj);
                return;
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (IsRetryableReadException(ex) && attempt < _maxIoRetries)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[NativeSessionStore] Failed to load session state '{filePath}': {ex.Message}");
                throw;
            }
        }
    }

    private void PersistAtomicUnsafe(string filePath, NativeSessionState state)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var json = state.ToJsonObject().ToJsonString(WriteOptions);
        var bytes = Utf8NoBom.GetBytes(json);
        var delayMs = _initialRetryDelay.TotalMilliseconds;
        var maxDelayMs = _maxRetryDelay.TotalMilliseconds;

        for (var attempt = 0; ; attempt++)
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
                    catch (FileNotFoundException) when (File.Exists(tmpPath) && !File.Exists(filePath))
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
            catch (Exception ex) when (IsRetryableWriteException(ex) && attempt < _maxIoRetries)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[NativeSessionStore] Failed to persist session state '{filePath}': {ex.Message}");
                throw;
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

    private static bool IsRetryableReadException(Exception ex)
        => ex is IOException
           or UnauthorizedAccessException
           or InvalidDataException;

    private static bool IsRetryableWriteException(Exception ex)
        => (ex is IOException && ex is not DirectoryNotFoundException && ex is not FileNotFoundException)
           || ex is UnauthorizedAccessException;

    private void TryDeleteFile(string path)
    {
        var delayMs = _initialRetryDelay.TotalMilliseconds;
        var maxDelayMs = _maxRetryDelay.TotalMilliseconds;
        for (var attempt = 0; attempt <= _maxIoRetries; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < _maxIoRetries)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[NativeSessionStore] Failed to delete session state '{path}': {ex.Message}");
                return;
            }
        }
    }
}

/// <summary>
/// Thread-safe per-session, per-node timeout monitor matching Python TimeoutUtils.
/// Isolates timeout windows by (SessionKey, NodeName) and supports run-teardown cleanup.
/// </summary>
public sealed class NativeTimeoutGuard
{
    public const int DefaultTimeoutSeconds = 300;
    public const string DefaultSessionKey = "__default__";

    private sealed class SessionNodeKeyComparer : IEqualityComparer<(string SessionKey, string NodeName)>
    {
        public static readonly SessionNodeKeyComparer Instance = new();

        public bool Equals((string SessionKey, string NodeName) x, (string SessionKey, string NodeName) y)
            => StringComparer.Ordinal.Equals(x.SessionKey, y.SessionKey)
               && StringComparer.Ordinal.Equals(x.NodeName, y.NodeName);

        public int GetHashCode((string SessionKey, string NodeName) obj)
            => HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.SessionKey),
                StringComparer.Ordinal.GetHashCode(obj.NodeName));
    }

    private readonly ConcurrentDictionary<(string SessionKey, string NodeName), DateTimeOffset> _startedAt =
        new(SessionNodeKeyComparer.Instance);
    private readonly Func<DateTimeOffset> _clock;

    public NativeTimeoutGuard(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public int ActiveEntryCount => _startedAt.Count;

    public bool CheckTimeout(string nodeName, int timeoutSeconds = DefaultTimeoutSeconds)
        => CheckTimeout(MaaActionContext.CurrentSessionKey, nodeName, timeoutSeconds);

    public bool CheckTimeout(string? sessionKey, string nodeName, int timeoutSeconds = DefaultTimeoutSeconds)
    {
        var key = (NormalizeSessionKey(sessionKey), nodeName ?? "");
        var now = _clock();
        var start = _startedAt.GetOrAdd(key, now);
        return (now - start).TotalSeconds > timeoutSeconds;
    }

    public void StopMonitoring(string nodeName)
        => StopMonitoring(MaaActionContext.CurrentSessionKey, nodeName);

    public void StopMonitoring(string? sessionKey, string nodeName)
    {
        _startedAt.TryRemove((NormalizeSessionKey(sessionKey), nodeName ?? ""), out _);
    }

    public int ClearSession(string? sessionKey)
    {
        var normalized = NormalizeSessionKey(sessionKey);
        var removed = 0;
        foreach (var kv in _startedAt)
        {
            if (StringComparer.Ordinal.Equals(kv.Key.SessionKey, normalized) &&
                _startedAt.TryRemove(kv.Key, out _))
            {
                removed++;
            }
        }
        return removed;
    }

    public int ClearAll()
    {
        var count = _startedAt.Count;
        _startedAt.Clear();
        return count;
    }

    private static string NormalizeSessionKey(string? sessionKey)
        => string.IsNullOrWhiteSpace(sessionKey) ? DefaultSessionKey : sessionKey.Trim();
}
