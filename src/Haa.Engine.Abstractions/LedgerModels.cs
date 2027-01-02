namespace Haa.Engine.Abstractions;

public enum RunState
{
    Pending,
    DispatchMarked,
    Running,
    Succeeded,
    Failed,
    Stopped,
    OutcomeUnknown,
    Cancelled
}

public static class RunStateExtensions
{
    public static bool IsTerminal(this RunState state) => state is
        RunState.Succeeded or
        RunState.Failed or
        RunState.Stopped or
        RunState.OutcomeUnknown or
        RunState.Cancelled;
}

public sealed record RunReceipt(
    string IntentId,
    string ContentDigest,
    RunState TerminalState,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    string ReasonCode,
    string Message,
    bool GracefulStopRequested,
    bool ForceStopInvoked,
    RunBudget Budget);

public sealed record RunIntentRecord(
    string IntentId,
    string IdempotencyKey,
    string ContentDigest,
    RunState State,
    CompiledCommitment Commitment,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? DispatchedAtUtc,
    RunReceipt? Receipt);

public sealed record RunEventRecord(
    long Seq,
    string IntentId,
    string EventType,
    RunState State,
    string ReasonCode,
    string Message,
    DateTimeOffset OccurredAtUtc,
    string? Stage = null,
    int? TaskIndex = null);

public sealed class ExecutionLedgerDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string InstallInstanceId { get; set; } = "";
    public long LastEventSeq { get; set; }
    public List<RunIntentRecord> Intents { get; set; } = [];
    public Dictionary<string, string> IdempotencyIndex { get; set; } = new(StringComparer.Ordinal);
}

public sealed record EventsReadRequest(
    long AfterSeq = 0,
    int Limit = 100,
    string? IntentId = null,
    int WaitTimeoutMs = 0);

public sealed record EventsReadResult(
    IReadOnlyList<RunEventRecord> Events,
    long NextAfterSeq,
    bool HasMore,
    RunReceipt? LatestReceipt);
