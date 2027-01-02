using Haa.Cli;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;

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

        runner.AddAsync("C1: CancelAsync racing with DispatchMarked is never silently dropped (force=false and force=true)", async () =>
        {
            using var ws = new TempWorkspace("haa_c1_race");
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);

            for (var i = 0; i < 10; i++)
            {
                var force = (i % 2) == 1;
                var backend = new ControlledBackend { IgnoreGracefulCancel = force };
                await using var runtime = new EngineRuntime(ws.Root, assets, backend);
                var p = runtime.Coordinator.Preview(ValidDraft(2));
                Assert.True(p.Ok);

                var submit = await runtime.Coordinator.SubmitAsync(
                    new RunSubmitRequest(p.Commitment!.ContentDigest, $"c1-race-{i}", "test"));
                Assert.True(submit.Ok);
                var intentId = submit.IntentId!;

                // Cancel immediately without waiting for StartedSignal, racing DispatchMarked vs ExecuteAsync.
                var cancel = await runtime.Coordinator.CancelAsync(new RunCancelRequest(intentId, Force: force));
                Assert.True(cancel.Ok);

                var terminal = await runtime.Coordinator.WaitForTerminalAsync(intentId, TimeSpan.FromSeconds(5));
                Assert.NotNull(terminal);
                Assert.True(terminal!.State is RunState.Cancelled or RunState.Stopped,
                    $"Iteration {i} (force={force}): expected Cancelled or Stopped, got {terminal.State}.");
            }
        });

        runner.AddAsync("C3: events.read hides LatestReceipt while HasMore=true, CliEngineClient drains tail pages, and EngineEvent.Stage passes through", async () =>
        {
            using var ws = new TempWorkspace("haa_c3_events");
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var backend = new StageEmittingBackend();
            await using var runtime = new EngineRuntime(ws.Root, assets, backend);
            var pipeName = $"HAA_C3_TEST_{Guid.NewGuid():N}";
            await using var pipeServer = new EnginePipeServer(runtime, pipeName);
            pipeServer.Start();

            var p = runtime.Coordinator.Preview(ValidDraft(1));
            Assert.True(p.Ok);
            var submit = await runtime.Coordinator.SubmitAsync(
                new RunSubmitRequest(p.Commitment!.ContentDigest, "c3-events-key", "test"));
            Assert.True(submit.Ok);
            var intentId = submit.IntentId!;

            var terminal = await runtime.Coordinator.WaitForTerminalAsync(intentId, TimeSpan.FromSeconds(5));
            Assert.NotNull(terminal);
            Assert.Equal(RunState.Succeeded, terminal!.State);

            // Page 1 with limit=2 must have HasMore=true and LatestReceipt=null so consumers don't stop early.
            var page1 = runtime.Coordinator.ReadEvents(new EventsReadRequest(AfterSeq: 0, Limit: 2, IntentId: intentId));
            Assert.Equal(2, page1.Events.Count);
            Assert.True(page1.HasMore);
            Assert.Null(page1.LatestReceipt);

            // Drain remaining pages -> last page has HasMore=false and LatestReceipt!=null, plus preserved Stage.
            var allEvents = new List<RunEventRecord>(page1.Events);
            var cursor = page1.NextAfterSeq;
            EventsReadResult lastPage;
            do
            {
                lastPage = runtime.Coordinator.ReadEvents(new EventsReadRequest(AfterSeq: cursor, Limit: 2, IntentId: intentId));
                allEvents.AddRange(lastPage.Events);
                cursor = lastPage.NextAfterSeq;
            }
            while (lastPage.HasMore);

            Assert.False(lastPage.HasMore);
            Assert.NotNull(lastPage.LatestReceipt);
            Assert.True(allEvents.Any(e => e.EventType == "custom.stage" && e.Stage == "preflight" && e.TaskIndex == 0),
                "EngineEvent.Stage and EngineEvent.TaskIndex must be preserved on RunEventRecord.");

            // CliEngineClient.WaitForTerminalAsync over pipe must drain all pages cleanly.
            await using var cliClient = await CliEngineClient.ConnectOrCreateStandaloneAsync(ws.Root, pipeName: pipeName);
            var summary = await cliClient.WaitForTerminalAsync(intentId, TimeSpan.FromSeconds(5));
            Assert.NotNull(summary);
            Assert.Equal(RunState.Succeeded, summary!.State);
            Assert.NotNull(summary.Receipt);
        });

        runner.Add("ExecutionLedger: constructor failure on corrupt ledger.json cleans up runner lease and ActiveRunnerLeasePaths", () =>
        {
            using var ws = new TempWorkspace("haa_ledger_ctor_cleanup");
            var execDir = Path.Combine(ws.Root, "data", "execution");
            Directory.CreateDirectory(execDir);
            var ledgerPath = Path.Combine(execDir, "ledger.json");
            File.WriteAllText(ledgerPath, "{corrupt json without backup");

            var threw = false;
            try
            {
                using var _ = new ExecutionLedger(ws.Root);
            }
            catch (Exception)
            {
                threw = true;
            }
            Assert.True(threw, "Corrupt ledger.json without .bak must throw from ExecutionLedger constructor.");

            File.Delete(ledgerPath);
            using var recovered = new ExecutionLedger(ws.Root);
            Assert.True(recovered.HasRunnerLease,
                "Next ExecutionLedger(root) after constructor failure must acquire runner.lease cleanly.");
        });
    }

    private sealed class StageEmittingBackend : IExecutionBackend
    {
        public Task<BackendExecutionResult> ExecuteAsync(ExecutionContextInfo context, CancellationToken gracefulCancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            context.EmitEvent?.Invoke(new EngineEvent(context.IntentId, "custom.stage", "preflight", "STAGE_1", "step 1", now, TaskIndex: 0));
            context.EmitEvent?.Invoke(new EngineEvent(context.IntentId, "custom.stage", "running", "STAGE_2", "step 2", now.AddMilliseconds(1), TaskIndex: 0));
            context.EmitEvent?.Invoke(new EngineEvent(context.IntentId, "custom.stage", "teardown", "STAGE_3", "step 3", now.AddMilliseconds(2)));
            return Task.FromResult(new BackendExecutionResult(true, false, "COMPLETED", "All stages done."));
        }

        public Task ForceStopAsync(string intentId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
