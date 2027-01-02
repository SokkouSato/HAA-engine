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
            string digest;
            await using (var runtime = new EngineRuntime(ws.Root, assets, backend))
            await using (var server = new EnginePipeServer(runtime, pipeName))
            {
                server.Start();

                var (previewCode, previewJson) = await RunCliAsync(["preview", "--root", ws.Root, "--assets", assets, "--pipe", pipeName, "--draft", draftPath]);
                Assert.Equal(0, previewCode);
                var previewRes = JsonSerializer.Deserialize(previewJson, EngineJsonContext.Default.RunPreviewResult)!;
                digest = previewRes.Commitment!.ContentDigest;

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
            }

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

        runner.Add("PathHashing: BuildScheduleTaskName returns HAA_Schedule_<hash> matching BuildEnginePipeName", () =>
        {
            using var wsA = new TempWorkspace("haa_sched_a");
            using var wsB = new TempWorkspace("haa_sched_b");

            var pipeName = PathHashing.BuildEnginePipeName(wsA.Root);
            var scheduleName = PathHashing.BuildScheduleTaskName(wsA.Root);

            Assert.True(pipeName.StartsWith("HAA_ENGINE_", StringComparison.Ordinal), $"Unexpected pipe name: {pipeName}");
            Assert.True(scheduleName.StartsWith("HAA_Schedule_", StringComparison.Ordinal), $"Unexpected schedule name: {scheduleName}");

            var pipeHash = pipeName["HAA_ENGINE_".Length..];
            var scheduleHash = scheduleName["HAA_Schedule_".Length..];
            Assert.Equal(16, scheduleHash.Length);
            Assert.Equal(pipeHash, scheduleHash);
            Assert.True(scheduleHash.All(c => (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')), $"Expected 16 uppercase hex chars, got '{scheduleHash}'.");

            // Trailing directory separator must normalize to the exact same schedule task name.
            var withTrailingSep = wsA.Root + Path.DirectorySeparatorChar;
            Assert.Equal(scheduleName, PathHashing.BuildScheduleTaskName(withTrailingSep));

            // Distinct workspace roots must produce distinct schedule task names.
            var otherScheduleName = PathHashing.BuildScheduleTaskName(wsB.Root);
            Assert.NotEqual(scheduleName, otherScheduleName);

            // Slot-numbered overload returns HAA_Schedule_<hash>_<slotNumber> and rejects slotNumber <= 0.
            Assert.Equal($"{scheduleName}_1", PathHashing.BuildScheduleTaskName(wsA.Root, 1));
            Assert.Equal($"{scheduleName}_3", PathHashing.BuildScheduleTaskName(wsA.Root, 3));
            Assert.Equal($"{scheduleName}_2", PathHashing.BuildScheduleTaskName(withTrailingSep, 2));
            Assert.NotEqual(PathHashing.BuildScheduleTaskName(wsA.Root, 1), PathHashing.BuildScheduleTaskName(wsB.Root, 1));

            foreach (var invalidSlot in new[] { 0, -1, int.MinValue })
            {
                var threw = false;
                try
                {
                    PathHashing.BuildScheduleTaskName(wsA.Root, invalidSlot);
                }
                catch (ArgumentOutOfRangeException)
                {
                    threw = true;
                }
                Assert.True(threw, $"Expected ArgumentOutOfRangeException for slotNumber={invalidSlot}.");
            }
        });

        runner.Add("HaaConfigStore: missing-file handling, atomic save/load round-trip, and invalid profile name rejection", () =>
        {
            using var ws = new TempWorkspace("haa_cfg_store");
            var store = new HaaConfigStore(ws.Root);
            var expectedPath = Path.Combine(Path.GetFullPath(ws.Root), "data", "config.json");
            Assert.Equal(expectedPath, store.ConfigPath);

            // Missing file returns empty v1 config without creating config.json on disk.
            Assert.False(store.Exists);
            var empty = store.Load();
            Assert.Equal(HaaConfigStore.SupportedSchemaVersion, empty.SchemaVersion);
            Assert.Null(empty.DefaultProfile);
            Assert.NotNull(empty.Profiles);
            Assert.Equal(0, empty.Profiles!.Count);
            Assert.False(File.Exists(store.ConfigPath));

            // Save and reload full config via fresh store instance.
            var draft = ValidDraft(4);
            var daily = new HaaProfile(
                Name: "daily-farm",
                Description: "Daily coin farming routine",
                Tasks: draft.Tasks,
                Budget: draft.Budget,
                Policy: new RequestedExecutionPolicy(CloseController: true, StrictMode: true),
                DeviceId: "adb-127.0.0.1:5555",
                PlayerSpaceId: "main-space",
                LanguageCode: "zh_cn");

            var configToSave = new HaaConfig(
                SchemaVersion: 1,
                DefaultProfile: "daily-farm",
                Profiles: new Dictionary<string, HaaProfile>(StringComparer.Ordinal)
                {
                    ["daily-farm"] = daily
                });

            store.Save(configToSave);
            Assert.True(store.Exists);
            Assert.True(File.Exists(store.ConfigPath));

            var reloadedStore = new HaaConfigStore(ws.Root);
            var loaded = reloadedStore.Load();
            Assert.Equal(1, loaded.SchemaVersion);
            Assert.Equal("daily-farm", loaded.DefaultProfile);
            Assert.NotNull(loaded.Profiles);
            Assert.Equal(1, loaded.Profiles!.Count);
            Assert.True(loaded.Profiles.TryGetValue("daily-farm", out var loadedDaily));
            Assert.Equal("daily-farm", loadedDaily!.Name);
            Assert.Equal("Daily coin farming routine", loadedDaily.Description);
            Assert.Equal(1, loadedDaily.Tasks!.Count);
            Assert.Equal("Combat.Entry", loadedDaily.Tasks[0].TaskEntry);
            Assert.Equal(75, loadedDaily.Budget!.MaxSpentAp);
            Assert.Equal(4, loadedDaily.Budget.MaxRuns);
            Assert.False(loadedDaily.Budget.AllowPremium);
            Assert.True(loadedDaily.Policy!.CloseController);
            Assert.Equal("adb-127.0.0.1:5555", loadedDaily.DeviceId);
            Assert.Equal("main-space", loadedDaily.PlayerSpaceId);
            Assert.Equal("zh_cn", loadedDaily.LanguageCode);

            // Upsert a second profile and verify atomic update + removal.
            var eventProfile = new HaaProfile(Name: "event_2026.v1", Tasks: draft.Tasks, Budget: draft.Budget);
            reloadedStore.UpsertProfile(eventProfile, setAsDefault: true);
            Assert.True(reloadedStore.TryGetProfile(null, out var defaultFound, out var resolvedDefaultName));
            Assert.Equal("event_2026.v1", resolvedDefaultName);
            Assert.Equal("event_2026.v1", defaultFound!.Name);
            Assert.True(reloadedStore.RemoveProfile("event_2026.v1"));
            Assert.Null(reloadedStore.Load().DefaultProfile);

            // Reject invalid profile names (blank, whitespace, traversal, separators, control chars, shell chars).
            string?[] invalidNames =
            [
                null,
                "",
                "   ",
                " leading",
                "trailing ",
                "has space",
                ".",
                "..",
                "../escape",
                "a..b",
                "dir/sub",
                "dir\\sub",
                "bad\nname",
                "bad\rname",
                "bad\0name",
                "bad\tname",
                "name;whoami",
                "name&echo",
                "-starts-with-dash",
                new string('a', HaaConfigStore.MaxProfileNameLength + 1)
            ];

            foreach (var bad in invalidNames)
            {
                Assert.False(HaaConfigStore.IsValidProfileName(bad), $"Expected '{bad}' to be rejected as invalid profile name.");
                var threw = false;
                try
                {
                    reloadedStore.UpsertProfile(new HaaProfile(Name: bad ?? "", Tasks: draft.Tasks));
                }
                catch (ArgumentException)
                {
                    threw = true;
                }
                Assert.True(threw, $"Expected ArgumentException when saving invalid profile name '{bad}'.");
            }

            // Reject dangling defaultProfile that does not exist in Profiles.
            var danglingThrew = false;
            try
            {
                reloadedStore.Save(new HaaConfig(SchemaVersion: 1, DefaultProfile: "nonexistent", Profiles: new Dictionary<string, HaaProfile>()));
            }
            catch (ArgumentException)
            {
                danglingThrew = true;
            }
            Assert.True(danglingThrew, "Expected ArgumentException for dangling defaultProfile.");

            // Fail-closed when data/config.json contains literal JSON null.
            foreach (var nullContent in new[] { "null", "  null \n" })
            {
                File.WriteAllText(reloadedStore.ConfigPath, nullContent, new UTF8Encoding(false));
                var nullThrew = false;
                try
                {
                    reloadedStore.Load();
                }
                catch (InvalidDataException ex)
                {
                    Assert.Contains("must be an object, not null", ex.Message);
                    nullThrew = true;
                }
                Assert.True(nullThrew, $"Expected InvalidDataException when config.json contains '{nullContent.Trim()}'.");
            }
        });

        runner.Add("ProfileDraftBridge: compiles saved profiles into RunDraft and preserves RunPreviewService safety guards", () =>
        {
            using var ws = new TempWorkspace("haa_profile_bridge");
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var store = new HaaConfigStore(ws.Root);
            var previewService = new RunPreviewService(new CatalogLoader(), assets, rootDirectory: ws.Root);
            var bridge = new ProfileDraftBridge(store, previewService);

            // Empty store with no default profile throws InvalidOperationException.
            var noDefaultThrew = false;
            try
            {
                bridge.BuildDraft(null);
            }
            catch (InvalidOperationException)
            {
                noDefaultThrew = true;
            }
            Assert.True(noDefaultThrew, "Expected InvalidOperationException when no defaultProfile is configured.");

            var baseDraft = ValidDraft(3);
            store.UpsertProfile(new HaaProfile(
                Name: "daily",
                Description: "Safe daily profile",
                Tasks: baseDraft.Tasks,
                Budget: baseDraft.Budget,
                LanguageCode: "zh_cn"), setAsDefault: true);

            store.UpsertProfile(new HaaProfile(
                Name: "premium-forbidden",
                Tasks: baseDraft.Tasks,
                Budget: new RunBudget(MaxSpentAp: 50, MaxRuns: 2, AllowPremium: true)));

            store.UpsertProfile(new HaaProfile(
                Name: "unsafe-policy",
                Tasks: baseDraft.Tasks,
                Budget: baseDraft.Budget,
                Policy: new RequestedExecutionPolicy(
                    PreRunScript: "cmd /c calc",
                    PostRunScript: "powershell -c whoami",
                    RunProgram: true,
                    Shutdown: true,
                    CloseController: true,
                    StrictMode: true)));

            // Default profile resolves and previews cleanly.
            var defaultDraft = bridge.BuildDraft(null);
            Assert.Equal(1, defaultDraft.Tasks.Count);
            Assert.Contains("profile:daily", defaultDraft.Notes);
            var defaultPreview = previewService.Preview(defaultDraft);
            Assert.True(defaultPreview.Ok, "Default profile preview should succeed.");
            Assert.NotNull(defaultPreview.Commitment);
            Assert.False(defaultPreview.Commitment!.Budget.AllowPremium);

            // allowPremium=true profile is rejected with PREMIUM_SPEND_FORBIDDEN.
            var premiumPreview = bridge.PreviewProfile("premium-forbidden");
            Assert.False(premiumPreview.Ok);
            Assert.Null(premiumPreview.Commitment);
            Assert.True(
                premiumPreview.Errors.Any(e => e.Code == "PREMIUM_SPEND_FORBIDDEN"),
                "Expected PREMIUM_SPEND_FORBIDDEN error for profile with allowPremium=true.");

            // Unsafe policy fields are stripped and produce POLICY_FIELD_STRIPPED warnings.
            var policyPreview = bridge.PreviewProfile("unsafe-policy");
            Assert.True(policyPreview.Ok, "Profile with stripped policy fields should preview with warnings.");
            Assert.NotNull(policyPreview.Commitment);
            Assert.True(policyPreview.Commitment!.Policy.ScriptsStripped);
            var stripped = policyPreview.Commitment.Policy.StrippedFields;
            Assert.True(stripped.Contains("PreRunScript"), "PreRunScript must be stripped.");
            Assert.True(stripped.Contains("PostRunScript"), "PostRunScript must be stripped.");
            Assert.True(stripped.Contains("RunProgram"), "RunProgram must be stripped.");
            Assert.True(stripped.Contains("Shutdown"), "Shutdown must be stripped.");
            Assert.Equal(4, policyPreview.Warnings.Count(w => w.Code == "POLICY_FIELD_STRIPPED"));

            // Unknown profile throws KeyNotFoundException; invalid profile name throws ArgumentException.
            var missingThrew = false;
            try
            {
                bridge.BuildDraft("does-not-exist");
            }
            catch (KeyNotFoundException)
            {
                missingThrew = true;
            }
            Assert.True(missingThrew, "Expected KeyNotFoundException for unknown profile.");

            var invalidThrew = false;
            try
            {
                bridge.BuildDraft("../bad");
            }
            catch (ArgumentException)
            {
                invalidThrew = true;
            }
            Assert.True(invalidThrew, "Expected ArgumentException for invalid profile name.");
        });

        runner.AddAsync("EngineRuntime: wires ConfigStore and ProfileBridge for end-to-end profile preview and submit", async () =>
        {
            using var ws = new TempWorkspace("haa_rt_profile");
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);

            await using var runtime = new EngineRuntime(ws.Root, assets);
            Assert.NotNull(runtime.ConfigStore);
            Assert.NotNull(runtime.ProfileBridge);
            Assert.Equal(Path.Combine(Path.GetFullPath(ws.Root), "data", "config.json"), runtime.ConfigStore.ConfigPath);

            var draft = ValidDraft(2);
            runtime.ConfigStore.UpsertProfile(new HaaProfile(
                Name: "daily",
                Description: "Runtime wired profile",
                Tasks: draft.Tasks,
                Budget: draft.Budget), setAsDefault: true);

            var preview = runtime.ProfileBridge.PreviewProfile("daily");
            Assert.True(preview.Ok);
            Assert.NotNull(preview.Commitment);

            var submit = await runtime.Coordinator.SubmitAsync(
                new RunSubmitRequest(preview.Commitment!.ContentDigest, "runtime-profile-key-1", "test"));
            Assert.True(submit.Ok, $"Submit failed: {submit.ErrorCode} {submit.Message}");

            var terminal = await runtime.Coordinator.WaitForTerminalAsync(submit.IntentId!, TimeSpan.FromSeconds(5));
            Assert.NotNull(terminal);
            Assert.Equal(RunState.Succeeded, terminal!.State);
        });
    }
}
