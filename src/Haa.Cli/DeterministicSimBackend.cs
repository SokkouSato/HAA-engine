using System.Collections.Concurrent;
using Haa.Engine.Abstractions;

namespace Haa.Cli;

/// <summary>
/// Deterministic in-process simulation backend for agent dry-verification without MaaFramework or ADB.
/// Emits structured progress events (sim.preflight.ok, sim.task.start, sim.task.completed)
/// and honors cancellation within less than 20ms.
/// </summary>
public sealed class DeterministicSimBackend : IExecutionBackend
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRuns = new(StringComparer.Ordinal);

    public TimeSpan StepDelay { get; set; } = TimeSpan.FromMilliseconds(5);

    public async Task<BackendExecutionResult> ExecuteAsync(
        ExecutionContextInfo context,
        CancellationToken gracefulCancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        using var forceCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(gracefulCancellationToken, forceCts.Token);
        _activeRuns[context.IntentId] = forceCts;

        void Emit(string eventType, string stage, string reasonCode, string message, int? taskIndex = null)
        {
            var evt = new EngineEvent(
                IntentId: context.IntentId,
                EventType: eventType,
                Stage: stage,
                ReasonCode: reasonCode,
                Message: message,
                OccurredAtUtc: DateTimeOffset.UtcNow,
                TaskIndex: taskIndex);
            try { context.EmitEvent?.Invoke(evt); } catch { }
        }

        try
        {
            var ct = linkedCts.Token;
            if (ct.IsCancellationRequested)
                return StoppedResult(forceCts.IsCancellationRequested);

            if (context.Commitment.Budget.AllowPremium)
            {
                return new BackendExecutionResult(
                    Succeeded: false,
                    Stopped: false,
                    ReasonCode: "PREMIUM_SPEND_FORBIDDEN",
                    Message: "allowPremium=true is permanently forbidden.");
            }

            var tasks = context.Commitment.Tasks;
            Emit(
                "sim.preflight.ok",
                "preflight",
                "SIM_PREFLIGHT_OK",
                $"Deterministic simulation preflight ok for {tasks.Count} task(s) (digest={context.Commitment.ContentDigest}).");

            for (var i = 0; i < tasks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var task = tasks[i];
                Emit(
                    "sim.task.start",
                    "execute",
                    "SIM_TASK_START",
                    $"[{i + 1}/{tasks.Count}] Simulating task '{task.Entry}' ({task.Name}).",
                    taskIndex: i);

                if (StepDelay > TimeSpan.Zero)
                    await Task.Delay(StepDelay, ct).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                Emit(
                    "sim.task.completed",
                    "execute",
                    "SIM_TASK_COMPLETED",
                    $"[{i + 1}/{tasks.Count}] Simulated task '{task.Entry}' ({task.Name}) completed.",
                    taskIndex: i);
            }

            return new BackendExecutionResult(
                Succeeded: true,
                Stopped: false,
                ReasonCode: "COMPLETED",
                Message: $"Simulated {tasks.Count} compiled task(s) deterministically.");
        }
        catch (OperationCanceledException)
        {
            return StoppedResult(forceCts.IsCancellationRequested);
        }
        finally
        {
            _activeRuns.TryRemove(context.IntentId, out _);
        }
    }

    public Task ForceStopAsync(string intentId, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(intentId) && _activeRuns.TryGetValue(intentId.Trim(), out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        return Task.CompletedTask;
    }

    private static BackendExecutionResult StoppedResult(bool forced) => new(
        Succeeded: false,
        Stopped: true,
        ReasonCode: forced ? "FORCE_STOPPED" : "STOPPED_GRACEFULLY",
        Message: forced
            ? "Simulation stopped after force stop request."
            : "Simulation stopped after graceful cancellation.");
}
