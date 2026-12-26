using System.Text;
using System.Text.Json;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Single-writer atomic JSON execution ledger (`data/execution/ledger.json`)
/// with monotonic event log (`data/execution/events.jsonl`) and crash recovery.
/// </summary>
public sealed class ExecutionLedger
{
    private readonly object _lock = new();
    private readonly string _ledgerPath;
    private readonly string _eventsPath;
    private readonly ExecutionLedgerDocument _doc;
    private readonly List<RunEventRecord> _events = [];

    public ExecutionLedger(string rootDirectory)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var execDir = Path.Combine(fullRoot, "data", "execution");
        Directory.CreateDirectory(execDir);

        _ledgerPath = Path.Combine(execDir, "ledger.json");
        _eventsPath = Path.Combine(execDir, "events.jsonl");

        var installId = PathHashing.ComputeInstallPathHash(fullRoot);
        _doc = LoadOrInitialize(installId);
        LoadEvents();
        RecoverInterruptedRunsLocked();
    }

    public string LedgerPath => _ledgerPath;
    public string EventsPath => _eventsPath;

    public long LastEventSeq
    {
        get
        {
            lock (_lock) return _doc.LastEventSeq;
        }
    }

    public (bool Created, bool Conflict, RunIntentRecord? Record) TryCreateIdempotent(
        string idempotencyKey,
        CompiledCommitment commitment,
        DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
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
        {
            if (!_doc.IdempotencyIndex.TryGetValue(idempotencyKey, out var existingId))
                return null;
            return _doc.Intents.FirstOrDefault(i => string.Equals(i.IntentId, existingId, StringComparison.Ordinal));
        }
    }

    public RunIntentRecord? GetIntent(string intentId)
    {
        lock (_lock)
        {
            return _doc.Intents.FirstOrDefault(i => string.Equals(i.IntentId, intentId, StringComparison.Ordinal));
        }
    }

    public IReadOnlyList<RunIntentSummary> GetRecentIntents(int limit = 20)
    {
        lock (_lock)
        {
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
        {
            return _doc.Intents.FirstOrDefault(i =>
                i.State is RunState.DispatchMarked or RunState.Running);
        }
    }

    public LedgerDiagnosticSummary GetDiagnosticSummary(int recentReceiptLimit = 5, int recentErrorLimit = 10)
    {
        var receiptCap = Math.Clamp(recentReceiptLimit, 1, 50);
        var errorCap = Math.Clamp(recentErrorLimit, 1, 100);

        lock (_lock)
        {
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
        {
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
        {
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
        {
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
        DateTimeOffset occurredAtUtc)
    {
        lock (_lock)
        {
            var idx = FindIntentIndexLocked(intentId);
            if (idx < 0)
                return null;

            var current = _doc.Intents[idx];
            var evtType = string.IsNullOrWhiteSpace(eventType) ? "run.stage" : eventType.Trim();
            var reason = string.IsNullOrWhiteSpace(reasonCode) ? "STAGE_EVENT" : reasonCode.Trim();
            AppendEventLocked(intentId, evtType, current.State, reason, message ?? "", occurredAtUtc);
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
        {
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
            PersistLedgerLocked();
            return updated;
        }
    }

    public EventsReadResult ReadEvents(long afterSeq = 0, int limit = 100, string? intentId = null)
    {
        var boundedLimit = Math.Clamp(limit, 1, 1000);
        lock (_lock)
        {
            IEnumerable<RunEventRecord> query = _events.Where(e => e.Seq > afterSeq);
            if (!string.IsNullOrWhiteSpace(intentId))
                query = query.Where(e => string.Equals(e.IntentId, intentId, StringComparison.Ordinal));

            var matched = query.Take(boundedLimit + 1).ToList();
            var hasMore = matched.Count > boundedLimit;
            if (hasMore)
                matched.RemoveAt(matched.Count - 1);

            var nextSeq = matched.Count > 0 ? matched[^1].Seq : Math.Max(afterSeq, 0);

            RunReceipt? latestReceipt = null;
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

            return new EventsReadResult(matched, nextSeq, hasMore, latestReceipt);
        }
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
            var text = File.ReadAllText(_ledgerPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize(text, EngineJsonContext.Default.ExecutionLedgerDocument);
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

        foreach (var line in File.ReadLines(_eventsPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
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
        DateTimeOffset occurredAtUtc)
    {
        _doc.LastEventSeq++;
        var evt = new RunEventRecord(
            Seq: _doc.LastEventSeq,
            IntentId: intentId,
            EventType: eventType,
            State: state,
            ReasonCode: reasonCode,
            Message: message,
            OccurredAtUtc: occurredAtUtc);

        _events.Add(evt);
        var line = JsonSerializer.Serialize(evt, EngineJsonContext.Default.RunEventRecord) + "\n";
        File.AppendAllText(_eventsPath, line, new UTF8Encoding(false));
    }

    private void PersistLedgerLocked()
    {
        var json = JsonSerializer.Serialize(_doc, EngineJsonContext.Default.ExecutionLedgerDocument);
        AtomicFileWriter.WriteAllTextAtomic(_ledgerPath, json);
    }
}
