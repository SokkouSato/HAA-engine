using System.Text;
using System.Text.Json;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Single-writer atomic JSON execution ledger (`data/execution/ledger.json`)
/// with monotonic event log (`data/execution/events.jsonl`) and crash recovery.
/// </summary>
public sealed class ExecutionLedger : IDisposable
{
    private static readonly object RunnerLeaseRegistryLock = new();
    private static readonly HashSet<string> ActiveRunnerLeasePaths = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly object _lock = new();
    private readonly string _installId;
    private readonly string _ledgerPath;
    private readonly string _eventsPath;
    private readonly string _ledgerLockPath;
    private readonly string _runnerLeasePath;
    private readonly int _maxRetainedEvents;
    private readonly int _maxTerminalIntents;
    private readonly int _maxIdempotencyEntries;
    private ExecutionLedgerDocument _doc;
    private readonly List<RunEventRecord> _events = [];
    private readonly List<TaskCompletionSource<bool>> _eventWaiters = [];
    private FileStream? _runnerLeaseStream;
    private bool _ownsInProcessRunnerLease;
    private (DateTime LastWriteUtc, long Length) _lastDiskStamp;
    private (DateTime LastWriteUtc, long Length) _lastEventsDiskStamp;
    private int _eventsDiskLines;
    private bool _disposed;

    public ExecutionLedger(
        string rootDirectory,
        int maxRetainedEvents = 2000,
        int maxTerminalIntents = 200,
        int maxIdempotencyEntries = 500,
        bool recoverOnStartup = true)
    {
        if (maxRetainedEvents <= 0) throw new ArgumentOutOfRangeException(nameof(maxRetainedEvents));
        if (maxTerminalIntents <= 0) throw new ArgumentOutOfRangeException(nameof(maxTerminalIntents));
        if (maxIdempotencyEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxIdempotencyEntries));

        _maxRetainedEvents = maxRetainedEvents;
        _maxTerminalIntents = maxTerminalIntents;
        _maxIdempotencyEntries = maxIdempotencyEntries;

        var fullRoot = Path.GetFullPath(rootDirectory);
        var execDir = Path.Combine(fullRoot, "data", "execution");
        Directory.CreateDirectory(execDir);

        _ledgerPath = Path.Combine(execDir, "ledger.json");
        _eventsPath = Path.Combine(execDir, "events.jsonl");
        _ledgerLockPath = Path.Combine(execDir, "ledger.lock");
        _runnerLeasePath = Path.Combine(execDir, "runner.lease");
        _installId = PathHashing.ComputeInstallPathHash(fullRoot);

        if (recoverOnStartup)
        {
            var normalizedLeasePath = Path.GetFullPath(_runnerLeasePath);
            lock (RunnerLeaseRegistryLock)
            {
                if (ActiveRunnerLeasePaths.Add(normalizedLeasePath))
                {
                    try
                    {
                        _runnerLeaseStream = new FileStream(
                            _runnerLeasePath,
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.None);
                        _ownsInProcessRunnerLease = true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ActiveRunnerLeasePaths.Remove(normalizedLeasePath);
                        _runnerLeaseStream = null;
                        _ownsInProcessRunnerLease = false;
                    }
                }
            }
        }

