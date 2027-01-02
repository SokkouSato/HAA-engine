using System.Threading.Channels;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

public sealed class DryRunExecutionBackend : IExecutionBackend
{
    public TimeSpan StepDelay { get; set; } = TimeSpan.FromMilliseconds(20);

    public async Task<BackendExecutionResult> ExecuteAsync(
        ExecutionContextInfo context,
        CancellationToken gracefulCancellationToken)
    {
        try
        {
            if (StepDelay > TimeSpan.Zero)
                await Task.Delay(StepDelay, gracefulCancellationToken);
            return new BackendExecutionResult(
                Succeeded: true,
                Stopped: false,
                ReasonCode: "COMPLETED",
                Message: $"Executed {context.Commitment.Tasks.Count} compiled task(s).");
        }
        catch (OperationCanceledException)
        {
            return new BackendExecutionResult(
                Succeeded: false,
                Stopped: true,
                ReasonCode: "STOPPED_GRACEFULLY",
                Message: "Execution stopped after graceful cancellation.");
        }
    }

    public Task ForceStopAsync(string intentId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

/// <summary>
/// Serialized execution kernel coordinating preview commitments, idempotent submissions,
/// atomic DispatchMarked persistence before backend invocation, and two-stage stop.
/// </summary>
public sealed class RunCoordinator : IAsyncDisposable
{
    private readonly string _rootDirectory;
    private readonly RunPreviewService _previewService;
    private readonly ExecutionLedger _ledger;
    private readonly IExecutionBackend _backend;

    private readonly SemaphoreSlim _submitGate = new(1, 1);
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _workerTask;

    private readonly object _activeLock = new();
    private string? _activeIntentId;
    private CancellationTokenSource? _activeGracefulCts;
    private bool _activeGracefulRequested;
    private bool _activeForceInvoked;
    private int _disposed;

    public RunCoordinator(
        string rootDirectory,
        RunPreviewService previewService,
        ExecutionLedger ledger,
        IExecutionBackend? backend = null)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _previewService = previewService;
        _previewService.BindWorkspaceRoot(_rootDirectory);
        _ledger = ledger;
        _backend = backend ?? new DryRunExecutionBackend();
        _workerTask = _ledger.HasRunnerLease
            ? Task.Run(RunWorkerLoopAsync)
            : Task.CompletedTask;
    }

    public ExecutionLedger Ledger => _ledger;

    public RunPreviewResult Preview(RunDraft draft, DateTimeOffset? nowUtc = null)
        => _previewService.Preview(draft, nowUtc);

    public async Task<RunSubmitResult> SubmitAsync(
        RunSubmitRequest request,
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PreviewDigest))
        {
            return new RunSubmitResult(false, "INVALID_PREVIEW_DIGEST", "previewDigest is required.", null, null, false, null, null);
        }
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return new RunSubmitResult(false, "INVALID_IDEMPOTENCY_KEY", "idempotencyKey is required.", null, null, false, null, null);
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        await _submitGate.WaitAsync(cancellationToken);
        try
        {
            var requestedDigest = request.PreviewDigest.Trim();
            var idempotencyKey = request.IdempotencyKey.Trim();

            if (!_ledger.HasRunnerLease)
            {
                var existingWithoutLease = _ledger.FindByIdempotencyKey(idempotencyKey);
                if (existingWithoutLease is not null)
                {
                    if (string.Equals(existingWithoutLease.ContentDigest, requestedDigest, StringComparison.Ordinal))
                    {
                        return new RunSubmitResult(
                            Ok: true,
                            ErrorCode: null,
                            Message: "Idempotent replay of previously submitted run.",
                            IntentId: existingWithoutLease.IntentId,
                            State: existingWithoutLease.State,
                            IdempotentReplay: true,
                            ContentDigest: existingWithoutLease.ContentDigest,
                            CreatedAtUtc: existingWithoutLease.CreatedAtUtc);
                    }

                    return new RunSubmitResult(
                        Ok: false,
                        ErrorCode: "IDEMPOTENCY_KEY_CONFLICT",
                        Message: $"Idempotency key '{request.IdempotencyKey}' was already used with a different preview digest.",
                        IntentId: existingWithoutLease.IntentId,
                        State: existingWithoutLease.State,
                        IdempotentReplay: false,
                        ContentDigest: existingWithoutLease.ContentDigest,
                        CreatedAtUtc: existingWithoutLease.CreatedAtUtc);
                }

                return new RunSubmitResult(
                    Ok: false,
                    ErrorCode: "RUNNER_LEASE_UNAVAILABLE",
                    Message: "Execution host does not hold runner.lease; cannot accept new run intents without lease ownership.",
                    IntentId: null,
                    State: null,
                    IdempotentReplay: false,
                    ContentDigest: null,
                    CreatedAtUtc: null);
            }

            if (!_previewService.TryGetCommitment(requestedDigest, out var commitment))
            {
                var existing = _ledger.FindByIdempotencyKey(idempotencyKey);
                if (existing is not null &&
                    string.Equals(existing.ContentDigest, requestedDigest, StringComparison.Ordinal))
                {
                    return new RunSubmitResult(
                        Ok: true,
                        ErrorCode: null,
                        Message: "Idempotent replay of previously submitted run.",
                        IntentId: existing.IntentId,
                        State: existing.State,
                        IdempotentReplay: true,
                        ContentDigest: existing.ContentDigest,
                        CreatedAtUtc: existing.CreatedAtUtc);
                }

                return new RunSubmitResult(
                    Ok: false,
                    ErrorCode: "PREVIEW_NOT_FOUND",
                    Message: $"No compiled preview found for digest '{request.PreviewDigest}'. Run preview first.",
                    IntentId: null,
                    State: null,
                    IdempotentReplay: false,
                    ContentDigest: null,
                    CreatedAtUtc: null);
            }

            // Re-verify commitment digest integrity before ledger creation.
            var recomputed = RunPreviewService.ComputeCommitmentDigest(commitment);
            if (!string.Equals(recomputed, commitment.ContentDigest, StringComparison.Ordinal) ||
                !string.Equals(recomputed, requestedDigest, StringComparison.Ordinal))
            {
                return new RunSubmitResult(
                    Ok: false,
                    ErrorCode: "COMMITMENT_DIGEST_MISMATCH",
                    Message: "Compiled commitment digest failed integrity check.",
                    IntentId: null,
                    State: null,
                    IdempotentReplay: false,
                    ContentDigest: null,
                    CreatedAtUtc: null);
            }

            if (now > commitment.ExpiresAtUtc)
            {
                // Still allow idempotent replay of an already-submitted intent with the same key,
                // without inserting a zombie Pending record for a new idempotency key.
                var existingBeforeExpiry = _ledger.FindByIdempotencyKey(idempotencyKey);
                if (existingBeforeExpiry is not null &&
                    string.Equals(existingBeforeExpiry.ContentDigest, commitment.ContentDigest, StringComparison.Ordinal))
                {
                    return new RunSubmitResult(
                        Ok: true,
                        ErrorCode: null,
                        Message: "Idempotent replay of previously submitted run.",
                        IntentId: existingBeforeExpiry.IntentId,
                        State: existingBeforeExpiry.State,
                        IdempotentReplay: true,
                        ContentDigest: existingBeforeExpiry.ContentDigest,
                        CreatedAtUtc: existingBeforeExpiry.CreatedAtUtc);
                }

                return new RunSubmitResult(
                    Ok: false,
                    ErrorCode: "PREVIEW_EXPIRED",
                    Message: "Compiled preview has expired. Re-run preview to obtain a fresh digest.",
                    IntentId: null,
                    State: null,
                    IdempotentReplay: false,
                    ContentDigest: commitment.ContentDigest,
                    CreatedAtUtc: null);
            }

            var (created, conflict, record) = _ledger.TryCreateIdempotent(request.IdempotencyKey.Trim(), commitment, now);
            if (conflict)
            {
                return new RunSubmitResult(
                    Ok: false,
                    ErrorCode: "IDEMPOTENCY_KEY_CONFLICT",
                    Message: $"Idempotency key '{request.IdempotencyKey}' was already used with a different preview digest.",
                    IntentId: record?.IntentId,
                    State: record?.State,
                    IdempotentReplay: false,
                    ContentDigest: record?.ContentDigest,
                    CreatedAtUtc: record?.CreatedAtUtc);
            }

            if (created && record is not null)
            {
                await _queue.Writer.WriteAsync(record.IntentId, cancellationToken);
            }

            return new RunSubmitResult(
                Ok: true,
                ErrorCode: null,
                Message: created ? "Run intent submitted." : "Idempotent replay of existing run intent.",
                IntentId: record?.IntentId,
                State: record?.State,
                IdempotentReplay: !created,
                ContentDigest: record?.ContentDigest,
                CreatedAtUtc: record?.CreatedAtUtc);
        }
        finally
        {
            _submitGate.Release();
        }
    }

    public async Task<RunCancelResult> CancelAsync(
        RunCancelRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.IntentId))
        {
            return new RunCancelResult(false, "INVALID_INTENT_ID", "intentId is required.", null, null, request.Force);
        }

        var intentId = request.IntentId.Trim();
        var record = _ledger.GetIntent(intentId);
        if (record is null)
        {
            return new RunCancelResult(false, "INTENT_NOT_FOUND", $"Run intent '{intentId}' not found.", intentId, null, request.Force);
        }

        if (record.State.IsTerminal())
        {
            return new RunCancelResult(true, null, $"Run intent '{intentId}' is already in terminal state '{record.State}'.", intentId, record.State, request.Force);
        }

        var updated = _ledger.RecordCancelRequested(intentId, request.Force, DateTimeOffset.UtcNow);
        if (updated is not null && updated.State == RunState.Cancelled)
        {
            return new RunCancelResult(true, null, "Pending run cancelled before dispatch.", intentId, updated.State, request.Force);
        }

        CancellationTokenSource? ctsToCancel = null;
        var invokeForce = false;
        lock (_activeLock)
        {
            if (string.Equals(_activeIntentId, intentId, StringComparison.Ordinal))
            {
                if (request.Force)
                {
                    _activeForceInvoked = true;
                    invokeForce = true;
                }
                else
                {
                    _activeGracefulRequested = true;
                }
                ctsToCancel = _activeGracefulCts;
            }
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Run already finished.
            }
        }

        if (invokeForce)
        {
            await _backend.ForceStopAsync(intentId, cancellationToken);
        }

        var latest = _ledger.GetIntent(intentId);
        return new RunCancelResult(
            Ok: true,
            ErrorCode: null,
            Message: request.Force ? "Force stop invoked." : "Graceful cancellation requested.",
            IntentId: intentId,
            State: latest?.State ?? updated?.State,
            ForceRequested: request.Force);
    }

    public EventsReadResult ReadEvents(EventsReadRequest request)
        => _ledger.ReadEvents(request.AfterSeq, request.Limit, request.IntentId);

    public Task<EventsReadResult> ReadEventsAsync(EventsReadRequest request, CancellationToken cancellationToken = default)
        => _ledger.ReadEventsAsync(request.AfterSeq, request.Limit, request.IntentId, request.WaitTimeoutMs, cancellationToken);

    public RunIntentRecord? GetIntent(string intentId) => _ledger.GetIntent(intentId);

    public Task<RunIntentRecord?> WaitForTerminalAsync(string intentId, TimeSpan timeout)
        => WaitForTerminalAsync(intentId, timeout, CancellationToken.None);

    public async Task<RunIntentRecord?> WaitForTerminalAsync(
        string intentId,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? deadline = timeout.HasValue && timeout.Value != Timeout.InfiniteTimeSpan
            ? DateTimeOffset.UtcNow + timeout.Value
            : null;
        long afterSeq = 0;

        while (true)
        {
            var intent = _ledger.GetIntent(intentId);
            if (intent is not null && intent.State.IsTerminal())
                return intent;

            if (deadline.HasValue && DateTimeOffset.UtcNow >= deadline.Value)
                return intent;

            cancellationToken.ThrowIfCancellationRequested();

            var waitMs = deadline.HasValue
                ? (int)Math.Clamp(Math.Ceiling((deadline.Value - DateTimeOffset.UtcNow).TotalMilliseconds), 1, 5000)
                : 5000;

            var page = await _ledger
                .ReadEventsAsync(afterSeq, limit: 100, intentId: intentId, waitTimeoutMs: waitMs, cancellationToken)
                .ConfigureAwait(false);
            afterSeq = page.NextAfterSeq;

            while (page.HasMore)
            {
                cancellationToken.ThrowIfCancellationRequested();
                page = await _ledger
                    .ReadEventsAsync(afterSeq, limit: 100, intentId: intentId, waitTimeoutMs: 0, cancellationToken)
                    .ConfigureAwait(false);
                afterSeq = page.NextAfterSeq;
            }
        }
    }

    private async Task RunWorkerLoopAsync()
    {
        try
        {
            await foreach (var intentId in _queue.Reader.ReadAllAsync(_shutdownCts.Token))
            {
                await ExecuteSingleIntentAsync(intentId);
            }
        }
        catch (OperationCanceledException)
        {
            // Coordinator shutting down.
        }
    }

    private async Task ExecuteSingleIntentAsync(string intentId)
    {
        using var gracefulCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        lock (_activeLock)
        {
            _activeIntentId = intentId;
            _activeGracefulCts = gracefulCts;
            _activeGracefulRequested = false;
            _activeForceInvoked = false;
        }

        try
        {
            var dispatched = _ledger.TryMarkDispatched(intentId, DateTimeOffset.UtcNow);
            if (dispatched is null)
                return;

            // Re-verify commitment digest right before invoking backend.
            var recomputed = RunPreviewService.ComputeCommitmentDigest(dispatched.Commitment);
            if (!string.Equals(recomputed, dispatched.ContentDigest, StringComparison.Ordinal))
            {
                _ledger.CompleteTerminal(
                    intentId,
                    RunState.Failed,
                    "PLAN_STALE",
                    "Commitment digest verification failed immediately before execution.",
                    gracefulStopRequested: false,
                    forceStopInvoked: false,
                    DateTimeOffset.UtcNow);
                return;
            }

            if (_shutdownCts.IsCancellationRequested)
                return;

            bool preGraceful;
            bool preForce;
            lock (_activeLock)
            {
                preGraceful = _activeGracefulRequested;
                preForce = _activeForceInvoked;
            }

            if (preGraceful || preForce || gracefulCts.IsCancellationRequested)
            {
                _ledger.CompleteTerminal(
                    intentId,
                    RunState.Stopped,
                    preForce ? "FORCE_STOPPED" : "STOPPED_GRACEFULLY",
                    preForce ? "Execution force-stopped before backend invocation." : "Execution stopped gracefully before backend invocation.",
                    preGraceful,
                    preForce,
                    DateTimeOffset.UtcNow);
                return;
            }

            _ledger.TryMarkRunning(intentId, DateTimeOffset.UtcNow);

            var ctx = new ExecutionContextInfo(
                intentId,
                dispatched.Commitment,
                _rootDirectory,
                EmitEvent: evt => _ledger.AppendStageEvent(
                    evt.IntentId,
                    evt.EventType,
                    evt.ReasonCode,
                    evt.Message,
                    evt.OccurredAtUtc,
                    evt.Stage,
                    evt.TaskIndex));
            BackendExecutionResult result;
            try
            {
                result = await _backend.ExecuteAsync(ctx, gracefulCts.Token);
            }
            catch (OperationCanceledException) when (!_shutdownCts.IsCancellationRequested)
            {
                result = new BackendExecutionResult(
                    Succeeded: false,
                    Stopped: true,
                    ReasonCode: "STOPPED",
                    Message: "Run cancelled.");
            }
            catch (Exception ex)
            {
                result = new BackendExecutionResult(
                    Succeeded: false,
                    Stopped: false,
                    ReasonCode: "BACKEND_EXCEPTION",
                    Message: ex.Message);
            }

            if (_shutdownCts.IsCancellationRequested)
            {
                // Simulate ungraceful host shutdown without writing terminal state if shutdown was forced externally.
                return;
            }

            bool gracefulFlag;
            bool forceFlag;
            lock (_activeLock)
            {
                gracefulFlag = _activeGracefulRequested;
                forceFlag = _activeForceInvoked;
            }

            var terminalState = result.Succeeded
                ? RunState.Succeeded
                : (result.Stopped || gracefulFlag || forceFlag ? RunState.Stopped : RunState.Failed);

            var reasonCode = forceFlag && terminalState == RunState.Stopped
                ? "FORCE_STOPPED"
                : result.ReasonCode;

            _ledger.CompleteTerminal(
                intentId,
                terminalState,
                reasonCode,
                result.Message,
                gracefulFlag,
                forceFlag,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            lock (_activeLock)
            {
                if (string.Equals(_activeIntentId, intentId, StringComparison.Ordinal))
                {
                    _activeIntentId = null;
                    _activeGracefulCts = null;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _queue.Writer.TryComplete();
        _shutdownCts.Cancel();
        try
        {
            await _workerTask.ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown cancellation.
        }

        if (_backend is IAsyncDisposable asyncBackend)
        {
            try { await asyncBackend.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        else if (_backend is IDisposable disposableBackend)
        {
            try { disposableBackend.Dispose(); } catch { }
        }

        _shutdownCts.Dispose();
        _submitGate.Dispose();
    }
}
