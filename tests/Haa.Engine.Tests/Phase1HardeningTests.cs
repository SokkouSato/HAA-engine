using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Cli;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Tests;

public static class Phase1HardeningTests
{
    public static void Register(TestRunner runner)
    {
        runner.AddAsync("ExecutionLedger: bounded event/intent/idempotency retention preserves OutcomeUnknown and compacts events.jsonl", TestBoundedLedgerRetentionAsync);
        runner.AddAsync("ExecutionLedger: ReadEventsAsync long-polling wakes on new event, times out cleanly, and cancels", TestEventsLongPollingAsync);
        runner.AddAsync("McpServer: --compact-schemas omits outputSchema and cuts tools/list payload below 4000 bytes", TestMcpCompactSchemasAsync);
        runner.Add("CLI: ResolveRootDirectory prefers explicit --root, then install dir with workspace markers, then cwd", TestResolveRootDirectory);
        runner.AddAsync("StdioRpcServer: dispatches RPC methods, supports waitTimeoutMs, and enforces PermissionPolicy", TestStdioRpcServerAsync);
        runner.AddAsync("CatalogSubsetFilter: taskEntry transitive option closure works across MCP, StdioRpcServer, and CLI", TestCatalogTaskEntryFilterAsync);
        runner.AddAsync("AgentErrorAdvisor: attaches retryable, suggestedTool, and recoveryHint on PERMISSION_DENIED and PREVIEW_NOT_FOUND", TestAgentErrorAdvisorAsync);
        runner.AddAsync("DeterministicSimBackend: end-to-end preview -> submit --backend sim emits sim events and honors fast cancellation", TestSimBackendEndToEndAsync);
        runner.AddAsync("C4: CliEngineClient.CreateNativeHandlerLog handles concurrent writes without sharing violations", TestConcurrentNativeHandlerLogAsync);
    }

    private static CompiledCommitment MakeCommitment(string digest, DateTimeOffset now) => new(
        PreviewId: $"prv_{Guid.NewGuid():N}",
        ContentDigest: digest,
        InterfaceVersion: "v1.0.22",
        LanguageCode: "zh_cn",
        DeviceId: "emu-1",
        PlayerSpaceId: "default",
        Tasks: [],
        Budget: new RunBudget(),
        Policy: new SanitizedExecutionPolicy(StrictMode: true, CloseController: false, ScriptsStripped: true, StrippedFields: []),
        Warnings: [],
        CreatedAtUtc: now,
        ExpiresAtUtc: now.AddMinutes(30));

    private static Task TestBoundedLedgerRetentionAsync()
    {
        using var tmp = new TempWorkspace("haa_ledger_bound");
        var now = DateTimeOffset.UtcNow;
        var ledger = new ExecutionLedger(tmp.Root, maxRetainedEvents: 10, maxTerminalIntents: 4, maxIdempotencyEntries: 4);
        var commitment = MakeCommitment("sha256:test", now);

        // Create one OutcomeUnknown intent that MUST survive pruning.
        var (createdUnknown, _, unknownRec) = ledger.TryCreateIdempotent("k_unknown", commitment, now);
        Assert.True(createdUnknown && unknownRec is not null, "Failed to create unknown intent.");
        Assert.NotNull(ledger.TryMarkDispatched(unknownRec!.IntentId, now));
        Assert.NotNull(ledger.CompleteTerminal(unknownRec.IntentId, RunState.OutcomeUnknown, "OUTCOME_UNKNOWN", "crash", false, false, now));

        // Create 12 completed intents (exceeding maxTerminalIntents=4 and maxRetainedEvents=10).
        for (var i = 0; i < 12; i++)
        {
            var t = now.AddSeconds(i + 1);
            var (_, _, rec) = ledger.TryCreateIdempotent($"k_{i}", commitment, t);
            Assert.NotNull(rec);
            Assert.NotNull(ledger.TryMarkDispatched(rec!.IntentId, t));
            Assert.NotNull(ledger.CompleteTerminal(rec.IntentId, RunState.Succeeded, "COMPLETED", $"ok {i}", false, false, t));
        }

        var diag = ledger.GetDiagnosticSummary();
        Assert.Equal(1, diag.OutcomeUnknownCount);
        Assert.Equal(4, diag.SucceededCount);
        Assert.Equal(5, diag.TotalIntents);
        Assert.True(ledger.LastEventSeq >= 39, $"Expected monotonic LastEventSeq >= 39, got {ledger.LastEventSeq}");

        var events = ledger.ReadEvents(afterSeq: 0, limit: 100);
        Assert.True(events.Events.Count <= 10, $"Expected <= 10 retained events, got {events.Events.Count}");
        Assert.Equal(ledger.LastEventSeq, events.Events[^1].Seq);

        // Reload from disk to verify compaction and OutcomeUnknown persistence.
        var reloaded = new ExecutionLedger(tmp.Root, maxRetainedEvents: 10, maxTerminalIntents: 4, maxIdempotencyEntries: 4);
        var reloadedUnknown = reloaded.GetIntent(unknownRec.IntentId);
        Assert.NotNull(reloadedUnknown);
        Assert.Equal(RunState.OutcomeUnknown, reloadedUnknown!.State);
        Assert.Equal(ledger.LastEventSeq, reloaded.LastEventSeq);
        Assert.True(File.ReadLines(reloaded.EventsPath).Count() <= 20, "Expected compacted events.jsonl on disk.");

        return Task.CompletedTask;
    }