        try
        {
            lock (_lock)
            using (WorkspaceFileLock.Acquire(_ledgerLockPath))
            {
                _doc = LoadOrInitialize(_installId);
                LoadEvents();
                if (recoverOnStartup && HasRunnerLease)
                    RecoverInterruptedRunsLocked();
                PruneLedgerLocked();
                _lastDiskStamp = GetFileStamp(_ledgerPath);
                _lastEventsDiskStamp = GetFileStamp(_eventsPath);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string LedgerPath => _ledgerPath;
    public string EventsPath => _eventsPath;
    public bool HasRunnerLease => _runnerLeaseStream is not null;

    public long LastEventSeq
    {
        get
        {
            lock (_lock)
            using (WorkspaceFileLock.Acquire(_ledgerLockPath))
            {
                ReloadIfChangedLocked();
                return _doc.LastEventSeq;
            }
        }
    }

    public (bool Created, bool Conflict, RunIntentRecord? Record) TryCreateIdempotent(
        string idempotencyKey,
        CompiledCommitment commitment,
        DateTimeOffset nowUtc)
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            if (_doc.IdempotencyIndex.TryGetValue(idempotencyKey, out var existingId))
            {
                var existing = _doc.Intents.FirstOrDefault(i => string.Equals(i.IntentId, existingId, StringComparison.Ordinal));
                if (existing is not null)
                {
                    if (!string.Equals(existing.ContentDigest, commitment.ContentDigest, StringComparison.Ordinal))
                        return (Created: false, Conflict: true, Record: existing);
                    return (Created: false, Conflict: false, Record: existing);
                }
            }

            var intentId = $"run_{Guid.NewGuid():N}";
            var record = new RunIntentRecord(
                IntentId: intentId,
                IdempotencyKey: idempotencyKey,
                ContentDigest: commitment.ContentDigest,
                State: RunState.Pending,
                Commitment: commitment,
                CreatedAtUtc: nowUtc,
                UpdatedAtUtc: nowUtc,
                DispatchedAtUtc: null,
                Receipt: null);

            _doc.Intents.Add(record);
            _doc.IdempotencyIndex[idempotencyKey] = intentId;
            AppendEventLocked(intentId, "run.submitted", RunState.Pending, "SUBMITTED", "Run intent accepted and queued.", nowUtc);
            PersistLedgerLocked();

            return (Created: true, Conflict: false, Record: record);
        }
    }

