using System.Text.Json.Nodes;
using Haa.Engine.Ipc;
using global::Haa.Cli;

namespace Haa.Engine.Tests;

internal static class CombatConfigRpcTests
{
    public static void Register(TestRunner runner)
    {
        runner.AddAsync(
            "StdioRpcServer combat_config.write/list/delete: sequential roundtrip, name validation, pipe guard, permission gates",
            TestRoundtripAsync);
        runner.Add(
            "CombatConfigStore.Delete: empty workspace avoids creating data/auto_combat and locked file returns ok=false",
            TestEmptyWorkspaceAndLockedDelete);
    }

    private static async Task TestRoundtripAsync()
    {
        using var tmp = new TempWorkspace("haa_combat_cfg");
        await using var runtime = new EngineRuntime(tmp.Root);
        var client = CliEngineClient.FromLocalRuntime(runtime);

        var denied = await RunAsync(client, PermissionPolicy.FromCliArgs(["--allow-run"]), """
            {"jsonrpc":"2.0","id":1,"method":"combat_config.write","params":{"name":"daily","content":{}}}
            """);
        Assert.Equal("PERMISSION_DENIED", denied[1]["error"]!["errorCode"]!.GetValue<string>());

        var allowWritePolicy = PermissionPolicy.FromCliArgs(["--allow-run", "--allow-config-write"]);

        // 1. Sequential write -> verify file on disk
        var writeResp = await RunAsync(client, allowWritePolicy, """
            {"jsonrpc":"2.0","id":1,"method":"combat_config.write","params":{"name":"日常队A","content":{"team":{"SUPPORT":{"rule":{"max_pages_per_tab":4}}}}}}
            """);
        Assert.Equal(true, writeResp[1]["result"]!["ok"]!.GetValue<bool>());
        Assert.Equal("日常队A", writeResp[1]["result"]!["name"]!.GetValue<string>());
        var configPath = Path.Combine(tmp.Root, "data", "auto_combat", "日常队A.json");
        Assert.True(File.Exists(configPath), "combat config should exist on disk after write.");

        // 2. List -> verify written entry is returned
        var listResp = await RunAsync(client, allowWritePolicy, """
            {"jsonrpc":"2.0","id":2,"method":"combat_config.list","params":{}}
            """);
        var names = listResp[2]["result"]!["names"]!.AsArray();
        Assert.Equal(1, names.Count);
        Assert.Equal("日常队A", names[0]!.GetValue<string>());

        // 3. Delete -> verify file removed and subsequent list is empty
        var deleteResp = await RunAsync(client, allowWritePolicy, """
            {"jsonrpc":"2.0","id":3,"method":"combat_config.delete","params":{"name":"日常队A"}}
            """);
        Assert.Equal(true, deleteResp[3]["result"]!["ok"]!.GetValue<bool>());
        Assert.False(File.Exists(configPath));

        var listAfterDelete = await RunAsync(client, allowWritePolicy, """
            {"jsonrpc":"2.0","id":4,"method":"combat_config.list","params":{}}
            """);
        Assert.Equal(0, listAfterDelete[4]["result"]!["names"]!.AsArray().Count);

        // 4. Validation & error cases (path traversal, Windows reserved names, control chars, invalid content, missing)
        var validationResps = await RunAsync(client, allowWritePolicy, """
            {"jsonrpc":"2.0","id":5,"method":"combat_config.delete","params":{"name":"../nope"}}
            {"jsonrpc":"2.0","id":6,"method":"combat_config.write","params":{"name":"CON","content":{}}}
            {"jsonrpc":"2.0","id":7,"method":"combat_config.write","params":{"name":"nul","content":{}}}
            {"jsonrpc":"2.0","id":8,"method":"combat_config.write","params":{"name":"bad\nname","content":{}}}
            {"jsonrpc":"2.0","id":9,"method":"combat_config.write","params":{"name":"x","content":"not an object"}}
            {"jsonrpc":"2.0","id":10,"method":"combat_config.delete","params":{"name":"missing_preset"}}
            """);
        Assert.Equal("INVALID_NAME", validationResps[5]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_NAME", validationResps[6]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_NAME", validationResps[7]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_NAME", validationResps[8]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_CONTENT", validationResps[9]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("NOT_FOUND", validationResps[10]["result"]!["errorCode"]!.GetValue<string>());

        // 5. Pipe-attached client rejects local workspace combat_config operations
        var pipeName = $"HAA_TEST_CCFG_{Guid.NewGuid():N}";
        await using var pipeServer = new EnginePipeServer(runtime, pipeName);
        pipeServer.Start();
        await using var pipeClient = await CliEngineClient.ConnectOrCreateStandaloneAsync(
            tmp.Root,
            pipeName: pipeName,
            preferPipe: true);
        var pipeResp = await RunAsync(pipeClient, allowWritePolicy, """
            {"jsonrpc":"2.0","id":11,"method":"combat_config.list","params":{}}
            """);
        Assert.Equal("PIPE_MODE_UNSUPPORTED", pipeResp[11]["result"]!["errorCode"]!.GetValue<string>());
    }

    private static void TestEmptyWorkspaceAndLockedDelete()
    {
        using var emptyTmp = new TempWorkspace("haa_ccfg_empty");
        var emptyAutoCombatDir = Path.Combine(emptyTmp.Root, "data", "auto_combat");
        Assert.False(Directory.Exists(emptyAutoCombatDir));

        var emptyRes = CombatConfigStore.Delete(emptyTmp.Root, "missing");
        Assert.Equal(false, emptyRes["ok"]!.GetValue<bool>());
        Assert.Equal("NOT_FOUND", emptyRes["errorCode"]!.GetValue<string>());
        Assert.False(Directory.Exists(emptyAutoCombatDir),
            "Delete on an empty workspace must not create data/auto_combat or .auto_combat.lock.");

        using var lockedTmp = new TempWorkspace("haa_ccfg_locked");
        var writeRes = CombatConfigStore.Write(lockedTmp.Root, "locked_cfg", new JsonObject { ["k"] = 1 });
        Assert.Equal(true, writeRes["ok"]!.GetValue<bool>());
        var targetPath = writeRes["path"]!.GetValue<string>();

        if (OperatingSystem.IsWindows())
        {
            using var exclusive = new FileStream(targetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var delRes = CombatConfigStore.Delete(lockedTmp.Root, "locked_cfg");
            Assert.Equal(false, delRes["ok"]!.GetValue<bool>());
            Assert.Equal("DELETE_FAILED", delRes["errorCode"]!.GetValue<string>());
            Assert.True(File.Exists(targetPath));
        }
    }

    private static async Task<Dictionary<int, JsonObject>> RunAsync(
        CliEngineClient client,
        PermissionPolicy policy,
        string lines)
    {
        var output = new StringWriter();
        var server = new StdioRpcServer(client, policy, TextWriter.Null);
        await server.RunAsync(new StringReader(lines + "\n"), output);
        return output.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToDictionary(o => o["id"]!.GetValue<int>(), o => o);
    }
}
