using Haa.Engine.Abstractions;

namespace Haa.Engine.Tests;

public static class CoordinatorAndLedgerTests
{
    private sealed class ControlledBackend : IExecutionBackend
    {
        public int ExecuteCount;
        public int ForceStopCount;
        public ExecutionContextInfo? LastContext;
        public bool IgnoreGracefulCancel { get; set; }
        public TaskCompletionSource<bool> StartedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<BackendExecutionResult> CompleteSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<BackendExecutionResult> ExecuteAsync(
            ExecutionContextInfo context,
            CancellationToken gracefulCancellationToken)
        {
            Interlocked.Increment(ref ExecuteCount);
            LastContext = context;
            StartedSignal.TrySetResult(true);

            if (IgnoreGracefulCancel)
            {
                return await CompleteSignal.Task;
            }

            using var reg = gracefulCancellationToken.Register(() =>
                CompleteSignal.TrySetResult(new BackendExecutionResult(false, true, "GRACEFUL_STOPPED", "Graceful stop observed.")));
            return await CompleteSignal.Task;
        }

        public Task ForceStopAsync(string intentId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref ForceStopCount);
            CompleteSignal.TrySetResult(new BackendExecutionResult(false, true, "FORCE_KILLED", "Force stop terminated backend."));
            return Task.CompletedTask;
        }
    }

    private static RunDraft ValidDraft(int count = 3, RunBudget? budget = null) => new(
        Tasks:
        [
            new TaskDraft("Combat.Entry", new Dictionary<string, OptionValue>
            {
                ["choose_stage_AP"] = new() { Value = "stage.coin.n3" },
                ["challenge_goal"] = new()
                {
                    Value = "challenge_count",
                    Children = new Dictionary<string, OptionValue>
                    {
                        ["challenge_goal_count_value"] = new()
                        {
                            Inputs = new Dictionary<string, string> { ["challenge_goal_value"] = count.ToString() }
                        }
                    }
                }
            })
        ],
        Budget: budget ?? new RunBudget(MaxSpentAp: 75, MaxRuns: count, AllowPremium: false, MaxMiniPotions: 1, MaxHalfPotions: 2, MaxFullPotions: 0));

    public static void Register(TestRunner runner)
    {
        runner.AddAsync("Coordinator: 6-way concurrent idempotency executes backend exactly once and rejects key conflict", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var backend = new ControlledBackend();
            await using var runtime = new EngineRuntime(ws.Root, assets, backend);

            var preview = runtime.Coordinator.Preview(ValidDraft(3));
            Assert.True(preview.Ok);
            var digest = preview.Commitment!.ContentDigest;

            // Fire 6 concurrent submits with the exact same idempotencyKey.
            var tasks = Enumerable.Range(0, 6)
                .Select(_ => runtime.Coordinator.SubmitAsync(new RunSubmitRequest(digest, "idem-6way-001", "test")))
                .ToArray();
            var results = await Task.WhenAll(tasks);

            Assert.True(results.All(r => r.Ok), "All 6 idempotent calls must succeed.");
            var uniqueIds = results.Select(r => r.IntentId).Distinct(StringComparer.Ordinal).ToList();
            Assert.Equal(1, uniqueIds.Count);
            Assert.Equal(1, results.Count(r => !r.IdempotentReplay));
            Assert.Equal(5, results.Count(r => r.IdempotentReplay));

            await backend.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            backend.CompleteSignal.TrySetResult(new BackendExecutionResult(true, false, "OK", "Done"));

            var terminal = await runtime.Coordinator.WaitForTerminalAsync(uniqueIds[0]!, TimeSpan.FromSeconds(5));
            Assert.NotNull(terminal);
            Assert.Equal(RunState.Succeeded, terminal!.State);
            Assert.Equal(1, backend.ExecuteCount);

            // Verify budget propagation to backend context and terminal receipt.
            Assert.NotNull(backend.LastContext);
            Assert.Equal(75, backend.LastContext!.Commitment.Budget.MaxSpentAp);
            Assert.Equal(2, terminal.Receipt!.Budget.MaxHalfPotions);
            Assert.False(terminal.Receipt.Budget.AllowPremium);

            // Different digest with same idempotency key MUST fail with IDEMPOTENCY_KEY_CONFLICT.
            var preview2 = runtime.Coordinator.Preview(ValidDraft(5));
            var conflict = await runtime.Coordinator.SubmitAsync(new RunSubmitRequest(preview2.Commitment!.ContentDigest, "idem-6way-001", "test"));
            Assert.False(conflict.Ok);
            Assert.Equal("IDEMPOTENCY_KEY_CONFLICT", conflict.ErrorCode);
        });

        runner.AddAsync("Coordinator: crash recovery transitions DispatchMarked/Running to OUTCOME_UNKNOWN and never auto-retries", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var backend1 = new ControlledBackend { IgnoreGracefulCancel = true };

            string intentId;
            {
                var runtime1 = new EngineRuntime(ws.Root, assets, backend1);
                var preview = runtime1.Coordinator.Preview(ValidDraft(2));
                var submit = await runtime1.Coordinator.SubmitAsync(new RunSubmitRequest(preview.Commitment!.ContentDigest, "crash-key-1"));
                Assert.True(submit.Ok);
                intentId = submit.IntentId!;

                // Wait until backend is actively running (DispatchMarked + Running persisted atomically).
                await backend1.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(File.Exists(runtime1.Ledger.LedgerPath));

                // Simulate abrupt host exit: release backend after shutdown cancellation so no terminal receipt is written.
                var disposeTask = runtime1.DisposeAsync().AsTask();
                backend1.CompleteSignal.TrySetResult(new BackendExecutionResult(true, false, "LATE", "Late"));
                await disposeTask;
            }

            // Reopen ledger on restart with a fresh backend: MUST transition to OutcomeUnknown and NEVER invoke backend2!
            var backend2 = new ControlledBackend();
            await using var runtime2 = new EngineRuntime(ws.Root, assets, backend2);

            var recovered = runtime2.Coordinator.GetIntent(intentId);
            Assert.NotNull(recovered);
            Assert.Equal(RunState.OutcomeUnknown, recovered!.State);
            Assert.NotNull(recovered.Receipt);
            Assert.Equal("OUTCOME_UNKNOWN", recovered.Receipt!.ReasonCode);
            Assert.Equal(0, backend2.ExecuteCount);
        });

        runner.AddAsync("Coordinator: two-stage stop preserves graceful cancel (force=false) and force kill (force=true)", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);

            // Stage 1: graceful cancel
            var gracefulBackend = new ControlledBackend { IgnoreGracefulCancel = false };
            await using (var runtime = new EngineRuntime(ws.Root, assets, gracefulBackend))
            {
                var p = runtime.Coordinator.Preview(ValidDraft(3));
                var s = await runtime.Coordinator.SubmitAsync(new RunSubmitRequest(p.Commitment!.ContentDigest, "stop-graceful"));
                await gracefulBackend.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var cancel = await runtime.Coordinator.CancelAsync(new RunCancelRequest(s.IntentId!, Force: false));
                Assert.True(cancel.Ok);
                var terminal = await runtime.Coordinator.WaitForTerminalAsync(s.IntentId!, TimeSpan.FromSeconds(5));
                Assert.Equal(RunState.Stopped, terminal!.State);
                Assert.True(terminal.Receipt!.GracefulStopRequested);
                Assert.False(terminal.Receipt.ForceStopInvoked);
                Assert.Equal(0, gracefulBackend.ForceStopCount);
            }

            // Stage 2: force kill on a stuck backend ignoring graceful cancellation
            var stuckBackend = new ControlledBackend { IgnoreGracefulCancel = true };
            await using (var runtime = new EngineRuntime(ws.Root, assets, stuckBackend))
            {
                var p = runtime.Coordinator.Preview(ValidDraft(3));
                var s = await runtime.Coordinator.SubmitAsync(new RunSubmitRequest(p.Commitment!.ContentDigest, "stop-force"));
                await stuckBackend.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var cancel1 = await runtime.Coordinator.CancelAsync(new RunCancelRequest(s.IntentId!, Force: false));
                Assert.True(cancel1.Ok);
                Assert.Equal(0, stuckBackend.ForceStopCount);

                var cancel2 = await runtime.Coordinator.CancelAsync(new RunCancelRequest(s.IntentId!, Force: true));
                Assert.True(cancel2.Ok);
                Assert.Equal(1, stuckBackend.ForceStopCount);

                var terminal = await runtime.Coordinator.WaitForTerminalAsync(s.IntentId!, TimeSpan.FromSeconds(5));
                Assert.Equal(RunState.Stopped, terminal!.State);
                Assert.True(terminal.Receipt!.ForceStopInvoked);
                Assert.Equal("FORCE_STOPPED", terminal.Receipt.ReasonCode);

                // Monotonic event cursor check
                var page1 = runtime.Coordinator.ReadEvents(new EventsReadRequest(AfterSeq: 0, Limit: 2, IntentId: s.IntentId));
                Assert.Equal(2, page1.Events.Count);
                Assert.True(page1.Events[1].Seq > page1.Events[0].Seq);
                var page2 = runtime.Coordinator.ReadEvents(new EventsReadRequest(AfterSeq: page1.NextAfterSeq, Limit: 50, IntentId: s.IntentId));
                Assert.True(page2.Events.All(e => e.Seq > page1.NextAfterSeq));
                Assert.NotNull(page2.LatestReceipt);
            }
        });
    }
}