    public RunIntentRecord? FindByIdempotencyKey(string idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return null;

        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            if (!_doc.IdempotencyIndex.TryGetValue(idempotencyKey, out var existingId))
                return null;
            return _doc.Intents.FirstOrDefault(i => string.Equals(i.IntentId, existingId, StringComparison.Ordinal));
        }
    }

    public RunIntentRecord? GetIntent(string intentId)
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            return _doc.Intents.FirstOrDefault(i => string.Equals(i.IntentId, intentId, StringComparison.Ordinal));
        }
    }

    public IReadOnlyList<RunIntentSummary> GetRecentIntents(int limit = 20)
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            return _doc.Intents
                .OrderByDescending(i => i.CreatedAtUtc)
                .Take(Math.Max(1, limit))
                .Select(i => new RunIntentSummary(
                    i.IntentId,
                    i.ContentDigest,
                    i.State,
                    i.CreatedAtUtc,
                    i.UpdatedAtUtc,
                    i.Receipt))
                .ToList();
        }
    }

    public RunIntentRecord? GetActiveIntent()
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            return _doc.Intents.FirstOrDefault(i =>
                i.State is RunState.DispatchMarked or RunState.Running);
        }
    }

    public LedgerDiagnosticSummary GetDiagnosticSummary(int recentReceiptLimit = 5, int recentErrorLimit = 10)
    {
        var receiptCap = Math.Clamp(recentReceiptLimit, 1, 50);
        var errorCap = Math.Clamp(recentErrorLimit, 1, 100);

        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            var active = 0;
            var unknown = 0;
            var failed = 0;
            var succeeded = 0;
            var stopped = 0;
            var cancelled = 0;

            foreach (var intent in _doc.Intents)
            {
                switch (intent.State)
                {
                    case RunState.DispatchMarked:
                    case RunState.Running:
                        active++;
                        break;
                    case RunState.OutcomeUnknown:
                        unknown++;
                        break;
                    case RunState.Failed:
                        failed++;
                        break;
                    case RunState.Succeeded:
                        succeeded++;
                        break;
                    case RunState.Stopped:
                        stopped++;
                        break;
                    case RunState.Cancelled:
                        cancelled++;
                        break;
                }
            }

            var recentReceipts = _doc.Intents
                .Where(i => i.Receipt is not null)
                .Select(i => i.Receipt!)
                .OrderByDescending(r => r.FinishedAtUtc)
                .Take(receiptCap)
                .ToList();

            var recentErrors = _events
                .Where(IsDiagnosticErrorEvent)
                .OrderByDescending(e => e.Seq)
                .Take(errorCap)
                .ToList();

            return new LedgerDiagnosticSummary(
                TotalIntents: _doc.Intents.Count,
                ActiveCount: active,
                OutcomeUnknownCount: unknown,
                FailedCount: failed,
                SucceededCount: succeeded,
                StoppedCount: stopped,
                CancelledCount: cancelled,
                LastEventSeq: _doc.LastEventSeq,
                RecentTerminalReceipts: recentReceipts,
                RecentErrorEvents: recentErrors);
        }
    }

    private static bool IsDiagnosticErrorEvent(RunEventRecord evt)
    {
        if (evt.State is RunState.Failed or RunState.OutcomeUnknown)
            return true;

        if (evt.EventType.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            evt.EventType.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
            evt.EventType.Contains("stderr", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return evt.ReasonCode.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ||
               evt.ReasonCode.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
               evt.ReasonCode.Contains("UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
               evt.ReasonCode.Contains("TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
               evt.ReasonCode.Contains("NOT_FOUND", StringComparison.OrdinalIgnoreCase) ||
               evt.ReasonCode.Contains("OFFLINE", StringComparison.OrdinalIgnoreCase) ||
               evt.ReasonCode.Contains("FORBIDDEN", StringComparison.OrdinalIgnoreCase) ||
               evt.ReasonCode.Contains("BLOCKED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Atomically persists DispatchMarked BEFORE invoking any backend execution path.
    /// Returns null if the intent is no longer Pending (e.g., cancelled before dispatch).
    /// </summary>
    public RunIntentRecord? TryMarkDispatched(string intentId, DateTimeOffset nowUtc)
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            var idx = FindIntentIndexLocked(intentId);
            if (idx < 0) return null;

            var current = _doc.Intents[idx];
            if (current.State != RunState.Pending)
                return null;

            var updated = current with
            {
                State = RunState.DispatchMarked,
                DispatchedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };
            _doc.Intents[idx] = updated;
            AppendEventLocked(intentId, "run.dispatch_marked", RunState.DispatchMarked, "DISPATCH_MARKED", "Dispatch persisted atomically before backend invocation.", nowUtc);
            PersistLedgerLocked();
            return updated;
        }
    }

    public RunIntentRecord? TryMarkRunning(string intentId, DateTimeOffset nowUtc)
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            var idx = FindIntentIndexLocked(intentId);
            if (idx < 0) return null;

            var current = _doc.Intents[idx];
            if (current.State != RunState.DispatchMarked)
                return null;

            var updated = current with
            {
                State = RunState.Running,
                UpdatedAtUtc = nowUtc
            };
            _doc.Intents[idx] = updated;
            AppendEventLocked(intentId, "run.running", RunState.Running, "RUNNING", "Backend execution started.", nowUtc);
            PersistLedgerLocked();
            return updated;
        }
    }

    public RunIntentRecord? RecordCancelRequested(string intentId, bool force, DateTimeOffset nowUtc)
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            var idx = FindIntentIndexLocked(intentId);
            if (idx < 0) return null;

            var current = _doc.Intents[idx];
            if (current.State.IsTerminal())
                return current;

            if (current.State == RunState.Pending)
            {
                var receipt = new RunReceipt(
                    IntentId: current.IntentId,
                    ContentDigest: current.ContentDigest,
                    TerminalState: RunState.Cancelled,
                    StartedAtUtc: null,
                    FinishedAtUtc: nowUtc,
                    ReasonCode: "CANCELLED_BEFORE_DISPATCH",
                    Message: "Cancelled while pending before backend dispatch.",
                    GracefulStopRequested: !force,
                    ForceStopInvoked: force,
                    Budget: current.Commitment.Budget);

                var updated = current with
                {
                    State = RunState.Cancelled,
                    UpdatedAtUtc = nowUtc,
                    Receipt = receipt
                };
                _doc.Intents[idx] = updated;
                AppendEventLocked(intentId, "run.cancelled", RunState.Cancelled, receipt.ReasonCode, receipt.Message, nowUtc);
                PersistLedgerLocked();
                return updated;
            }

            AppendEventLocked(
                intentId,
                force ? "run.force_stop_requested" : "run.stop_requested",
                current.State,
                force ? "FORCE_STOP_REQUESTED" : "GRACEFUL_STOP_REQUESTED",
                force ? "Force stop requested for active run." : "Graceful cancellation requested for active run.",
                nowUtc);
            PersistLedgerLocked();
            return current;
        }
    }

    public RunEventRecord? AppendStageEvent(
        string intentId,
        string eventType,
        string reasonCode,
        string message,
        DateTimeOffset occurredAtUtc,
        string? stage = null,
        int? taskIndex = null)
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            var idx = FindIntentIndexLocked(intentId);
            if (idx < 0)
                return null;

            var current = _doc.Intents[idx];
            var evtType = string.IsNullOrWhiteSpace(eventType) ? "run.stage" : eventType.Trim();
            var reason = string.IsNullOrWhiteSpace(reasonCode) ? "STAGE_EVENT" : reasonCode.Trim();
            AppendEventLocked(intentId, evtType, current.State, reason, message ?? "", occurredAtUtc, stage, taskIndex);
            return _events[^1];
        }
    }

    public RunIntentRecord? CompleteTerminal(
        string intentId,
        RunState terminalState,
        string reasonCode,
        string message,
        bool gracefulStopRequested,
        bool forceStopInvoked,
        DateTimeOffset nowUtc)
    {
        if (!terminalState.IsTerminal())
            throw new ArgumentException($"State '{terminalState}' is not terminal.", nameof(terminalState));

        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            var idx = FindIntentIndexLocked(intentId);
            if (idx < 0) return null;

            var current = _doc.Intents[idx];
            if (current.State.IsTerminal())
                return current;

            var receipt = new RunReceipt(
                IntentId: current.IntentId,
                ContentDigest: current.ContentDigest,
                TerminalState: terminalState,
                StartedAtUtc: current.DispatchedAtUtc,
                FinishedAtUtc: nowUtc,
                ReasonCode: reasonCode,
                Message: message,
                GracefulStopRequested: gracefulStopRequested,
                ForceStopInvoked: forceStopInvoked,
                Budget: current.Commitment.Budget);

            var updated = current with
            {
                State = terminalState,
                UpdatedAtUtc = nowUtc,
                Receipt = receipt
            };
            _doc.Intents[idx] = updated;
            AppendEventLocked(intentId, "run.completed", terminalState, reasonCode, message, nowUtc);
            PruneLedgerLocked();
            PersistLedgerLocked();
            return updated;
        }
    }

    public async Task<EventsReadResult> ReadEventsAsync(
        long afterSeq = 0,
        int limit = 100,
        string? intentId = null,
        int waitTimeoutMs = 0,
        CancellationToken cancellationToken = default)
    {
        var immediate = ReadEvents(afterSeq, limit, intentId);
        if (waitTimeoutMs <= 0 || immediate.Events.Count > 0 ||
            (!string.IsNullOrWhiteSpace(intentId) && !immediate.HasMore && immediate.LatestReceipt is not null))
        {
            return immediate;
        }

        var boundedWaitMs = Math.Clamp(waitTimeoutMs, 1, 30_000);
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(boundedWaitMs);

        while (true)
        {
            TaskCompletionSource<bool> waiter;
            lock (_lock)
            using (WorkspaceFileLock.Acquire(_ledgerLockPath))
            {
                ReloadIfChangedLocked();
                var check = ReadEventsLocked(afterSeq, limit, intentId);
                if (check.Events.Count > 0 ||
                    (!string.IsNullOrWhiteSpace(intentId) && !check.HasMore && check.LatestReceipt is not null))
                {
                    return check;
                }

                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _eventWaiters.Add(waiter);
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                lock (_lock) { _eventWaiters.Remove(waiter); }
                return ReadEvents(afterSeq, limit, intentId);
            }

            try
            {
                await waiter.Task.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                lock (_lock) { _eventWaiters.Remove(waiter); }
                return ReadEvents(afterSeq, limit, intentId);
            }
            catch (OperationCanceledException)
            {
                lock (_lock) { _eventWaiters.Remove(waiter); }
                throw;
            }
        }
    }

    public EventsReadResult ReadEvents(long afterSeq = 0, int limit = 100, string? intentId = null)
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_ledgerLockPath))
        {
            ReloadIfChangedLocked();
            return ReadEventsLocked(afterSeq, limit, intentId);
        }
    }

    private EventsReadResult ReadEventsLocked(long afterSeq, int limit, string? intentId)
    {
        var boundedLimit = Math.Clamp(limit, 1, 1000);
        IEnumerable<RunEventRecord> query = _events.Where(e => e.Seq > afterSeq);
        if (!string.IsNullOrWhiteSpace(intentId))
            query = query.Where(e => string.Equals(e.IntentId, intentId, StringComparison.Ordinal));

        var matched = query.Take(boundedLimit + 1).ToList();
        var hasMore = matched.Count > boundedLimit;
        if (hasMore)
            matched.RemoveAt(matched.Count - 1);

        var nextSeq = matched.Count > 0 ? matched[^1].Seq : Math.Max(afterSeq, 0);

        RunReceipt? latestReceipt = null;
        if (!hasMore)
        {
            if (!string.IsNullOrWhiteSpace(intentId))
            {
                latestReceipt = _doc.Intents
                    .FirstOrDefault(i => string.Equals(i.IntentId, intentId, StringComparison.Ordinal))
                    ?.Receipt;
            }
            else
            {
                latestReceipt = _doc.Intents
                    .Where(i => i.Receipt is not null)
                    .OrderByDescending(i => i.Receipt!.FinishedAtUtc)
                    .FirstOrDefault()
                    ?.Receipt;
            }
        }

        return new EventsReadResult(matched, nextSeq, hasMore, latestReceipt);
    }

    private void RecoverInterruptedRunsLocked()
    {
        var now = DateTimeOffset.UtcNow;
        var modified = false;

        for (var i = 0; i < _doc.Intents.Count; i++)
        {
            var intent = _doc.Intents[i];
            if (intent.State is RunState.DispatchMarked or RunState.Running)
            {
                var receipt = new RunReceipt(
                    IntentId: intent.IntentId,
                    ContentDigest: intent.ContentDigest,
                    TerminalState: RunState.OutcomeUnknown,
                    StartedAtUtc: intent.DispatchedAtUtc,
                    FinishedAtUtc: now,
                    ReasonCode: "OUTCOME_UNKNOWN",
                    Message: $"Host restarted while run was in '{intent.State}'. Never auto-retried; verify in-game state manually.",
                    GracefulStopRequested: false,
                    ForceStopInvoked: false,
                    Budget: intent.Commitment.Budget);

                _doc.Intents[i] = intent with
                {
                    State = RunState.OutcomeUnknown,
                    UpdatedAtUtc = now,
                    Receipt = receipt
                };
                AppendEventLocked(intent.IntentId, "run.recovered", RunState.OutcomeUnknown, "OUTCOME_UNKNOWN", receipt.Message, now);
                modified = true;
            }
            else if (intent.State == RunState.Pending)
            {
                var receipt = new RunReceipt(
                    IntentId: intent.IntentId,
                    ContentDigest: intent.ContentDigest,
                    TerminalState: RunState.Cancelled,
                    StartedAtUtc: null,
                    FinishedAtUtc: now,
                    ReasonCode: "HOST_RESTARTED_BEFORE_DISPATCH",
                    Message: "Pending run was not dispatched before host restart and will not auto-start.",
                    GracefulStopRequested: false,
                    ForceStopInvoked: false,
                    Budget: intent.Commitment.Budget);

                _doc.Intents[i] = intent with
                {
                    State = RunState.Cancelled,
                    UpdatedAtUtc = now,
                    Receipt = receipt
                };
                AppendEventLocked(intent.IntentId, "run.recovered", RunState.Cancelled, receipt.ReasonCode, receipt.Message, now);
                modified = true;
            }
        }

        if (modified)
            PersistLedgerLocked();
    }

    private ExecutionLedgerDocument LoadOrInitialize(string installId)
    {
        if (File.Exists(_ledgerPath))
        {
            var parsed = AtomicFileReader.ReadJsonWithBackupFallback(_ledgerPath, EngineJsonContext.Default.ExecutionLedgerDocument);
            if (parsed is not null)
            {
                if (string.IsNullOrWhiteSpace(parsed.InstallInstanceId))
                    parsed.InstallInstanceId = installId;
                return parsed;
            }
        }

        return new ExecutionLedgerDocument
        {
            SchemaVersion = 1,
            InstallInstanceId = installId,
            LastEventSeq = 0
        };
    }

    private void LoadEvents()
    {
        if (!File.Exists(_eventsPath))
            return;

        var totalLines = 0;
        foreach (var line in File.ReadLines(_eventsPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            totalLines++;
            try
            {
                var evt = JsonSerializer.Deserialize(line, EngineJsonContext.Default.RunEventRecord);
                if (evt is not null)
                {
                    _events.Add(evt);
                    if (evt.Seq > _doc.LastEventSeq)
                        _doc.LastEventSeq = evt.Seq;
                }
            }
            catch
            {
                // Ignore truncated trailing line after power loss.
            }
        }

        _eventsDiskLines = totalLines;
        if (_events.Count > _maxRetainedEvents)
        {
            _events.RemoveRange(0, _events.Count - _maxRetainedEvents);
        }
        if (_eventsDiskLines > _maxRetainedEvents * 2)
        {
            CompactEventsFileLocked();
        }
    }

    private void PruneLedgerLocked()
    {
        // Never prune Pending, DispatchMarked, Running, or OutcomeUnknown intents.
        var prunableTerminal = _doc.Intents
            .Where(i => i.State is RunState.Succeeded or RunState.Failed or RunState.Stopped or RunState.Cancelled)
            .OrderBy(i => i.UpdatedAtUtc)
            .ThenBy(i => i.CreatedAtUtc)
            .ToList();

        if (prunableTerminal.Count > _maxTerminalIntents)
        {
            var dropCount = prunableTerminal.Count - _maxTerminalIntents;
            var dropIds = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < dropCount; i++)
                dropIds.Add(prunableTerminal[i].IntentId);

            _doc.Intents.RemoveAll(i => dropIds.Contains(i.IntentId));
        }

        var liveIds = new HashSet<string>(_doc.Intents.Select(i => i.IntentId), StringComparer.Ordinal);
        var staleKeys = _doc.IdempotencyIndex
            .Where(kv => !liveIds.Contains(kv.Value))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in staleKeys)
            _doc.IdempotencyIndex.Remove(k);

        if (_doc.IdempotencyIndex.Count > _maxIdempotencyEntries)
        {
            var protectedIds = new HashSet<string>(
                _doc.Intents
                    .Where(i => i.State is RunState.Pending or RunState.DispatchMarked or RunState.Running or RunState.OutcomeUnknown)
                    .Select(i => i.IntentId),
                StringComparer.Ordinal);
            var orderByIntent = _doc.Intents
                .Select((intent, idx) => (intent.IntentId, intent.CreatedAtUtc, idx))
                .ToDictionary(x => x.IntentId, x => (x.CreatedAtUtc, x.idx), StringComparer.Ordinal);

            var removable = _doc.IdempotencyIndex
                .Where(kv => !protectedIds.Contains(kv.Value))
                .OrderBy(kv => orderByIntent.TryGetValue(kv.Value, out var meta) ? meta.CreatedAtUtc : DateTimeOffset.MinValue)
                .ThenBy(kv => orderByIntent.TryGetValue(kv.Value, out var meta) ? meta.idx : 0)
                .Select(kv => kv.Key)
                .ToList();

            var toDrop = _doc.IdempotencyIndex.Count - _maxIdempotencyEntries;
            for (var i = 0; i < toDrop && i < removable.Count; i++)
                _doc.IdempotencyIndex.Remove(removable[i]);
        }
    }

    private void CompactEventsFileLocked()
    {
        var sb = new StringBuilder(_events.Count * 128);
        foreach (var evt in _events)
        {
            sb.Append(JsonSerializer.Serialize(evt, EngineJsonContext.Default.RunEventRecord));
            sb.Append('\n');
        }
        AtomicFileWriter.WriteAllTextAtomic(_eventsPath, sb.ToString());
        _eventsDiskLines = _events.Count;
    }

    private int FindIntentIndexLocked(string intentId)
    {
        for (var i = 0; i < _doc.Intents.Count; i++)
        {
            if (string.Equals(_doc.Intents[i].IntentId, intentId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private void AppendEventLocked(
        string intentId,
        string eventType,
        RunState state,
        string reasonCode,
        string message,
        DateTimeOffset occurredAtUtc,
        string? stage = null,
        int? taskIndex = null)
    {
        _doc.LastEventSeq++;
        var normalizedStage = string.IsNullOrWhiteSpace(stage) ? null : stage.Trim();
        var evt = new RunEventRecord(
            Seq: _doc.LastEventSeq,
            IntentId: intentId,
            EventType: eventType,
            State: state,
            ReasonCode: reasonCode,
            Message: message,
            OccurredAtUtc: occurredAtUtc,
            Stage: normalizedStage,
            TaskIndex: taskIndex);

        _events.Add(evt);
        if (_events.Count > _maxRetainedEvents)
            _events.RemoveRange(0, _events.Count - _maxRetainedEvents);

        _eventsDiskLines++;
        if (_eventsDiskLines > _maxRetainedEvents * 2)
        {
            CompactEventsFileLocked();
        }
        else
        {
            var line = JsonSerializer.Serialize(evt, EngineJsonContext.Default.RunEventRecord) + "\n";
            File.AppendAllText(_eventsPath, line, new UTF8Encoding(false));
        }
        _lastEventsDiskStamp = GetFileStamp(_eventsPath);

        if (_eventWaiters.Count > 0)
        {
            var waiters = _eventWaiters.ToArray();
            _eventWaiters.Clear();
            foreach (var waiter in waiters)
                waiter.TrySetResult(true);
        }
    }

    private void PersistLedgerLocked()
    {
        var json = JsonSerializer.Serialize(_doc, EngineJsonContext.Default.ExecutionLedgerDocument);
        AtomicFileWriter.WriteAllTextAtomic(_ledgerPath, json);
        _lastDiskStamp = GetFileStamp(_ledgerPath);
    }

    private void ReloadIfChangedLocked()
    {
        var ledgerStamp = GetFileStamp(_ledgerPath);
        if (ledgerStamp != _lastDiskStamp)
        {
            _doc = LoadOrInitialize(_installId);
            _lastDiskStamp = ledgerStamp;
        }

        var eventsStamp = GetFileStamp(_eventsPath);
        if (eventsStamp != _lastEventsDiskStamp)
        {
            _events.Clear();
            LoadEvents();
            _lastEventsDiskStamp = GetFileStamp(_eventsPath);
        }
        else if (_events.Count > 0 && _events[^1].Seq > _doc.LastEventSeq)
        {
            _doc.LastEventSeq = _events[^1].Seq;
        }
    }

    private static (DateTime LastWriteUtc, long Length) GetFileStamp(string path)
    {
        if (!File.Exists(path))
            return default;
        var info = new FileInfo(path);
        return (info.LastWriteTimeUtc, info.Length);
    }

    public void Dispose()
    {
        FileStream? lease;
        bool releaseRegistry;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            lease = _runnerLeaseStream;
            _runnerLeaseStream = null;
            releaseRegistry = _ownsInProcessRunnerLease;
            _ownsInProcessRunnerLease = false;
        }

        if (lease is not null)
        {
            try { lease.Dispose(); } catch { }
        }

        if (releaseRegistry)
        {
            var normalizedLeasePath = Path.GetFullPath(_runnerLeasePath);
            lock (RunnerLeaseRegistryLock)
            {
                ActiveRunnerLeasePaths.Remove(normalizedLeasePath);
            }
        }
    }
}
