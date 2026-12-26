using System.Text;
using System.Text.Json;
using Haa.Cli;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;

namespace Haa.Engine.Tests;

public static class PreviewPersistenceAndStandaloneSubmitTests
{
    private sealed class ControlledBackend : IExecutionBackend
    {
        public int ExecuteCount;
        public int ForceStopCount;
        public bool IgnoreGracefulCancel { get; set; }
        public TaskCompletionSource<bool> StartedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<BackendExecutionResult> CompleteSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<BackendExecutionResult> ExecuteAsync(
            ExecutionContextInfo context,
            CancellationToken gracefulCancellationToken)
        {
            Interlocked.Increment(ref ExecuteCount);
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

    private static RunDraft ValidDraft(int count = 3) => new(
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
        Budget: new RunBudget(MaxSpentAp: 75, MaxRuns: count, AllowPremium: false, MaxMiniPotions: 1, MaxHalfPotions: 2, MaxFullPotions: 0));

    private static string PreviewFilePath(string workspaceRoot, string digest)
    {
        var hex = digest["sha256:".Length..];
        return Path.Combine(workspaceRoot, "data", "execution", "previews", $"{hex}.json");
    }

    private static async Task<(int ExitCode, string Stdout)> RunCliAsync(string[] args)
    {
        var originalOut = Console.Out;
        var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            var code = await Haa.Cli.Program.Main(args);
            return (code, sw.ToString().Trim());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    public static void Register(TestRunner runner)
    {
        runner.AddAsync("PreviewPersistence: cross-runtime preview persistence loads on cache miss and completes Succeeded", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);

            string digest;
            await using (var runtime1 = new EngineRuntime(ws.Root, assets))
            {
                var preview = runtime1.Coordinator.Preview(ValidDraft(3));
                Assert.True(preview.Ok);
                Assert.NotNull(preview.Commitment);
                digest = preview.Commitment!.ContentDigest;
                Assert.True(File.Exists(PreviewFilePath(ws.Root, digest)), "Preview file must be persisted under data/execution/previews.");
            }

            // Fresh runtime with empty in-memory cache MUST load commitment from disk and succeed.
            await using (var runtime2 = new EngineRuntime(ws.Root, assets))
            {
                var submit = await runtime2.Coordinator.SubmitAsync(new RunSubmitRequest(digest, "cross-rt-key-1", "test"));
                Assert.True(submit.Ok, $"Submit failed: {submit.ErrorCode} {submit.Message}");
                Assert.NotNull(submit.IntentId);
                Assert.False(submit.IdempotentReplay);

                var terminal = await runtime2.Coordinator.WaitForTerminalAsync(submit.IntentId!, TimeSpan.FromSeconds(5));
                Assert.NotNull(terminal);
                Assert.Equal(RunState.Succeeded, terminal!.State);
            }
        });

        runner.AddAsync("PreviewPersistence: tampered preview file on disk is rejected with COMMITMENT_DIGEST_MISMATCH", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);

            string digestA;
            string digestB;
            await using (var runtime1 = new EngineRuntime(ws.Root, assets))
            {
                var pA = runtime1.Coordinator.Preview(ValidDraft(3));
                var pB = runtime1.Coordinator.Preview(ValidDraft(5));
                Assert.True(pA.Ok && pB.Ok);
                digestA = pA.Commitment!.ContentDigest;
                digestB = pB.Commitment!.ContentDigest;
            }

            // Case 1: Tamper with payload inside digestA's persisted file.
            var pathA = PreviewFilePath(ws.Root, digestA);
            var originalJsonA = File.ReadAllText(pathA, Encoding.UTF8);
            var tamperedJsonA = originalJsonA.Replace("\"maxRuns\":3", "\"maxRuns\":999", StringComparison.Ordinal);
            Assert.NotEqual(originalJsonA, tamperedJsonA);
            File.WriteAllText(pathA, tamperedJsonA, new UTF8Encoding(false));

            await using (var runtime2 = new EngineRuntime(ws.Root, assets))
            {
                var submit = await runtime2.Coordinator.SubmitAsync(new RunSubmitRequest(digestA, "tamper-key-1", "test"));
                Assert.False(submit.Ok);
                Assert.Equal("COMMITMENT_DIGEST_MISMATCH", submit.ErrorCode);
            }

            // Case 2: Swap digestA's file contents with a completely valid commitment for digestB.
            var pathB = PreviewFilePath(ws.Root, digestB);
            File.Copy(pathB, pathA, overwrite: true);

            await using (var runtime3 = new EngineRuntime(ws.Root, assets))
            {
                var submit = await runtime3.Coordinator.SubmitAsync(new RunSubmitRequest(digestA, "tamper-key-2", "test"));
                Assert.False(submit.Ok);
                Assert.Equal("COMMITMENT_DIGEST_MISMATCH", submit.ErrorCode);
            }
        });