    private static async Task TestEventsLongPollingAsync()
    {
        using var tmp = new TempWorkspace("haa_ledger_poll");
        var now = DateTimeOffset.UtcNow;
        var ledger = new ExecutionLedger(tmp.Root);

        // 1. Timeout returns empty quickly without blocking indefinitely.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var empty = await ledger.ReadEventsAsync(afterSeq: 0, limit: 10, waitTimeoutMs: 120);
        sw.Stop();
        Assert.Equal(0, empty.Events.Count);
        Assert.True(sw.ElapsedMilliseconds >= 80 && sw.ElapsedMilliseconds < 1500, $"Unexpected timeout duration: {sw.ElapsedMilliseconds} ms");

        // 2. Wakeup returns immediately once a new event is appended.
        var commitment = MakeCommitment("sha256:poll", now);
        var waitTask = ledger.ReadEventsAsync(afterSeq: 0, limit: 10, waitTimeoutMs: 5000);
        await Task.Delay(60);
        var wakeSw = System.Diagnostics.Stopwatch.StartNew();
        ledger.TryCreateIdempotent("k_wake", commitment, now);
        var woken = await waitTask;
        wakeSw.Stop();

        Assert.True(woken.Events.Count == 1, $"Expected 1 woken event, got {woken.Events.Count}");
        Assert.True(wakeSw.ElapsedMilliseconds < 1000, $"Expected fast wakeup, took {wakeSw.ElapsedMilliseconds} ms");

        // 3. Cancellation throws OperationCanceledException.
        using var cts = new CancellationTokenSource(50);
        var cancelled = false;
        try
        {
            _ = await ledger.ReadEventsAsync(afterSeq: woken.NextAfterSeq, limit: 10, waitTimeoutMs: 5000, cancellationToken: cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Assert.True(cancelled, "Expected OperationCanceledException on cancelled long-poll.");
    }

    private static async Task TestMcpCompactSchemasAsync()
    {
        using var tmp = new TempWorkspace("haa_mcp_compact");
        WriteMinimalCatalog(tmp.Root);

        await using var runtime = new EngineRuntime(tmp.Root);
        var client = CliEngineClient.FromLocalRuntime(runtime);
        var req = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}\n";

        var fullOut = new StringWriter();
        var fullServer = new McpServer(client, new PermissionPolicy(AllowRun: false, AllowConfigWrite: false, AllowScreen: false), TextWriter.Null, compactSchemas: false);
        await fullServer.RunAsync(new StringReader(req), fullOut);
        var fullJson = fullOut.ToString().Trim();

        var compactOut = new StringWriter();
        var compactServer = new McpServer(client, new PermissionPolicy(AllowRun: false, AllowConfigWrite: false, AllowScreen: false), TextWriter.Null, compactSchemas: true);
        await compactServer.RunAsync(new StringReader(req), compactOut);
        var compactJson = compactOut.ToString().Trim();

        var fullTools = JsonNode.Parse(fullJson)!["result"]!["tools"]!.AsArray();
        var compactTools = JsonNode.Parse(compactJson)!["result"]!["tools"]!.AsArray();
        Assert.Equal(12, fullTools.Count);
        Assert.Equal(12, compactTools.Count);
        Assert.True(fullTools[0]!.AsObject().ContainsKey("outputSchema"), "Full mode must retain outputSchema.");
        Assert.False(compactTools[0]!.AsObject().ContainsKey("outputSchema"), "Compact mode must omit outputSchema.");
        Assert.True(compactJson.Length < 4000, $"Expected compact tools/list < 4000 chars, got {compactJson.Length}");
        Assert.True(compactJson.Length < fullJson.Length * 0.65, $"Expected compact ({compactJson.Length}) to be significantly smaller than full ({fullJson.Length}).");
    }

    private static void TestResolveRootDirectory()
    {
        using var installDir = new TempWorkspace("haa_root_install");
        using var cwdDir = new TempWorkspace("haa_root_cwd");
        using var explicitDir = new TempWorkspace("haa_root_explicit");

        // No markers -> falls back to cwd.
        var fallback = global::Haa.Cli.Program.ResolveRootDirectory([], baseDirectoryOverride: installDir.Root, currentDirectoryOverride: cwdDir.Root);
        Assert.Equal(Path.GetFullPath(cwdDir.Root), fallback);

        // Explicit --root wins over everything.
        var explicitRes = global::Haa.Cli.Program.ResolveRootDirectory(["--root", explicitDir.Root], baseDirectoryOverride: installDir.Root, currentDirectoryOverride: cwdDir.Root);
        Assert.Equal(Path.GetFullPath(explicitDir.Root), explicitRes);

        // Workspace marker in base dir wins over cwd when --root is omitted.
        Directory.CreateDirectory(Path.Combine(installDir.Root, "assets"));
        File.WriteAllText(Path.Combine(installDir.Root, "assets", "interface.json"), "{}");
        var markerRes = global::Haa.Cli.Program.ResolveRootDirectory([], baseDirectoryOverride: installDir.Root, currentDirectoryOverride: cwdDir.Root);
        Assert.Equal(Path.GetFullPath(installDir.Root), markerRes);
    }

    private static async Task TestStdioRpcServerAsync()
    {
        using var tmp = new TempWorkspace("haa_rpc_stdio");
        WriteMinimalCatalog(tmp.Root);

        await using var runtime = new EngineRuntime(tmp.Root);
        var client = CliEngineClient.FromLocalRuntime(runtime);

        var lines = string.Join("\n",
        [
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"host.ping\",\"params\":{}}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"catalog.describe\",\"params\":{\"languageCode\":\"zh_cn\"}}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"run.submit\",\"params\":{\"previewDigest\":\"sha256:x\",\"idempotencyKey\":\"k1\"}}",
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"events.read\",\"params\":{\"afterSeq\":0,\"limit\":10,\"waitTimeoutMs\":50}}"
        ]) + "\n";

        var output = new StringWriter();
        var server = new StdioRpcServer(client, PermissionPolicy.FromCliArgs(["--read-only"]), TextWriter.Null);
        await server.RunAsync(new StringReader(lines), output);

        var responses = output.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToDictionary(o => o["id"]!.GetValue<int>(), o => o);

        Assert.Equal(true, responses[1]["result"]!["ok"]!.GetValue<bool>());
        Assert.Equal(false, responses[1]["result"]!["allowRun"]!.GetValue<bool>());
        Assert.True(responses[2]["result"]!["tasks"]!.AsArray().Count >= 1, "Expected catalog tasks.");
        Assert.Equal("PERMISSION_DENIED", responses[3]["error"]!["errorCode"]!.GetValue<string>());
        Assert.Equal(0, responses[4]["result"]!["events"]!.AsArray().Count);
    }

    private static void WriteMinimalCatalog(string root)
    {
        var assets = Path.Combine(root, "assets");
        Directory.CreateDirectory(assets);
        File.WriteAllText(Path.Combine(assets, "interface.json"), """
            {
              "version": "v1.0.22",
              "task": [
                { "name": "TestTask", "entry": "Test.Entry", "option": [] }
              ],
              "option": {}
            }
            """);
    }

    private static async Task TestCatalogTaskEntryFilterAsync()
    {
        using var tmp = new TempWorkspace("haa_cat_filter");
        var assets = Path.Combine(tmp.Root, "assets");
        Directory.CreateDirectory(assets);
        File.WriteAllText(Path.Combine(assets, "interface.json"), """
            {
              "interface_version": 2,
              "name": "HAA",
              "version": "v1.0.22",
              "task": [
                { "name": "TaskAlpha", "entry": "TaskA.Entry", "stable_id": "task.alpha", "option": ["opt_root_a"] },
                { "name": "TaskBeta", "entry": "TaskB.Entry", "stable_id": "task.beta", "option": ["opt_root_b"] }
              ],
              "option": {
                "opt_root_a": {
                  "type": "select",
                  "cases": [
                    { "name": "case_a1", "option": ["opt_child_a1"] }
                  ]
                },
                "opt_child_a1": {
                  "type": "select",
                  "cases": [
                    { "name": "case_a2", "option": ["opt_grandchild_a"] }
                  ]
                },
                "opt_grandchild_a": {
                  "type": "input",
                  "inputs": [ { "name": "val_a", "default": "1", "pipeline_type": "int" } ]
                },
                "opt_root_b": {
                  "type": "select",
                  "cases": [
                    { "name": "case_b1", "option": ["opt_child_b1"] }
                  ]
                },
                "opt_child_b1": {
                  "type": "input",
                  "inputs": [ { "name": "val_b", "default": "2", "pipeline_type": "int" } ]
                },
                "opt_orphan": {
                  "type": "select",
                  "cases": []
                }
              }
            }
            """);

        await using var runtime = new EngineRuntime(tmp.Root, assets);
        var client = CliEngineClient.FromLocalRuntime(runtime);

        // 1. MCP haa_catalog_describe with and without taskEntry
        var mcpOut = new StringWriter();
        var mcp = new McpServer(client, PermissionPolicy.ReadOnly, TextWriter.Null);
        var mcpReqs = string.Join("\n",
        [
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"haa_catalog_describe","arguments":{"languageCode":"zh_cn"}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"haa_catalog_describe","arguments":{"languageCode":"zh_cn","taskEntry":"TaskA.Entry"}}}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"haa_catalog_describe","arguments":{"languageCode":"zh_cn","taskEntry":"Missing.Entry"}}}"""
        ]) + "\n";
        await mcp.RunAsync(new StringReader(mcpReqs), mcpOut);

        var mcpRes = mcpOut.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToDictionary(o => o["id"]!.GetValue<int>(), o => o["result"]!["structuredContent"]!.AsObject());

        Assert.Equal(2, mcpRes[1]["tasks"]!.AsArray().Count);
        Assert.Equal(6, mcpRes[1]["options"]!.AsObject().Count);

        Assert.Equal(1, mcpRes[2]["tasks"]!.AsArray().Count);
        Assert.Equal("TaskA.Entry", mcpRes[2]["tasks"]![0]!["entry"]!.GetValue<string>());
        var mcpFilteredOpts = mcpRes[2]["options"]!.AsObject();
        Assert.Equal(3, mcpFilteredOpts.Count);
        Assert.True(mcpFilteredOpts.ContainsKey("opt_root_a"));
        Assert.True(mcpFilteredOpts.ContainsKey("opt_child_a1"));
        Assert.True(mcpFilteredOpts.ContainsKey("opt_grandchild_a"));
        Assert.False(mcpFilteredOpts.ContainsKey("opt_root_b"));
        Assert.False(mcpFilteredOpts.ContainsKey("opt_orphan"));

        Assert.Equal(0, mcpRes[3]["tasks"]!.AsArray().Count);
        Assert.Equal(0, mcpRes[3]["options"]!.AsObject().Count);

        // 2. StdioRpcServer catalog.describe filtering by StableId and Name
        var rpcOut = new StringWriter();
        var rpc = new StdioRpcServer(client, PermissionPolicy.ReadOnly, TextWriter.Null);
        var rpcReqs = string.Join("\n",
        [
            """{"jsonrpc":"2.0","id":10,"method":"catalog.describe","params":{"languageCode":"zh_cn","taskEntry":"task.beta"}}""",
            """{"jsonrpc":"2.0","id":11,"method":"catalog.describe","params":{"languageCode":"zh_cn","taskEntry":"TaskAlpha"}}"""
        ]) + "\n";
        await rpc.RunAsync(new StringReader(rpcReqs), rpcOut);

        var rpcRes = rpcOut.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToDictionary(o => o["id"]!.GetValue<int>(), o => o["result"]!.AsObject());

        Assert.Equal(1, rpcRes[10]["tasks"]!.AsArray().Count);
        Assert.Equal("TaskB.Entry", rpcRes[10]["tasks"]![0]!["entry"]!.GetValue<string>());
        var rpcBetaOpts = rpcRes[10]["options"]!.AsObject();
        Assert.Equal(2, rpcBetaOpts.Count);
        Assert.True(rpcBetaOpts.ContainsKey("opt_root_b"));
        Assert.True(rpcBetaOpts.ContainsKey("opt_child_b1"));

        Assert.Equal(1, rpcRes[11]["tasks"]!.AsArray().Count);
        Assert.Equal("TaskA.Entry", rpcRes[11]["tasks"]![0]!["entry"]!.GetValue<string>());
        Assert.Equal(3, rpcRes[11]["options"]!.AsObject().Count);

        // 3. CLI haa catalog --task
        var prevOut = Console.Out;
        try
        {
            using var sw = new StringWriter();
            Console.SetOut(sw);
            var code = await Haa.Cli.Program.Main(["catalog", "--root", tmp.Root, "--assets", assets, "--task", "TaskB.Entry"]);
            Assert.Equal(0, code);
            var cliObj = JsonNode.Parse(sw.ToString().Trim())!.AsObject();
            Assert.Equal(1, cliObj["tasks"]!.AsArray().Count);
            Assert.Equal(2, cliObj["options"]!.AsObject().Count);
        }
        finally
        {
            Console.SetOut(prevOut);
        }
    }

    private static async Task TestAgentErrorAdvisorAsync()
    {
        using var tmp = new TempWorkspace("haa_error_advisor");
        WriteMinimalCatalog(tmp.Root);
        await using var runtime = new EngineRuntime(tmp.Root);
        var client = CliEngineClient.FromLocalRuntime(runtime);

        // 1. MCP tool errors: PERMISSION_DENIED, PREVIEW_NOT_FOUND, UNKNOWN_TASK_ENTRY
        var roMcpOut = new StringWriter();
        var roMcp = new McpServer(client, PermissionPolicy.ReadOnly, TextWriter.Null);
        await roMcp.RunAsync(
            new StringReader("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"haa_run_submit","arguments":{"previewDigest":"sha256:missing","idempotencyKey":"k1"}}}""" + "\n"),
            roMcpOut);
        var roPayload = JsonNode.Parse(roMcpOut.ToString().Trim())!["result"]!["structuredContent"]!.AsObject();
        Assert.Equal("PERMISSION_DENIED", roPayload["errorCode"]!.GetValue<string>());
        Assert.False(roPayload["retryable"]!.GetValue<bool>());
        Assert.True(roPayload.ContainsKey("suggestedTool") && roPayload["suggestedTool"] is null);
        Assert.False(string.IsNullOrWhiteSpace(roPayload["recoveryHint"]!.GetValue<string>()));

        var runMcpOut = new StringWriter();
        var runMcp = new McpServer(client, new PermissionPolicy(AllowRun: true), TextWriter.Null);
        var runReqs = string.Join("\n",
        [
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"haa_run_submit","arguments":{"previewDigest":"sha256:0000000000000000000000000000000000000000000000000000000000000000","idempotencyKey":"k2"}}}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"haa_run_preview","arguments":{"draft":{"tasks":[{"taskEntry":"NoSuch.Task"}]}}}}"""
        ]) + "\n";
        await runMcp.RunAsync(new StringReader(runReqs), runMcpOut);
        var runRes = runMcpOut.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToDictionary(o => o["id"]!.GetValue<int>(), o => o["result"]!["structuredContent"]!.AsObject());

        Assert.Equal("PREVIEW_NOT_FOUND", runRes[2]["errorCode"]!.GetValue<string>());
        Assert.True(runRes[2]["retryable"]!.GetValue<bool>());
        Assert.Equal("haa_run_preview", runRes[2]["suggestedTool"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(runRes[2]["recoveryHint"]!.GetValue<string>()));

        Assert.True(runRes[3]["retryable"]!.GetValue<bool>());
        Assert.Equal("haa_catalog_describe", runRes[3]["suggestedTool"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(runRes[3]["recoveryHint"]!.GetValue<string>()));

        // 2. StdioRpcServer BuildError & domain error enrichment
        var roRpcOut = new StringWriter();
        var roRpc = new StdioRpcServer(client, PermissionPolicy.ReadOnly, TextWriter.Null);
        await roRpc.RunAsync(
            new StringReader("""{"jsonrpc":"2.0","id":4,"method":"run.submit","params":{"previewDigest":"sha256:missing","idempotencyKey":"k3"}}""" + "\n"),
            roRpcOut);
        var rpcErr = JsonNode.Parse(roRpcOut.ToString().Trim())!["error"]!.AsObject();
        Assert.Equal("PERMISSION_DENIED", rpcErr["errorCode"]!.GetValue<string>());
        Assert.False(rpcErr["retryable"]!.GetValue<bool>());
        Assert.True(rpcErr.ContainsKey("suggestedTool") && rpcErr["suggestedTool"] is null);
        Assert.False(string.IsNullOrWhiteSpace(rpcErr["recoveryHint"]!.GetValue<string>()));

        var runRpcOut = new StringWriter();
        var runRpc = new StdioRpcServer(client, new PermissionPolicy(AllowRun: true), TextWriter.Null);
        await runRpc.RunAsync(
            new StringReader("""{"jsonrpc":"2.0","id":5,"method":"run.submit","params":{"previewDigest":"sha256:0000000000000000000000000000000000000000000000000000000000000000","idempotencyKey":"k4"}}""" + "\n"),
            runRpcOut);
        var rpcDomainErr = JsonNode.Parse(runRpcOut.ToString().Trim())!["result"]!.AsObject();
        Assert.Equal("PREVIEW_NOT_FOUND", rpcDomainErr["errorCode"]!.GetValue<string>());
        Assert.True(rpcDomainErr["retryable"]!.GetValue<bool>());
        Assert.Equal("haa_run_preview", rpcDomainErr["suggestedTool"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(rpcDomainErr["recoveryHint"]!.GetValue<string>()));
    }

    private static async Task TestSimBackendEndToEndAsync()
    {
        using var tmp = new TempWorkspace("haa_sim_e2e");
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(tmp.Root);
        var draftPath = Path.Combine(tmp.Root, "draft.json");
        var draft = new RunDraft(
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
                                Inputs = new Dictionary<string, string> { ["challenge_goal_value"] = "2" }
                            }
                        }
                    }
                })
            ],
            Budget: new RunBudget(MaxSpentAp: 50, MaxRuns: 2, AllowPremium: false));
        File.WriteAllText(draftPath, JsonSerializer.Serialize(draft, EngineJsonContext.Default.RunDraft), new UTF8Encoding(false));

        var prevOut = Console.Out;
        try
        {
            using var previewSw = new StringWriter();
            Console.SetOut(previewSw);
            var previewCode = await Haa.Cli.Program.Main(["preview", "--root", tmp.Root, "--assets", assets, "--draft", draftPath]);
            Assert.Equal(0, previewCode);
            var previewRes = JsonSerializer.Deserialize(previewSw.ToString().Trim(), EngineJsonContext.Default.RunPreviewResult);
            Assert.NotNull(previewRes);
            Assert.True(previewRes!.Ok);
            var digest = previewRes.Commitment!.ContentDigest;

            using var submitSw = new StringWriter();
            Console.SetOut(submitSw);
            var submitCode = await Haa.Cli.Program.Main([
                "submit",
                "--root", tmp.Root,
                "--assets", assets,
                "--digest", digest,
                "--key", "sim-e2e-1",
                "--standalone",
                "--backend", "sim",
                "--wait"
            ]);
            Assert.Equal(0, submitCode);
            var submitRes = JsonSerializer.Deserialize(submitSw.ToString().Trim(), EngineJsonContext.Default.RunSubmitResult);
            Assert.NotNull(submitRes);
            Assert.True(submitRes!.Ok);
            Assert.Equal(RunState.Succeeded, submitRes.State);

            using var eventsSw = new StringWriter();
            Console.SetOut(eventsSw);
            var eventsCode = await Haa.Cli.Program.Main(["events", "--root", tmp.Root, "--assets", assets, "--intent", submitRes.IntentId!]);
            Assert.Equal(0, eventsCode);
            var eventsRes = JsonSerializer.Deserialize(eventsSw.ToString().Trim(), EngineJsonContext.Default.EventsReadResult);
            Assert.NotNull(eventsRes);

            var eventTypes = eventsRes!.Events.Select(e => e.EventType).ToList();
            Assert.True(eventTypes.Contains("sim.preflight.ok"), "Expected sim.preflight.ok event.");
            Assert.True(eventTypes.Contains("sim.task.start"), "Expected sim.task.start event.");
            Assert.True(eventTypes.Contains("sim.task.completed"), "Expected sim.task.completed event.");
            Assert.True(
                eventTypes.IndexOf("sim.preflight.ok") < eventTypes.IndexOf("sim.task.start") &&
                eventTypes.IndexOf("sim.task.start") < eventTypes.IndexOf("sim.task.completed"),
                "Simulation events must appear in order: sim.preflight.ok -> sim.task.start -> sim.task.completed.");
            Assert.Equal((int?)null, eventsRes.Events.First(e => e.EventType == "sim.preflight.ok").TaskIndex);
            Assert.Equal((int?)0, eventsRes.Events.First(e => e.EventType == "sim.task.start").TaskIndex);
            Assert.Equal((int?)0, eventsRes.Events.First(e => e.EventType == "sim.task.completed").TaskIndex);
        }
        finally
        {
            Console.SetOut(prevOut);
        }

        // Verify DeterministicSimBackend honors cancellation within <20ms even with long StepDelay.
        var sim = new DeterministicSimBackend { StepDelay = TimeSpan.FromSeconds(10) };
        var commitment = MakeCommitment("sha256:simcancel", DateTimeOffset.UtcNow) with
        {
            Tasks =
            [
                new CompiledTaskCommitment("Combat.Entry", "task.combat.ap", "Combat", new Dictionary<string, string>(), "{}")
            ]
        };
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execTask = sim.ExecuteAsync(
            new ExecutionContextInfo(
                "run_sim_cancel",
                commitment,
                tmp.Root,
                evt =>
                {
                    if (evt.EventType == "sim.task.start")
                        started.TrySetResult(true);
                }),
            cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var swCancel = System.Diagnostics.Stopwatch.StartNew();
        cts.Cancel();
        var execResult = await execTask.WaitAsync(TimeSpan.FromSeconds(2));
        swCancel.Stop();

        Assert.False(execResult.Succeeded);
        Assert.True(execResult.Stopped);
        Assert.True(swCancel.ElapsedMilliseconds < 20, $"Expected cancellation within <20ms, took {swCancel.ElapsedMilliseconds}ms.");
    }

    private static async Task TestConcurrentNativeHandlerLogAsync()
    {
        using var tmp = new TempWorkspace("haa_c4_log");
        var log = CliEngineClient.CreateNativeHandlerLog(tmp.Root);

        const int workers = 8;
        const int linesPerWorker = 50;
        var tasks = Enumerable.Range(0, workers)
            .Select(w => Task.Run(() =>
            {
                for (var i = 0; i < linesPerWorker; i++)
                    log($"worker-{w}-line-{i}");
            }))
            .ToArray();
        await Task.WhenAll(tasks);

        var logPath = Path.Combine(tmp.Root, "data", "engine.log");
        Assert.True(File.Exists(logPath), "Expected data/engine.log to exist.");
        var lines = File.ReadAllLines(logPath);
        Assert.Equal(workers * linesPerWorker, lines.Length);
    }
}
