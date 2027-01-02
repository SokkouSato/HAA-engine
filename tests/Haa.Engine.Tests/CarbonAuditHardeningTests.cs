using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Cli;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;
using Haa.Engine.Maa;

namespace Haa.Engine.Tests;

public static class CarbonAuditHardeningTests
{
    private sealed class StubAction(string name) : IMaaCustomAction
    {
        public string Name => name;
        public bool Run(IMaaActionContext context, MaaActionParam param) => true;
    }

    private sealed class FakeAdbEnv(params string[] paths) : IAdbEnvironment
    {
        public bool FileExists(string path) => paths.Contains(path, StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath) => paths;
    }

    private sealed class FakeAdbRunner(
        Func<string, IReadOnlyList<string>, AdbTextCommandResult> onText,
        Func<string, IReadOnlyList<string>, AdbBinaryCommandResult>? onBinary = null) : IAdbCommandRunner
    {
        public Task<AdbTextCommandResult> RunTextAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(onText(executablePath, arguments));

        public Task<AdbBinaryCommandResult> RunBinaryAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(onBinary?.Invoke(executablePath, arguments) ?? new AdbBinaryCommandResult(0, [], "", false));
    }

    public static void Register(TestRunner runner)
    {
        runner.Add("CarbonAudit P0-2 & P1-6: CatalogLoader override blocks exec/detach/Command/nested paths and exposes DefaultCases", TestCatalogOverrideHardeningAndDefaultCases);
        runner.AddAsync("CarbonAudit P0-3: ExecutionLedger runner lease, non-execution host flag, and external disk-stamp reload", TestExecutionLedgerMultiProcessLeaseAndReloadAsync);
        runner.Add("CarbonAudit P0-3 & P3-3: InventoryStore external disk reload and apMax folding into ap.UpperLimit", TestInventoryStoreReloadAndApMaxFolding);
        runner.Add("CarbonAudit P3-2: AtomicFileReader .bak recovery on 0-byte/corrupt JSON and fail-closed without .bak", TestAtomicFileReaderBackupRecovery);
        runner.AddAsync("CarbonAudit P1-4: Expired preview returns PREVIEW_EXPIRED with zero zombie intents created", TestExpiredPreviewZeroZombieAsync);
        runner.AddAsync("CarbonAudit P1-5: AdbDeviceProvider fails closed with AUTH_SCREEN_BLOCKED when focused window is empty", TestAdbFailClosedOnEmptyFocusAsync);
        runner.AddAsync("CarbonAudit P2-1: StdioRpcServer enforces PermissionPolicy forbidden keys across run.preview and plan.ap", TestStdioRpcForbiddenKeyEnforcementAsync);
        runner.Add("CarbonAudit P1-3: NativeMaaSessionAdapter defers pin release on re-registration and destroys tasker before controller", TestMaaLifetimeAndControllerTeardown);
        runner.Add("CarbonAudit P2-5: TaskDraft per-task MaxRuns/MaxSpentAp compiles strict per-stage limits and MaaBudgetPayload preserves tighter caps", TestPerTaskBudgetCompilationAndClamp);
        runner.Add("B1: TaskDraft with both MaxRuns & MaxSpentAp applies both, and MaaBudgetPayload preserves explicit maxRuns=0", TestBothTaskBudgetsAndZeroMaxRunsPreserved);
        runner.AddAsync("B2: host.ping fields, fail-closed --pipe & backend mismatch, runner.lease submit gate, and haa cancel non-host", TestHostPingFailClosedPipeAndLeaseAsync);
    }