        runner.AddAsync("PreviewPersistence: expired persisted preview returns PREVIEW_EXPIRED, allows idempotent replay, and prunes opportunistically", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var t0 = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

            string digest1;
            await using (var runtime1 = new EngineRuntime(ws.Root, assets))
            {
                var p1 = runtime1.Coordinator.Preview(ValidDraft(3), nowUtc: t0);
                Assert.True(p1.Ok);
                digest1 = p1.Commitment!.ContentDigest;
            }

            // Submit after 30-minute TTL with a new key -> PREVIEW_EXPIRED.
            await using (var runtime2 = new EngineRuntime(ws.Root, assets))
            {
                var expiredSubmit = await runtime2.Coordinator.SubmitAsync(
                    new RunSubmitRequest(digest1, "expired-fresh-key", "test"),
                    nowUtc: t0.AddMinutes(31));
                Assert.False(expiredSubmit.Ok);
                Assert.Equal("PREVIEW_EXPIRED", expiredSubmit.ErrorCode);
            }

            // Submit before expiry, then replay after expiry with same key -> idempotentReplay: true.
            await using (var runtime3 = new EngineRuntime(ws.Root, assets))
            {
                var validSubmit = await runtime3.Coordinator.SubmitAsync(
                    new RunSubmitRequest(digest1, "replay-after-expiry-key", "test"),
                    nowUtc: t0.AddMinutes(5));
                Assert.True(validSubmit.Ok);
                var terminal = await runtime3.Coordinator.WaitForTerminalAsync(validSubmit.IntentId!, TimeSpan.FromSeconds(5));
                Assert.Equal(RunState.Succeeded, terminal!.State);
            }

            await using (var runtime4 = new EngineRuntime(ws.Root, assets))
            {
                var replay = await runtime4.Coordinator.SubmitAsync(
                    new RunSubmitRequest(digest1, "replay-after-expiry-key", "test"),
                    nowUtc: t0.AddMinutes(45));
                Assert.True(replay.Ok);
                Assert.True(replay.IdempotentReplay);
                Assert.Equal(RunState.Succeeded, replay.State);

                // Creating a new preview at t0 + 45m opportunistically prunes the expired digest1 file.
                var p2 = runtime4.Coordinator.Preview(ValidDraft(4), nowUtc: t0.AddMinutes(45));
                Assert.True(p2.Ok);
                Assert.False(File.Exists(PreviewFilePath(ws.Root, digest1)), "Expired preview file should be pruned opportunistically.");
                Assert.True(File.Exists(PreviewFilePath(ws.Root, p2.Commitment!.ContentDigest)), "Fresh preview file must remain on disk.");
            }
        });

        runner.AddAsync("StandaloneCLI: haa preview -> haa submit completes Succeeded, supports idempotent replay, and leaves zero OUTCOME_UNKNOWN", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var draftPath = Path.Combine(ws.Root, "draft.json");
            File.WriteAllText(draftPath, JsonSerializer.Serialize(ValidDraft(2), EngineJsonContext.Default.RunDraft), new UTF8Encoding(false));

            var (previewCode, previewJson) = await RunCliAsync(["preview", "--root", ws.Root, "--assets", assets, "--draft", draftPath]);
            Assert.Equal(0, previewCode);
            var previewRes = JsonSerializer.Deserialize(previewJson, EngineJsonContext.Default.RunPreviewResult);
            Assert.NotNull(previewRes);
            Assert.True(previewRes!.Ok);
            var digest = previewRes.Commitment!.ContentDigest;

            var (submitCode, submitJson) = await RunCliAsync([
                "submit",
                "--root", ws.Root,
                "--assets", assets,
                "--digest", digest,
                "--key", "standalone-cli-key-1",
                "--backend", "dry-run",
                "--timeout", "10"
            ]);
            Assert.Equal(0, submitCode);
            var submitRes = JsonSerializer.Deserialize(submitJson, EngineJsonContext.Default.RunSubmitResult);
            Assert.NotNull(submitRes);
            Assert.True(submitRes!.Ok);
            Assert.False(submitRes.IdempotentReplay);
            Assert.Equal(RunState.Succeeded, submitRes.State);

            // Idempotent replay on second standalone submit invocation.
            var (replayCode, replayJson) = await RunCliAsync([
                "submit",
                "--root", ws.Root,
                "--assets", assets,
                "--digest", digest,
                "--key", "standalone-cli-key-1",
                "--backend", "dry-run"
            ]);
            Assert.Equal(0, replayCode);
            var replayRes = JsonSerializer.Deserialize(replayJson, EngineJsonContext.Default.RunSubmitResult);
            Assert.NotNull(replayRes);
            Assert.True(replayRes!.Ok);
            Assert.True(replayRes.IdempotentReplay);
            Assert.Equal(RunState.Succeeded, replayRes.State);
            Assert.Equal(submitRes.IntentId, replayRes.IntentId);

            // Verify haa state and haa events show terminal receipt and zero recovery anomalies.
            var (stateCode, stateJson) = await RunCliAsync(["state", "--root", ws.Root, "--assets", assets]);
            Assert.Equal(0, stateCode);
            var stateSnap = JsonSerializer.Deserialize(stateJson, EngineJsonContext.Default.EngineStateSnapshot);
            Assert.NotNull(stateSnap);
            var intentSummary = stateSnap!.RecentIntents.FirstOrDefault(i => i.IntentId == submitRes.IntentId);
            Assert.NotNull(intentSummary);
            Assert.Equal(RunState.Succeeded, intentSummary!.State);
            Assert.NotNull(intentSummary.Receipt);

            var (eventsCode, eventsJson) = await RunCliAsync(["events", "--root", ws.Root, "--assets", assets, "--intent", submitRes.IntentId!]);
            Assert.Equal(0, eventsCode);
            var eventsRes = JsonSerializer.Deserialize(eventsJson, EngineJsonContext.Default.EventsReadResult);
            Assert.NotNull(eventsRes);
            Assert.NotNull(eventsRes!.LatestReceipt);
            Assert.Equal(RunState.Succeeded, eventsRes.LatestReceipt!.TerminalState);
            Assert.False(eventsRes.Events.Any(e => e.ReasonCode is "OUTCOME_UNKNOWN" or "HOST_RESTARTED_BEFORE_DISPATCH"));
        });

        runner.AddAsync("StandaloneCLI: graceful Ctrl-C cancellation records terminal Stopped and zero OUTCOME_UNKNOWN on restart", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var backend = new ControlledBackend { IgnoreGracefulCancel = false };

            string intentId;
            await using (var runtime = new EngineRuntime(ws.Root, assets, backend))
            await using (var client = CliEngineClient.FromLocalRuntime(runtime))
            {
                var preview = await client.PreviewAsync(ValidDraft(3));
                Assert.True(preview.Ok);
                var submit = await client.SubmitAsync(new RunSubmitRequest(preview.Commitment!.ContentDigest, "ctrlc-key-1", "cli"));
                Assert.True(submit.Ok);
                intentId = submit.IntentId!;

                await backend.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

                using var interruptCts = new CancellationTokenSource();
                var waitTask = client.WaitForTerminalWithGracefulCancelAsync(
                    intentId,
                    timeout: TimeSpan.FromSeconds(30),
                    cancelOnInterrupt: true,
                    cancelOnTimeout: true,
                    interruptToken: interruptCts.Token);

                // Simulate Ctrl-C during standalone wait.
                interruptCts.Cancel();
                var outcome = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(outcome.Interrupted);
                Assert.False(outcome.TimedOut);
                Assert.NotNull(outcome.Intent);
                Assert.Equal(RunState.Stopped, outcome.Intent!.State);
                Assert.NotNull(outcome.Intent.Receipt);
                Assert.True(outcome.Intent.Receipt!.GracefulStopRequested);
                Assert.False(outcome.Intent.Receipt.ForceStopInvoked);
            }

            // Reopen fresh runtime and confirm ledger preserved Stopped with zero OUTCOME_UNKNOWN recovery.
            await using var runtimeAfter = new EngineRuntime(ws.Root, assets);
            var persisted = runtimeAfter.Coordinator.GetIntent(intentId);
            Assert.NotNull(persisted);
            Assert.Equal(RunState.Stopped, persisted!.State);
            Assert.NotEqual("OUTCOME_UNKNOWN", persisted.Receipt?.ReasonCode);
        });

        runner.AddAsync("StandaloneCLI: bounded timeout cancels standalone run cleanly without OUTCOME_UNKNOWN", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var backend = new ControlledBackend { IgnoreGracefulCancel = false };

            string intentId;
            await using (var runtime = new EngineRuntime(ws.Root, assets, backend))
            await using (var client = CliEngineClient.FromLocalRuntime(runtime))
            {
                var preview = await client.PreviewAsync(ValidDraft(3));
                var submit = await client.SubmitAsync(new RunSubmitRequest(preview.Commitment!.ContentDigest, "timeout-key-1", "cli"));
                Assert.True(submit.Ok);
                intentId = submit.IntentId!;

                await backend.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var outcome = await client.WaitForTerminalWithGracefulCancelAsync(
                    intentId,
                    timeout: TimeSpan.FromMilliseconds(80),
                    cancelOnInterrupt: true,
                    cancelOnTimeout: true,
                    interruptToken: CancellationToken.None);

                Assert.True(outcome.TimedOut);
                Assert.False(outcome.Interrupted);
                Assert.NotNull(outcome.Intent);
                Assert.Equal(RunState.Stopped, outcome.Intent!.State);
            }

            await using var runtimeAfter = new EngineRuntime(ws.Root, assets);
            var persisted = runtimeAfter.Coordinator.GetIntent(intentId);
            Assert.NotNull(persisted);
            Assert.Equal(RunState.Stopped, persisted!.State);
        });

        runner.AddAsync("PipeAttachedCLI: haa submit stays async Pending without --wait and waits for Succeeded with --wait", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var draftPath = Path.Combine(ws.Root, "draft.json");
            File.WriteAllText(draftPath, JsonSerializer.Serialize(ValidDraft(2), EngineJsonContext.Default.RunDraft), new UTF8Encoding(false));

            var pipeName = $"HAA_TEST_SUBMIT_{Guid.NewGuid():N}";
            var backend = new ControlledBackend();
            await using var runtime = new EngineRuntime(ws.Root, assets, backend);
            await using var server = new EnginePipeServer(runtime, pipeName);
            server.Start();

            var (previewCode, previewJson) = await RunCliAsync(["preview", "--root", ws.Root, "--assets", assets, "--pipe", pipeName, "--draft", draftPath]);
            Assert.Equal(0, previewCode);
            var previewRes = JsonSerializer.Deserialize(previewJson, EngineJsonContext.Default.RunPreviewResult)!;
            var digest = previewRes.Commitment!.ContentDigest;

            // Default pipe-attached submit (no --wait) returns immediately while backend is still blocked.
            var (asyncCode, asyncJson) = await RunCliAsync([
                "submit",
                "--root", ws.Root,
                "--pipe", pipeName,
                "--digest", digest,
                "--key", "pipe-async-key-1"
            ]);
            Assert.Equal(0, asyncCode);
            var asyncRes = JsonSerializer.Deserialize(asyncJson, EngineJsonContext.Default.RunSubmitResult)!;
            Assert.True(asyncRes.Ok);
            Assert.Equal(RunState.Pending, asyncRes.State);

            // Release backend so first run completes, then test --wait on a second dry-run server.
            await backend.StartedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            backend.CompleteSignal.TrySetResult(new BackendExecutionResult(true, false, "COMPLETED", "Done"));
            var firstTerminal = await runtime.Coordinator.WaitForTerminalAsync(asyncRes.IntentId!, TimeSpan.FromSeconds(5));
            Assert.Equal(RunState.Succeeded, firstTerminal!.State);

            var pipeName2 = $"HAA_TEST_SUBMIT_WAIT_{Guid.NewGuid():N}";
            await using var runtime2 = new EngineRuntime(ws.Root, assets);
            await using var server2 = new EnginePipeServer(runtime2, pipeName2);
            server2.Start();

            var (waitCode, waitJson) = await RunCliAsync([
                "submit",
                "--root", ws.Root,
                "--pipe", pipeName2,
                "--digest", digest,
                "--key", "pipe-wait-key-2",
                "--wait",
                "--timeout", "10"
            ]);
            Assert.Equal(0, waitCode);
            var waitRes = JsonSerializer.Deserialize(waitJson, EngineJsonContext.Default.RunSubmitResult)!;
            Assert.True(waitRes.Ok);
            Assert.Equal(RunState.Succeeded, waitRes.State);
        });

        runner.AddAsync("PreviewPersistence: idempotent replay succeeds even after expired preview file is pruned from disk", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var t0 = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

            string digest1;
            string intentId1;
            await using (var runtime1 = new EngineRuntime(ws.Root, assets))
            {
                var p1 = runtime1.Coordinator.Preview(ValidDraft(3), nowUtc: t0);
                Assert.True(p1.Ok);
                digest1 = p1.Commitment!.ContentDigest;

                var submit = await runtime1.Coordinator.SubmitAsync(
                    new RunSubmitRequest(digest1, "pruned-replay-key", "test"),
                    nowUtc: t0.AddMinutes(5));
                Assert.True(submit.Ok);
                intentId1 = submit.IntentId!;

                var terminal = await runtime1.Coordinator.WaitForTerminalAsync(intentId1, TimeSpan.FromSeconds(5));
                Assert.NotNull(terminal);
                Assert.Equal(RunState.Succeeded, terminal!.State);

                // Opportunistically prune the expired preview file from disk.
                var p2 = runtime1.Coordinator.Preview(ValidDraft(4), nowUtc: t0.AddMinutes(45));
                Assert.True(p2.Ok);
                Assert.False(File.Exists(PreviewFilePath(ws.Root, digest1)), "Expired preview file must be pruned from disk.");
            }

            // Fresh runtime with empty memory cache and pruned preview file must still replay idempotently.
            await using (var runtime2 = new EngineRuntime(ws.Root, assets))
            {
                var replay = await runtime2.Coordinator.SubmitAsync(
                    new RunSubmitRequest(digest1, "pruned-replay-key", "test"),
                    nowUtc: t0.AddMinutes(50));
                Assert.True(replay.Ok, $"Expected idempotent replay after prune, got {replay.ErrorCode}: {replay.Message}");
                Assert.True(replay.IdempotentReplay);
                Assert.Equal(intentId1, replay.IntentId);
                Assert.Equal(RunState.Succeeded, replay.State);

                // A brand-new idempotency key for the pruned digest still fails with PREVIEW_NOT_FOUND.
                var missing = await runtime2.Coordinator.SubmitAsync(
                    new RunSubmitRequest(digest1, "brand-new-key-after-prune", "test"),
                    nowUtc: t0.AddMinutes(50));
                Assert.False(missing.Ok);
                Assert.Equal("PREVIEW_NOT_FOUND", missing.ErrorCode);
            }
        });

        runner.Add("StandaloneCLI: BuildSubmitWaitOutput returns ok=false, WAIT_INTERRUPTED, and exit code 130 when interrupted", () =>
        {
            var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            var initial = new RunSubmitResult(
                Ok: true,
                ErrorCode: null,
                Message: "Run intent submitted.",
                IntentId: "run_interrupted_test",
                State: RunState.Pending,
                IdempotentReplay: false,
                ContentDigest: "sha256:" + new string('a', 64),
                CreatedAtUtc: now);

            var stoppedReceipt = new RunReceipt(
                IntentId: "run_interrupted_test",
                ContentDigest: initial.ContentDigest!,
                TerminalState: RunState.Stopped,
                StartedAtUtc: now,
                FinishedAtUtc: now.AddSeconds(1),
                ReasonCode: "GRACEFUL_STOPPED",
                Message: "Graceful stop observed.",
                GracefulStopRequested: true,
                ForceStopInvoked: false,
                Budget: new RunBudget());
            var stoppedSummary = new RunIntentSummary(
                "run_interrupted_test",
                initial.ContentDigest!,
                RunState.Stopped,
                now,
                now.AddSeconds(1),
                stoppedReceipt);

            var (standaloneOut, standaloneExit) = Haa.Cli.Program.BuildSubmitWaitOutput(
                initial,
                new SubmitWaitOutcome(stoppedSummary, TimedOut: false, Interrupted: true),
                waitTimeout: TimeSpan.FromSeconds(30));
            Assert.False(standaloneOut.Ok);
            Assert.Equal("WAIT_INTERRUPTED", standaloneOut.ErrorCode);
            Assert.Equal(RunState.Stopped, standaloneOut.State);
            Assert.Equal(130, standaloneExit);

            var (pipeOut, pipeExit) = Haa.Cli.Program.BuildSubmitWaitOutput(
                initial,
                new SubmitWaitOutcome(Intent: null, TimedOut: false, Interrupted: true),
                waitTimeout: null);
            Assert.False(pipeOut.Ok);
            Assert.Equal("WAIT_INTERRUPTED", pipeOut.ErrorCode);
            Assert.Equal(RunState.Pending, pipeOut.State);
            Assert.Equal(130, pipeExit);
        });
    }
}
