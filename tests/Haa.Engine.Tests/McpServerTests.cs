using System.Text.Json.Nodes;
using Haa.Cli;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Tests;

public static class McpServerTests
{
    private static async Task<List<JsonObject>> RunSessionAsync(
        McpServer server,
        params string[] lines)
    {
        var inputText = string.Join("\n", lines) + "\n";
        using var reader = new StringReader(inputText);
        using var writer = new StringWriter();
        await server.RunAsync(reader, writer);

        var responses = new List<JsonObject>();
        foreach (var line in writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            responses.Add(JsonNode.Parse(trimmed)!.AsObject());
        }
        return responses;
    }

    public static void Register(TestRunner runner)
    {
        runner.AddAsync("MCP: protocol negotiation for all 4 supported versions and JSON-RPC 2.0 edge cases", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            await using var runtime = new EngineRuntime(ws.Root, assets);
            await using var client = CliEngineClient.FromLocalRuntime(runtime);
            using var log = new StringWriter();
            var server = new McpServer(client, PermissionPolicy.ReadOnly, log);

            var versions = new[] { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };
            foreach (var v in versions)
            {
                var initMsg = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"" + v + "\",\"capabilities\":{},\"clientInfo\":{\"name\":\"test\",\"version\":\"1.0\"}}}";
                var res = await RunSessionAsync(server, initMsg);
                Assert.Equal(1, res.Count);
                Assert.Equal(v, res[0]["result"]!["protocolVersion"]!.GetValue<string>());
            }

            // Unknown future version falls back to latest supported (2025-11-25).
            var fallback = await RunSessionAsync(server,
                """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2099-01-01"}}""");
            Assert.Equal("2025-11-25", fallback[0]["result"]!["protocolVersion"]!.GetValue<string>());

            // Edge cases: notification (no id -> 0 responses), id:null (must respond with id:null), invalid jsonrpc version (-32600)
            var edge = await RunSessionAsync(server,
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                """{"jsonrpc":"2.0","id":null,"method":"ping"}""",
                """{"jsonrpc":"1.0","id":9,"method":"ping"}""");

            Assert.Equal(2, edge.Count);
            var nullIdResp = edge.Single(r => r.ContainsKey("id") && r["id"] is null);
            Assert.NotNull(nullIdResp["result"]);
            var badRpcResp = edge.Single(r => r["id"] is JsonValue jv && jv.TryGetValue<int>(out var id) && id == 9);
            Assert.Equal(-32600, badRpcResp["error"]!["code"]!.GetValue<int>());
        });

