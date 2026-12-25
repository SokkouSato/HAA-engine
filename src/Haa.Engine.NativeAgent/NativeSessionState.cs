using System.Collections.Concurrent;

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
}

/// <summary>
/// Thread-safe session state store isolated by IMaaActionContext.SessionKey.
/// </summary>
public sealed class NativeSessionStore
{
    private readonly ConcurrentDictionary<string, NativeSessionState> _sessions = new(StringComparer.Ordinal);
    private readonly NativeSessionState _singleSession = new();

    public bool SingleSessionMode { get; set; }
    public bool DefaultIsFirstRun { get; set; }

    public NativeSessionState GetOrCreate(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
            return _singleSession;

        return _sessions.GetOrAdd(sessionKey, _ => new NativeSessionState { IsFirstRun = DefaultIsFirstRun });
    }

    public bool HasSession(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
            return true;
        return _sessions.ContainsKey(sessionKey);
    }

    public bool ClearSession(string? sessionKey)
    {
        if (SingleSessionMode || string.IsNullOrWhiteSpace(sessionKey))
        {
            _singleSession.ResetAll();
            return false;
        }
        if (_sessions.TryRemove(sessionKey, out var state))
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
        _singleSession.ResetAll();
        return count;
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
