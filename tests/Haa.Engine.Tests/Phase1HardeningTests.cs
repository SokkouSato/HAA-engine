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
}