    private static void TestCatalogOverrideHardeningAndDefaultCases()
    {
        var maliciousPatches = new[]
        {
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"exec":"cmd.exe"}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"detach":true}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"action":"Command","param":{}}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"type":"command"}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"template":{"template":"../../outside.png"}}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"model":"../secret.bin"}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"image":"/etc/passwd"}}}}}}}"""
        };

        foreach (var badPatch in maliciousPatches)
        {
            using var ws = new TempWorkspace("haa_ca_cat");
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var overridesDir = Path.Combine(ws.Root, "overrides");
            Directory.CreateDirectory(overridesDir);
            File.WriteAllText(Path.Combine(overridesDir, "malicious.patch.json"), badPatch);

            var loader = new CatalogLoader(ws.Root);
            var threw = false;
            try
            {
                _ = loader.Load(assets, "zh_cn", bypassCache: true, workspaceRoot: ws.Root);
            }
            catch (InvalidDataException)
            {
                threw = true;
            }
            Assert.True(threw, $"Expected InvalidDataException for override patch: {badPatch}");
        }

        // P1-6: DefaultCases wire parity in CatalogOptionSummary
        using var wsMulti = new TempWorkspace("haa_ca_dc");
        var multiAssets = CatalogAndCompilerTests.CreateSyntheticAssets(wsMulti.Root);
        var interfacePath = Path.Combine(multiAssets, "interface.json");
        var rootObj = JsonNode.Parse(File.ReadAllText(interfacePath))!.AsObject();
        rootObj["option"]!["multi_opt"] = new JsonObject
        {
            ["type"] = "checkbox",
            ["label"] = "Multi",
            ["default_case"] = new JsonArray("case_a", "case_b"),
            ["cases"] = new JsonArray(
                new JsonObject { ["name"] = "case_a" },
                new JsonObject { ["name"] = "case_b" })
        };
        File.WriteAllText(interfacePath, rootObj.ToJsonString());

        var doc = new CatalogLoader().Load(multiAssets, "zh_cn", bypassCache: true);
        var described = CatalogLoader.Describe(doc);
        Assert.NotNull(described.Options["challenge_goal"].DefaultCases);
        Assert.Equal(1, described.Options["challenge_goal"].DefaultCases!.Count);
        Assert.Equal("consume_ap", described.Options["challenge_goal"].DefaultCases![0]);

        Assert.NotNull(described.Options["multi_opt"].DefaultCases);
        Assert.Equal(2, described.Options["multi_opt"].DefaultCases!.Count);
        Assert.Equal("case_a", described.Options["multi_opt"].DefaultCases![0]);
        Assert.Equal("case_b", described.Options["multi_opt"].DefaultCases![1]);
    }

    private static async Task TestExecutionLedgerMultiProcessLeaseAndReloadAsync()
    {
        using var ws = new TempWorkspace("haa_ca_ledger");
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var commitment = new CompiledCommitment(
            PreviewId: "prv_ca_1",
            ContentDigest: "sha256:ca_ledger_digest",
            InterfaceVersion: "v1.0.22",
            LanguageCode: "zh_cn",
            DeviceId: "emu-1",
            PlayerSpaceId: "default",
            Tasks: [],
            Budget: new RunBudget(),
            Policy: new SanitizedExecutionPolicy(true, false, true, []),
            Warnings: [],
            CreatedAtUtc: now,
            ExpiresAtUtc: now.AddMinutes(30));

        string intentId;
        using (var hostLedger = new ExecutionLedger(ws.Root, recoverOnStartup: true))
        {
            Assert.True(hostLedger.HasRunnerLease, "Primary host ledger must acquire runner.lease.");
            var created = hostLedger.TryCreateIdempotent("ca-k1", commitment, now);
            Assert.True(created.Created);
            intentId = created.Record!.IntentId;
            Assert.NotNull(hostLedger.TryMarkDispatched(intentId, now.AddSeconds(1)));
            Assert.NotNull(hostLedger.TryMarkRunning(intentId, now.AddSeconds(2)));

            // Non-execution reader (recoverOnStartup: false) MUST NOT steal lease or flip Running -> OutcomeUnknown.
            using var readerLedger = new ExecutionLedger(ws.Root, recoverOnStartup: false);
            Assert.False(readerLedger.HasRunnerLease);
            var seenRunning = readerLedger.GetIntent(intentId);
            Assert.NotNull(seenRunning);
            Assert.Equal(RunState.Running, seenRunning!.State);

            // Second execution host while primary holds runner.lease MUST NOT acquire lease or clobber Running.
            using var secondHost = new ExecutionLedger(ws.Root, recoverOnStartup: true);
            Assert.False(secondHost.HasRunnerLease);
            Assert.Equal(RunState.Running, secondHost.GetIntent(intentId)!.State);

            // Primary finishes writing a stage event + terminal state; readerLedger reloads via disk stamp!
            hostLedger.AppendStageEvent(intentId, "run.stage", "STAGE_PROGRESS", "step 1", now.AddSeconds(3));
            var readEvents = await readerLedger.ReadEventsAsync(afterSeq: 0, limit: 50, intentId: intentId);
            Assert.True(readEvents.Events.Any(e => e.ReasonCode == "STAGE_PROGRESS"), "Reader must observe external events.jsonl write.");

            hostLedger.CompleteTerminal(intentId, RunState.Succeeded, "COMPLETED", "done", false, false, now.AddSeconds(4));
            var afterFinish = readerLedger.GetIntent(intentId);
            Assert.NotNull(afterFinish);
            Assert.Equal(RunState.Succeeded, afterFinish!.State);
        }

        // Simulate crash with active Running intent, then reopen after runner.lease released -> recovers to OutcomeUnknown.
        using (var crashWriter = new ExecutionLedger(ws.Root, recoverOnStartup: true))
        {
            var c2 = crashWriter.TryCreateIdempotent("ca-k2", commitment, now.AddMinutes(1));
            Assert.NotNull(crashWriter.TryMarkDispatched(c2.Record!.IntentId, now.AddMinutes(1).AddSeconds(1)));
            intentId = c2.Record.IntentId;
        }

        using (var recoveredHost = new ExecutionLedger(ws.Root, recoverOnStartup: true))
        {
            Assert.True(recoveredHost.HasRunnerLease);
            var rec = recoveredHost.GetIntent(intentId);
            Assert.NotNull(rec);
            Assert.Equal(RunState.OutcomeUnknown, rec!.State);
        }
    }

    private static void TestInventoryStoreReloadAndApMaxFolding()
    {
        using var ws = new TempWorkspace("haa_ca_inv");
        var storeA = new InventoryStore(ws.Root);
        var storeB = new InventoryStore(ws.Root);
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        var snap = new InventorySnapshotV1(
            SchemaVersion: 1,
            EventId: "evt-apmax-1",
            CapturedAtUtc: now.AddMinutes(-1),
            Source: "haa-mitm-reader",
            PlayerSpaceId: "ps-1",
            Scope: "full",
            Resources: new Dictionary<string, InventoryResourceValue?>
            {
                ["ap"] = new(72, null, now.AddMinutes(-1)),
                ["apMax"] = new(135, null, now.AddMinutes(-1))
            },
            Items: new Dictionary<string, InventoryItemEntry>
            {
                ["1001"] = new(10, "Seed", "mat", now.AddMinutes(-1))
            });

        var res = storeA.Import(snap, now);
        Assert.True(res.Ok, res.Message);

        // P3-3: apMax folded into ap.UpperLimit
        var spaceA = storeA.GetPlayerSpace("ps-1")!;
        Assert.Equal(72L, spaceA.Resources["ap"].Value.Value);
        Assert.Equal(135L, spaceA.Resources["ap"].Value.UpperLimit);

        // P0-3: storeB observes storeA's update automatically via disk-stamp reload
        var qB = storeB.Query(new InventoryQueryRequest(PlayerSpaceId: "ps-1"));
        Assert.True(qB.Ok);
        Assert.Equal(1, qB.ReturnedItemCount);
        var apResource = qB.Spaces[0].Resources.Single(r => r.Key == "ap");
        Assert.Equal(72L, apResource.Value);
        Assert.Equal(135L, apResource.UpperLimit);
    }

    private static void TestAtomicFileReaderBackupRecovery()
    {
        using var ws = new TempWorkspace("haa_ca_bak");
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        // 1. ExecutionLedger: primary -> .bak via 2nd write, then corrupt primary -> loads .bak cleanly
        var commitment = new CompiledCommitment(
            "prv_bak", "sha256:bak", "v1", "zh_cn", "emu", "p1", [],
            new RunBudget(), new SanitizedExecutionPolicy(true, false, true, []), [], now, now.AddMinutes(30));
        string ledgerPath;
        using (var ledger = new ExecutionLedger(ws.Root, recoverOnStartup: false))
        {
            ledgerPath = ledger.LedgerPath;
            var r1 = ledger.TryCreateIdempotent("bak-k1", commitment, now);
            Assert.True(r1.Created);
            // Second write rotates first snapshot into ledger.json.bak
            ledger.CompleteTerminal(r1.Record!.IntentId, RunState.Succeeded, "OK", "ok", false, false, now.AddSeconds(1));
        }

        Assert.True(File.Exists(ledgerPath + ".bak"));
        File.WriteAllText(ledgerPath, "{corrupt json", new UTF8Encoding(false));
        using (var recoveredLedger = new ExecutionLedger(ws.Root, recoverOnStartup: false))
        {
            Assert.NotNull(recoveredLedger.FindByIdempotencyKey("bak-k1"));
        }

        File.WriteAllBytes(ledgerPath, []);
        using (var recoveredZeroLedger = new ExecutionLedger(ws.Root, recoverOnStartup: false))
        {
            Assert.NotNull(recoveredZeroLedger.FindByIdempotencyKey("bak-k1"));
        }

        // 2. InventoryStore: 2 writes create .bak, corrupt primary recovers from .bak
        var invStore = new InventoryStore(ws.Root);
        Assert.True(invStore.Import(new InventorySnapshotV1(1, "inv-1", now, "test", "p1", "partial",
            Items: new Dictionary<string, InventoryItemEntry> { ["1"] = new(5, "A", "m", now) }), now).Ok);
        Assert.True(invStore.Import(new InventorySnapshotV1(1, "inv-2", now.AddSeconds(1), "test", "p1", "partial",
            Items: new Dictionary<string, InventoryItemEntry> { ["2"] = new(6, "B", "m", now.AddSeconds(1)) }), now.AddSeconds(2)).Ok);
        Assert.True(File.Exists(invStore.StorePath + ".bak"));
        File.WriteAllText(invStore.StorePath, "   \n  ", new UTF8Encoding(false));
        var invRecovered = new InventoryStore(ws.Root);
        Assert.NotNull(invRecovered.GetPlayerSpace("p1"));

        // 3. HaaConfigStore: 2 writes create .bak, corrupt primary recovers from .bak; without .bak throws JsonException
        var cfgStore = new HaaConfigStore(ws.Root);
        var p1 = new HaaProfile("p1", Tasks: [new TaskDraft("Combat.Entry")]);
        cfgStore.UpsertProfile(p1, setAsDefault: true);
        cfgStore.UpsertProfile(new HaaProfile("p2", Tasks: [new TaskDraft("Combat.Entry")]));
        Assert.True(File.Exists(cfgStore.ConfigPath + ".bak"));
        File.WriteAllText(cfgStore.ConfigPath, "{bad", new UTF8Encoding(false));
        var cfgRecovered = new HaaConfigStore(ws.Root).Load();
        Assert.Equal("p1", cfgRecovered.DefaultProfile);

        // Remove .bak and verify corrupt JSON still fails closed
        File.Delete(cfgStore.ConfigPath + ".bak");
        var threw = false;
        try { _ = new HaaConfigStore(ws.Root).Load(); }
        catch (JsonException) { threw = true; }
        Assert.True(threw, "Expected JsonException when config.json is corrupt and no .bak exists.");
    }

    private static async Task TestExpiredPreviewZeroZombieAsync()
    {
        using var ws = new TempWorkspace("haa_ca_exp");
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
        var t0 = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

        await using var runtime = new EngineRuntime(ws.Root, assets);
        var draft = new RunDraft(
            Tasks: [new TaskDraft("Combat.Entry", new Dictionary<string, OptionValue>
            {
                ["choose_stage_AP"] = new() { Value = "stage.coin.n3" }
            })],
            Budget: new RunBudget(MaxSpentAp: 50, MaxRuns: 2));
        var preview = runtime.Coordinator.Preview(draft, nowUtc: t0);
        Assert.True(preview.Ok);
        var digest = preview.Commitment!.ContentDigest;

        var expiredRes = await runtime.Coordinator.SubmitAsync(
            new RunSubmitRequest(digest, "zombie-check-key", "test"),
            nowUtc: t0.AddMinutes(31));
        Assert.False(expiredRes.Ok);
        Assert.Equal("PREVIEW_EXPIRED", expiredRes.ErrorCode);
        Assert.Null(runtime.Ledger.FindByIdempotencyKey("zombie-check-key"));
        Assert.Equal(0, runtime.Ledger.GetRecentIntents(10).Count);
    }

    private static async Task TestAdbFailClosedOnEmptyFocusAsync()
    {
        var screencapInvoked = false;
        var runnerMock = new FakeAdbRunner(
            onText: (_, args) =>
            {
                var cmd = string.Join(" ", args);
                if (cmd == "devices -l")
                    return new AdbTextCommandResult(0, "List of devices attached\nemulator-5554 device model:MuMu\n", "", false);
                return new AdbTextCommandResult(0, "", "", false);
            },
            onBinary: (_, _) =>
            {
                screencapInvoked = true;
                return new AdbBinaryCommandResult(0, [], "", false);
            });

        var provider = new AdbDeviceProvider(runner: runnerMock, env: new FakeAdbEnv(@"C:\mock\adb.exe"));
        var res = await provider.CaptureScreenAsync("emulator-5554", "inspect");
        Assert.False(res.Ok);
        Assert.Equal("AUTH_SCREEN_BLOCKED", res.ErrorCode);
        Assert.False(screencapInvoked, "screencap must NOT run when dumpsys fails to verify focused window.");
    }

    private static async Task TestStdioRpcForbiddenKeyEnforcementAsync()
    {
        using var ws = new TempWorkspace("haa_ca_rpc");
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
        await using var runtime = new EngineRuntime(ws.Root, assets);
        await using var client = CliEngineClient.FromLocalRuntime(runtime);

        var lines = string.Join("\n",
        [
            """{"jsonrpc":"2.0","id":1,"method":"run.preview","params":{"draft":{"tasks":[{"taskEntry":"Combat.Entry"}],"policy":{"auth_key":"secret"}}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"plan.ap","params":{"currentAp":50,"maxAp":120,"pre_run_script":"calc.exe"}}""",
            """{"jsonrpc":"2.0","id":3,"method":"catalog.describe","params":{"allowPremium":true}}""",
            """{"jsonrpc":"2.0","id":4,"method":"host.ping","params":{"shutdown":true}}"""
        ]) + "\n";

        var output = new StringWriter();
        var server = new StdioRpcServer(client, new PermissionPolicy(AllowRun: true, AllowConfigWrite: true, AllowScreen: true), TextWriter.Null);
        await server.RunAsync(new StringReader(lines), output);

        var byId = output.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToDictionary(o => o["id"]!.GetValue<int>(), o => o);

        foreach (var id in new[] { 1, 2, 3, 4 })
        {
            Assert.NotNull(byId[id]["error"]);
            Assert.Equal("PERMANENTLY_FORBIDDEN", byId[id]["error"]!["errorCode"]!.GetValue<string>());
        }
    }

    private static void TestMaaLifetimeAndControllerTeardown()
    {
        var reg1 = new MaaCustomHandlerRegistry();
        reg1.RegisterAction(new StubAction("ActA"));
        var reg2 = new MaaCustomHandlerRegistry();
        reg2.RegisterAction(new StubAction("ActB"));

        var trace = new List<string>();
        var bindings = new List<MaaNativeCustomHandlerBinding>();

        var ops = new NativeMaaSessionAdapter.NativeTeardownOps
        {
            TaskerPostStop = _ => trace.Add("TaskerPostStop"),
            TaskerRemoveSink = (_, _) => trace.Add("TaskerRemoveSink"),
            TaskerDestroy = _ => trace.Add($"TaskerDestroy:pins={bindings.Sum(b => b.ActivePinCount)}"),
            AgentDisconnect = _ => trace.Add("AgentDisconnect"),
            AgentDestroy = _ => trace.Add("AgentDestroy"),
            ControllerDestroy = _ => trace.Add("ControllerDestroy"),
            ResourceDestroy = _ => trace.Add($"ResourceDestroy:pins={bindings.Sum(b => b.ActivePinCount)}")
        };

        var adapter = new NativeMaaSessionAdapter(
            resourceHandle: (nint)0x1001,
            taskerHandle: (nint)0x2002,
            controllerHandle: (nint)0x3003,
            agentClientHandle: nint.Zero,
            sinkId: 11,
            customHandlerBinding: null,
            teardownOps: ops,
            attachCustomHandlers: (reg, res, sk) =>
            {
                var b = reg.AttachToResource(
                    res,
                    registerAction: (_, _, _, _) => true,
                    unregisterAction: (_, n) => { trace.Add($"Unregister:{n}"); return true; },
                    registerRecognition: (_, _, _, _) => true,
                    unregisterRecognition: (_, n) => { trace.Add($"Unregister:{n}"); return true; },
                    sessionKey: sk);
                bindings.Add(b);
                return b;
            });

        adapter.RegisterCustomHandlers(reg1, "s1");
        adapter.RegisterCustomHandlers(reg2, "s2");

        // Binding 1 was unregistered immediately, but pins MUST stay alive until Dispose() after ResourceDestroy.
        Assert.Contains("Unregister:ActA", string.Join("|", trace));
        Assert.Equal(1, bindings[0].ActivePinCount);
        Assert.Equal(1, bindings[1].ActivePinCount);

        adapter.Dispose();
        Assert.Equal(0, bindings[0].ActivePinCount);
        Assert.Equal(0, bindings[1].ActivePinCount);

        var idxRes = trace.FindIndex(t => t.StartsWith("ResourceDestroy:", StringComparison.Ordinal));
        Assert.True(idxRes >= 0);
        Assert.Contains("pins=2", trace[idxRes]);

        // DestroyController() when tasker + controllerBound: TaskerPostStop -> TaskerRemoveSink -> TaskerDestroy -> ControllerDestroy
        var ctrlTrace = new List<string>();
        var ctrlOps = new NativeMaaSessionAdapter.NativeTeardownOps
        {
            TaskerPostStop = _ => ctrlTrace.Add("TaskerPostStop"),
            TaskerRemoveSink = (_, _) => ctrlTrace.Add("TaskerRemoveSink"),
            TaskerDestroy = _ => ctrlTrace.Add("TaskerDestroy"),
            AgentDisconnect = _ => { },
            AgentDestroy = _ => { },
            ControllerDestroy = _ => ctrlTrace.Add("ControllerDestroy"),
            ResourceDestroy = _ => ctrlTrace.Add("ResourceDestroy")
        };

        using var ctrlAdapter = new NativeMaaSessionAdapter(
            resourceHandle: (nint)0x1001,
            taskerHandle: (nint)0x2002,
            controllerHandle: (nint)0x3003,
            agentClientHandle: nint.Zero,
            sinkId: 12,
            customHandlerBinding: null,
            teardownOps: ctrlOps,
            controllerBound: true);

        ctrlAdapter.DestroyController();
        Assert.Equal("TaskerPostStop|TaskerRemoveSink|TaskerDestroy|ControllerDestroy", string.Join("|", ctrlTrace));
    }

    private static void TestPerTaskBudgetCompilationAndClamp()
    {
        using var ws = new TempWorkspace("haa_ca_p25");
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
        var service = new RunPreviewService(
            new CatalogLoader(),
            assets,
            rootDirectory: ws.Root,
            taskProjectionHook: CliEngineClient.DefaultTaskProjectionHook);

        var draft = new RunDraft(
            Tasks:
            [
                new TaskDraft(
                    "Combat.Entry",
                    new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                    {
                        ["choose_stage_AP"] = new() { Value = "stage.coin.n3" }
                    },
                    MaxRuns: 1,
                    MaxSpentAp: 40),
                new TaskDraft(
                    "Combat.Entry",
                    new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                    {
                        ["choose_stage_AP"] = new() { Value = "stage.exp.n3" }
                    },
                    MaxRuns: 2,
                    MaxSpentAp: 50)
            ],
            Budget: new RunBudget(MaxSpentAp: 90, MaxRuns: 3, AllowPremium: false),
            LanguageCode: "zh_cn");

        var preview = service.Preview(draft);
        Assert.True(preview.Ok, $"Expected preview ok, got errors: {string.Join("; ", preview.Errors.Select(e => e.Message))}");
        Assert.True(preview.Commitment is not null, "Expected compiled commitment.");
        Assert.Equal(2, preview.Commitment!.Tasks.Count);

        var t0 = JsonNode.Parse(preview.Commitment.Tasks[0].PipelineOverrideJson)!.AsObject();
        var t1 = JsonNode.Parse(preview.Commitment.Tasks[1].PipelineOverrideJson)!.AsObject();

        Assert.Equal(1, t0["Global.AutoCombat.Count"]!["action"]!["param"]!["custom_action_param"]!.GetValue<int>());
        Assert.Equal("challenge_count", t0["Global.AutoCombat.PreDrink"]!["action"]!["param"]!["custom_action_param"]!["challenge_goal_mode"]!.GetValue<string>());
        Assert.Equal(1, t0["Global.AutoCombat.PreDrink"]!["action"]!["param"]!["custom_action_param"]!["challenge_goal_value"]!.GetValue<int>());
        Assert.Equal(1, t0["Global.AutoCombat.Budget"]!["action"]!["param"]!["custom_action_param"]!["max_runs"]!.GetValue<int>());
        Assert.Equal(40, t0["Global.AutoCombat.Budget"]!["action"]!["param"]!["custom_action_param"]!["max_spent_ap"]!.GetValue<int>());

        Assert.Equal(2, t1["Global.AutoCombat.Count"]!["action"]!["param"]!["custom_action_param"]!.GetValue<int>());
        Assert.Equal(2, t1["Global.AutoCombat.Budget"]!["action"]!["param"]!["custom_action_param"]!["max_runs"]!.GetValue<int>());
        Assert.Equal(50, t1["Global.AutoCombat.Budget"]!["action"]!["param"]!["custom_action_param"]!["max_spent_ap"]!.GetValue<int>());

        // Ensure MaaBudgetPayloadBuilder keeps narrower per-task limits when combined with global RunBudget.
        var maaEnsured = MaaBudgetPayloadBuilder.EnsurePipelineBudgetOverride(
            preview.Commitment.Tasks[0].PipelineOverrideJson,
            preview.Commitment.Budget);
        var maaObj = JsonNode.Parse(maaEnsured)!.AsObject();
        Assert.Equal(1, maaObj["Global.AutoCombat.Budget"]!["action"]!["param"]!["custom_action_param"]!["max_runs"]!.GetValue<int>());
        Assert.Equal(40, maaObj["Global.AutoCombat.Budget"]!["action"]!["param"]!["custom_action_param"]!["max_spent_ap"]!.GetValue<int>());

        // Reject invalid task maxRuns <= 0 cleanly.
        var badDraft = new RunDraft(
            Tasks:
            [
                new TaskDraft(
                    "Combat.Entry",
                    new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                    {
                        ["choose_stage_AP"] = new() { Value = "stage.coin.n3" }
                    },
                    MaxRuns: 0,
                    MaxSpentAp: 25)
            ]);
        var badPreview = service.Preview(badDraft);
        Assert.True(!badPreview.Ok, "Expected bad preview to fail.");
        Assert.True(badPreview.Errors.Any(e => e.Code == "INVALID_TASK_BUDGET" && e.FieldName == "maxRuns"), "Expected INVALID_TASK_BUDGET for maxRuns.");
    }

    private static void TestBothTaskBudgetsAndZeroMaxRunsPreserved()
    {
        using var ws = new TempWorkspace("haa_b1_both");
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
        var service = new RunPreviewService(
            new CatalogLoader(),
            assets,
            rootDirectory: ws.Root,
            taskProjectionHook: CliEngineClient.DefaultTaskProjectionHook);

        var draft = new RunDraft(
            Tasks:
            [
                new TaskDraft(
                    "Combat.Entry",
                    new Dictionary<string, OptionValue>(StringComparer.Ordinal)
                    {
                        ["choose_stage_AP"] = new() { Value = "stage.coin.n3" }
                    },
                    MaxRuns: 2,
                    MaxSpentAp: 45)
            ],
            Budget: new RunBudget(MaxSpentAp: 90, MaxRuns: 5, AllowPremium: false),
            LanguageCode: "zh_cn");

        var preview = service.Preview(draft);
        Assert.True(preview.Ok, string.Join("; ", preview.Errors.Select(e => e.Message)));
        var po = JsonNode.Parse(preview.Commitment!.Tasks[0].PipelineOverrideJson)!.AsObject();
        var preDrink = po["Global.AutoCombat.PreDrink"]!["action"]!["param"]!["custom_action_param"]!.AsObject();
        Assert.Equal(2, po["Global.AutoCombat.Count"]!["action"]!["param"]!["custom_action_param"]!.GetValue<int>());
        Assert.Equal("challenge_count", preDrink["challenge_goal_mode"]!.GetValue<string>());
        Assert.Equal(2, preDrink["challenge_goal_value"]!.GetValue<int>());
        Assert.Equal(45, preDrink["target_ap"]!.GetValue<int>());

        // MaaBudgetPayloadBuilder.EnsurePipelineBudgetOverride must NOT overwrite explicit max_runs=0.
        var zeroOverride = """{"Global.AutoCombat.Budget":{"action":{"param":{"custom_action_param":{"max_runs":0,"max_spent_ap":0}}}}}""";
        var ensured = MaaBudgetPayloadBuilder.EnsurePipelineBudgetOverride(
            zeroOverride,
            new RunBudget(MaxSpentAp: 100, MaxRuns: 5));
        var ensuredObj = JsonNode.Parse(ensured)!.AsObject();
        var budgetParam = ensuredObj["Global.AutoCombat.Budget"]!["action"]!["param"]!["custom_action_param"]!.AsObject();
        Assert.Equal(0, budgetParam["max_runs"]!.GetValue<int>());
        Assert.Equal(0, budgetParam["max_spent_ap"]!.GetValue<int>());
    }

    private static async Task TestHostPingFailClosedPipeAndLeaseAsync()
    {
        using var ws = new TempWorkspace("haa_b2_lease");
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);

        // 1. Primary host holds runner.lease; PingResult & StdioRpcServer host.ping expose handshake fields.
        var pipeName = $"HAA_B2_TEST_{Guid.NewGuid():N}";
        await using var hostRuntime = CliEngineClient.CreateRuntime(ws.Root, assets, backendMode: "sim");
        Assert.True(hostRuntime.Ledger.HasRunnerLease);
        await using var pipeServer = new EnginePipeServer(hostRuntime, pipeName);
        pipeServer.Start();

        var pipeClient = new EnginePipeClient(pipeName, TimeSpan.FromSeconds(5));
        var ping = await pipeClient.PingAsync();
        Assert.True(ping.Ok);
        Assert.Equal("sim", ping.BackendMode);
        Assert.Equal(true, ping.HasRunnerLease);
        Assert.Equal(Path.GetFullPath(ws.Root), ping.RootDirectory);
        Assert.Equal(Path.GetFullPath(assets), ping.AssetsDirectory);

        // StdioRpcServer host.ping aligns with PingResult fields.
        var rpcOut = new StringWriter();
        var rpc = new StdioRpcServer(CliEngineClient.FromLocalRuntime(hostRuntime), PermissionPolicy.ReadOnly, TextWriter.Null);
        await rpc.RunAsync(new StringReader("""{"jsonrpc":"2.0","id":1,"method":"host.ping","params":{}}""" + "\n"), rpcOut);
        var rpcPing = JsonNode.Parse(rpcOut.ToString().Trim())!["result"]!.AsObject();
        Assert.Equal("sim", rpcPing["backendMode"]!.GetValue<string>());
        Assert.Equal(true, rpcPing["hasRunnerLease"]!.GetValue<bool>());
        Assert.Equal(Path.GetFullPath(ws.Root), rpcPing["rootDirectory"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(assets), rpcPing["assetsDirectory"]!.GetValue<string>());

        // 2. Explicit --pipe unreachable fails closed instead of falling back to standalone dry-run.
        var unreachableThrew = false;
        try
        {
            await CliEngineClient.ConnectOrCreateStandaloneAsync(
                ws.Root,
                assets,
                pipeName: $"HAA_NO_SUCH_PIPE_{Guid.NewGuid():N}",
                preferPipe: true);
        }
        catch (PipeRpcException ex) when (ex.ErrorCode == "PIPE_UNREACHABLE")
        {
            unreachableThrew = true;
        }
        Assert.True(unreachableThrew, "Explicit unreachable pipe must fail closed with PIPE_UNREACHABLE.");

        // 3. Backend mismatch on explicit attach fails closed with BACKEND_MISMATCH.
        var mismatchThrew = false;
        try
        {
            await CliEngineClient.ConnectOrCreateStandaloneAsync(
                ws.Root,
                assets,
                pipeName: pipeName,
                preferPipe: true,
                backendMode: "maa",
                requireBackendMatch: true);
        }
        catch (PipeRpcException ex) when (ex.ErrorCode == "BACKEND_MISMATCH")
        {
            mismatchThrew = true;
        }
        Assert.True(mismatchThrew, "Requested backend mismatch must fail closed with BACKEND_MISMATCH.");

        // 4. Non-lease RunCoordinator rejects new submits with RUNNER_LEASE_UNAVAILABLE while allowing idempotent replay.
        var preview = hostRuntime.Coordinator.Preview(new RunDraft(
            Tasks:
            [
                new TaskDraft("Combat.Entry", new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = "stage.coin.n3" }
                })
            ]));
        Assert.True(preview.Ok);
        var digest = preview.Commitment!.ContentDigest;
        var hostSubmit = await hostRuntime.Coordinator.SubmitAsync(new RunSubmitRequest(digest, "b2-replay-key", "test"));
        Assert.True(hostSubmit.Ok);
        await hostRuntime.Coordinator.WaitForTerminalAsync(hostSubmit.IntentId!, TimeSpan.FromSeconds(5));

        await using var nonLeaseRuntime = new EngineRuntime(ws.Root, assets, enableExecutionHost: false);
        Assert.False(nonLeaseRuntime.Ledger.HasRunnerLease);
        var rejectedNew = await nonLeaseRuntime.Coordinator.SubmitAsync(new RunSubmitRequest(digest, "b2-new-key", "test"));
        Assert.False(rejectedNew.Ok);
        Assert.Equal("RUNNER_LEASE_UNAVAILABLE", rejectedNew.ErrorCode);

        var replayWithoutLease = await nonLeaseRuntime.Coordinator.SubmitAsync(new RunSubmitRequest(digest, "b2-replay-key", "test"));
        Assert.True(replayWithoutLease.Ok);
        Assert.True(replayWithoutLease.IdempotentReplay);
        Assert.Equal(hostSubmit.IntentId, replayWithoutLease.IntentId);

        // 5. haa cancel passes enableExecutionHost: false and does not clobber hostRunning intents.
        var prevOut = Console.Out;
        try
        {
            using var cancelOut = new StringWriter();
            Console.SetOut(cancelOut);
            var cancelCode = await Haa.Cli.Program.Main(["cancel", "--root", ws.Root, "--intent", hostSubmit.IntentId!]);
            Assert.Equal(0, cancelCode);
        }
        finally
        {
            Console.SetOut(prevOut);
        }
        Assert.True(hostRuntime.Ledger.HasRunnerLease);

        // 6. haa doctor with explicit --pipe + --backend sim attaches to matching pipe daemon, and AgentErrorAdvisor covers new error codes.
        var prevDoctorOut = Console.Out;
        try
        {
            using var doctorOut = new StringWriter();
            Console.SetOut(doctorOut);
            var doctorCode = await Haa.Cli.Program.Main(["doctor", "--root", ws.Root, "--pipe", pipeName, "--backend", "sim"]);
            Assert.Equal(0, doctorCode);
            var doctorJson = JsonNode.Parse(doctorOut.ToString().Trim())!.AsObject();
            Assert.Equal(true, doctorJson["ok"]!.GetValue<bool>());
        }
        finally
        {
            Console.SetOut(prevDoctorOut);
        }

        Assert.NotNull(AgentErrorAdvisor.TryGetAdvice("RUNNER_LEASE_UNAVAILABLE"));
        Assert.NotNull(AgentErrorAdvisor.TryGetAdvice("PIPE_UNREACHABLE"));
        Assert.NotNull(AgentErrorAdvisor.TryGetAdvice("BACKEND_MISMATCH"));
        Assert.NotNull(AgentErrorAdvisor.TryGetAdvice("PIPE_MODE_UNSUPPORTED"));
    }
}