        runner.AddAsync("MCP: tools/list metadata, 3-tier permission gates, permanent blacklist, and auth screen blocking", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var devices = new DeviceService(
            [
                new DeviceInfo("emu-1", "MuMu-1", "adb", true, "1280x720", "home_screen"),
                new DeviceInfo("emu-auth", "MuMu-Auth", "adb", true, "1280x720", "account_authkey_screen")
            ]);
            await using var runtime = new EngineRuntime(ws.Root, assets, deviceProvider: devices);
            await using var client = CliEngineClient.FromLocalRuntime(runtime);
            using var log = new StringWriter();

            // 1. Default read-only policy
            var roServer = new McpServer(client, PermissionPolicy.ReadOnly, log);
            var listRes = await RunSessionAsync(roServer, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            var tools = listRes[0]["result"]!["tools"]!.AsArray();
            Assert.Equal(12, tools.Count);
            foreach (var t in tools.OfType<JsonObject>())
            {
                Assert.NotNull(t["annotations"]);
                Assert.NotNull(t["outputSchema"]);
                var desc = t["description"]!.GetValue<string>();
                Assert.False(desc.Contains('\u00B7'), "Tool description must not contain middle dot.");
            }

            foreach (var roToolName in new[] { "haa_inventory_query", "haa_diagnose_inspect", "haa_plan_ap" })
            {
                var def = tools.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == roToolName);
                Assert.True(def["annotations"]!["readOnlyHint"]!.GetValue<bool>());
                Assert.False(def["annotations"]!["destructiveHint"]!.GetValue<bool>());
                Assert.True(def["annotations"]!["idempotentHint"]!.GetValue<bool>());
                Assert.False(def["annotations"]!["openWorldHint"]!.GetValue<bool>());
            }

            // Read-only denies submit, inventory import, and screen capture
            var denied = await RunSessionAsync(roServer,
                """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"haa_run_submit","arguments":{"previewDigest":"sha256:abc","idempotencyKey":"k1"}}}""",
                """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"haa_inventory_import","arguments":{"snapshot":{"schemaVersion":1}}}}""",
                """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"haa_device_capture_screen","arguments":{"deviceId":"emu-1"}}}""");

            Assert.Equal(3, denied.Count);
            foreach (var r in denied)
            {
                var result = r["result"]!.AsObject();
                Assert.True(result["isError"]!.GetValue<bool>());
                Assert.Equal("PERMISSION_DENIED", result["structuredContent"]!["errorCode"]!.GetValue<string>());
                // Dual content[0].text == structuredContent
                var parsedText = JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
                Assert.Equal("PERMISSION_DENIED", parsedText["errorCode"]!.GetValue<string>());
            }

            // 2. Full opt-in policy still enforces permanent blacklist (AuthKey, PreRunScript, Shutdown) AND auth screen block!
            var fullPermServer = new McpServer(
                client,
                new PermissionPolicy(AllowRun: true, AllowConfigWrite: true, AllowScreen: true),
                log);

            var checks = await RunSessionAsync(fullPermServer,
                """{"jsonrpc":"2.0","id":20,"method":"tools/call","params":{"name":"haa_device_capture_screen","arguments":{"deviceId":"emu-1","reason":"debug"}}}""",
                """{"jsonrpc":"2.0","id":21,"method":"tools/call","params":{"name":"haa_device_capture_screen","arguments":{"deviceId":"emu-auth","reason":"debug"}}}""",
                """{"jsonrpc":"2.0","id":22,"method":"tools/call","params":{"name":"haa_run_preview","arguments":{"draft":{"tasks":[{"taskEntry":"Combat.Entry"}],"policy":{"preRunScript":"cmd.exe"}}}}}""",
                """{"jsonrpc":"2.0","id":23,"method":"tools/call","params":{"name":"haa_run_preview","arguments":{"draft":{"tasks":[{"taskEntry":"Combat.Entry"}],"policy":{"shutdown":true}}}}}""",
                """{"jsonrpc":"2.0","id":24,"method":"tools/call","params":{"name":"haa_device_capture_screen","arguments":{"deviceId":"emu-1","reason":"read AuthKey"}}}""");

            var byId = checks.ToDictionary(r => r["id"]!.GetValue<int>());
            // Normal screen succeeds
            Assert.False(byId[20]["result"]!["isError"]!.GetValue<bool>());
            Assert.True(byId[20]["result"]!["structuredContent"]!["ok"]!.GetValue<bool>());

            // Auth screen blocked
            Assert.True(byId[21]["result"]!["isError"]!.GetValue<bool>());
            Assert.Equal("AUTH_SCREEN_BLOCKED", byId[21]["result"]!["structuredContent"]!["errorCode"]!.GetValue<string>());

            // Permanent blacklist blocks preRunScript, shutdown, and AuthKey
            Assert.Equal("PERMANENTLY_FORBIDDEN", byId[22]["result"]!["structuredContent"]!["errorCode"]!.GetValue<string>());
            Assert.Equal("PERMANENTLY_FORBIDDEN", byId[23]["result"]!["structuredContent"]!["errorCode"]!.GetValue<string>());
            Assert.Equal("PERMANENTLY_FORBIDDEN", byId[24]["result"]!["structuredContent"]!["errorCode"]!.GetValue<string>());
        });

        runner.AddAsync("MCP: notifications/cancelled cancels in-flight async tool request without blocking stdin", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            await using var runtime = new EngineRuntime(ws.Root, assets);
            await using var client = CliEngineClient.FromLocalRuntime(runtime);
            using var log = new StringWriter();

            var enteredHook = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new McpServer(
                client,
                PermissionPolicy.ReadOnly,
                log,
                beforeToolHook: async (_, ct) =>
                {
                    enteredHook.TrySetResult(true);
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                });

            using var pipeIn = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
            using var pipeClient = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, pipeIn.GetClientHandleAsString());
            using var writerToServer = new StreamWriter(pipeIn) { AutoFlush = true };
            using var readerForServer = new StreamReader(pipeClient);
            using var serverOut = new StringWriter();

            var runTask = server.RunAsync(readerForServer, serverOut);

            await writerToServer.WriteLineAsync("""{"jsonrpc":"2.0","id":77,"method":"tools/call","params":{"name":"haa_state_snapshot","arguments":{}}}""");
            await enteredHook.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Send notifications/cancelled while request 77 is blocked inside beforeToolHook
            await writerToServer.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":77,"reason":"user_cancelled"}}""");
            writerToServer.Close();

            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            var outLines = serverOut.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(1, outLines.Length);
            var resp = JsonNode.Parse(outLines[0])!.AsObject();
            Assert.Equal(77, resp["id"]!.GetValue<int>());
            Assert.Equal(-32800, resp["error"]!["code"]!.GetValue<int>());
        });

        runner.AddAsync("MCP & CLI: explicit --read-only ALWAYS overrides --allow-run/--allow-config-write/--allow-screen and allows haa_inventory_query", async () =>
        {
            // 1. Unit tests on PermissionPolicy.FromCliArgs precedence (both orders)
            var p1 = PermissionPolicy.FromCliArgs(["--allow-run", "--allow-config-write", "--allow-screen", "--read-only"]);
            Assert.Equal(PermissionPolicy.ReadOnly, p1);
            var p2 = PermissionPolicy.FromCliArgs(["--read-only", "--allow-run", "--allow-config-write", "--allow-screen"]);
            Assert.Equal(PermissionPolicy.ReadOnly, p2);
            var p3 = PermissionPolicy.FromCliArgs(["--allow-run", "--allow-config-write", "--allow-screen"]);
            Assert.True(p3.AllowRun && p3.AllowConfigWrite && p3.AllowScreen);

            // 2. MCP negative test with conflicting flags: --read-only wins over all --allow-* flags, while haa_inventory_query works
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            await using var runtime = new EngineRuntime(ws.Root, assets);
            var now = DateTimeOffset.UtcNow;
            runtime.Inventory.Import(new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "evt-ro-query-1",
                CapturedAtUtc: now.AddMinutes(-1),
                Source: "test",
                PlayerSpaceId: "ps-ro",
                Scope: "full",
                Items: new Dictionary<string, InventoryItemEntry>
                {
                    ["501"] = new(8, "Salomon Ticket", "ticket", now.AddMinutes(-1))
                }), now);

            await using var client = CliEngineClient.FromLocalRuntime(runtime);
            using var log = new StringWriter();
            var server = new McpServer(client, p1, log);

            var responses = await RunSessionAsync(server,
                """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"haa_run_submit","arguments":{"previewDigest":"sha256:0","idempotencyKey":"k"}}}""",
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"haa_run_cancel","arguments":{"intentId":"run_1"}}}""",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"haa_inventory_import","arguments":{"snapshot":{"schemaVersion":1}}}}""",
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"haa_device_capture_screen","arguments":{"deviceId":"emu-1"}}}""",
                """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"haa_inventory_query","arguments":{"playerSpaceId":"ps-ro","nameContains":"salomon"}}}""",
                """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"haa_diagnose_inspect","arguments":{}}}""",
                """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"haa_plan_ap","arguments":{"currentAp":60,"maxAp":120,"stages":[{"stageId":"stage.coin.n3","label":"Coin N3","apCost":25,"utility":25,"taskEntry":"Combat.Entry","taskOptions":{"choose_stage_AP":{"value":"stage.coin.n3"}}}]}}}""");

            var byId = responses.ToDictionary(r => r["id"]!.GetValue<int>());
            foreach (var blockedId in new[] { 1, 2, 3, 4 })
            {
                Assert.True(byId[blockedId]["result"]!["isError"]!.GetValue<bool>());
                Assert.Equal("PERMISSION_DENIED", byId[blockedId]["result"]!["structuredContent"]!["errorCode"]!.GetValue<string>());
            }

            // haa_inventory_query, haa_diagnose_inspect, and haa_plan_ap all succeed under --read-only!
            Assert.False(byId[5]["result"]!["isError"]!.GetValue<bool>());
            var qStructured = byId[5]["result"]!["structuredContent"]!.AsObject();
            Assert.True(qStructured["ok"]!.GetValue<bool>());
            Assert.Equal(1, qStructured["returnedItemCount"]!.GetValue<int>());

            Assert.False(byId[6]["result"]!["isError"]!.GetValue<bool>());
            Assert.True(byId[6]["result"]!["structuredContent"]!["ok"]!.GetValue<bool>());

            Assert.False(byId[7]["result"]!["isError"]!.GetValue<bool>());
            var planStructured = byId[7]["result"]!["structuredContent"]!.AsObject();
            Assert.True(planStructured["ok"]!.GetValue<bool>());
            Assert.Equal(50, planStructured["totalSpentAp"]!.GetValue<int>());
            Assert.NotNull(planStructured["suggestedDraft"]);

            // Verify suggestedDraft returned by haa_plan_ap compiles cleanly in haa_run_preview!
            var previewCall = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 8,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "haa_run_preview",
                    ["arguments"] = new JsonObject
                    {
                        ["draft"] = planStructured["suggestedDraft"]!.DeepClone()
                    }
                }
            };
            var previewRes = await RunSessionAsync(server, previewCall.ToJsonString());
            Assert.False(previewRes[0]["result"]!["isError"]!.GetValue<bool>());
            Assert.True(previewRes[0]["result"]!["structuredContent"]!["ok"]!.GetValue<bool>());

            // 3. CLI mutating commands respect --read-only precedence over --allow-* flags, while plan ap works
            var prevOut = Console.Out;
            try
            {
                using var sw1 = new StringWriter();
                Console.SetOut(sw1);
                var submitCode = await Haa.Cli.Program.Main(["submit", "--root", ws.Root, "--digest", "sha256:0", "--key", "k1", "--allow-run", "--read-only"]);
                Assert.Equal(2, submitCode);
                Assert.Contains("PERMISSION_DENIED", sw1.ToString());

                using var sw2 = new StringWriter();
                Console.SetOut(sw2);
                var importCode = await Haa.Cli.Program.Main(["inventory", "import", "--root", ws.Root, "--file", "missing.json", "--allow-config-write", "--read-only"]);
                Assert.Equal(2, importCode);
                Assert.Contains("PERMISSION_DENIED", sw2.ToString());

                using var sw3 = new StringWriter();
                Console.SetOut(sw3);
                var queryCode = await Haa.Cli.Program.Main(["inventory", "query", "--root", ws.Root, "--player-space", "ps-ro", "--name-contains", "salomon", "--read-only"]);
                Assert.Equal(0, queryCode);
                Assert.Contains("Salomon Ticket", sw3.ToString());

                using var sw4 = new StringWriter();
                Console.SetOut(sw4);
                var planCode = await Haa.Cli.Program.Main(["plan", "ap", "--root", ws.Root, "--assets", assets, "--standalone", "--current-ap", "60", "--max-ap", "120", "--stage", "stage.coin.n3:25:CoinN3:Combat.Entry"]);
                Assert.Equal(0, planCode);
                Assert.Contains("\"totalSpentAp\":50", sw4.ToString());
            }
            finally
            {
                Console.SetOut(prevOut);
            }
        });
    }
}
