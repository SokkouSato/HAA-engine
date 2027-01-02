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
        runner.AddAsync(
            "CombatConfigStore: decoupled domain prefixes (formations/, supports/, combats/) write/read/list/delete and traversal rejection",
            TestDecoupledDomainsAsync);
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

        // 2b. Read -> verify read-only permission succeeds and returns exact content
        var readOnlyPolicy = PermissionPolicy.FromCliArgs(["--read-only"]);
        var readResp = await RunAsync(client, readOnlyPolicy, """
            {"jsonrpc":"2.0","id":21,"method":"combat_config.read","params":{"name":"日常队A"}}
            """);
        Assert.Equal(true, readResp[21]["result"]!["ok"]!.GetValue<bool>());
        Assert.Equal("日常队A", readResp[21]["result"]!["name"]!.GetValue<string>());
        Assert.Equal(4, readResp[21]["result"]!["content"]!["team"]!["SUPPORT"]!["rule"]!["max_pages_per_tab"]!.GetValue<int>());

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
            {"jsonrpc":"2.0","id":12,"method":"combat_config.read","params":{"name":"../nope"}}
            {"jsonrpc":"2.0","id":13,"method":"combat_config.read","params":{"name":"CON"}}
            {"jsonrpc":"2.0","id":14,"method":"combat_config.read","params":{"name":"missing_preset"}}
            """);
        Assert.Equal("INVALID_NAME", validationResps[5]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_NAME", validationResps[6]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_NAME", validationResps[7]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_NAME", validationResps[8]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_CONTENT", validationResps[9]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("NOT_FOUND", validationResps[10]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_NAME", validationResps[12]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("INVALID_NAME", validationResps[13]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("NOT_FOUND", validationResps[14]["result"]!["errorCode"]!.GetValue<string>());

        // Corrupt JSON on disk returns INVALID_JSON
        Directory.CreateDirectory(Path.Combine(tmp.Root, "data", "auto_combat"));
        File.WriteAllText(Path.Combine(tmp.Root, "data", "auto_combat", "corrupt.json"), "{bad json");
        var corruptResp = await RunAsync(client, readOnlyPolicy, """
            {"jsonrpc":"2.0","id":15,"method":"combat_config.read","params":{"name":"corrupt"}}
            """);
        Assert.Equal("INVALID_JSON", corruptResp[15]["result"]!["errorCode"]!.GetValue<string>());

        // Non-object JSON root ([1,2,3]) returns INVALID_JSON
        File.WriteAllText(Path.Combine(tmp.Root, "data", "auto_combat", "array_root.json"), "[1,2,3]");
        var arrayRootResp = await RunAsync(client, readOnlyPolicy, """
            {"jsonrpc":"2.0","id":17,"method":"combat_config.read","params":{"name":"array_root"}}
            """);
        Assert.Equal("INVALID_JSON", arrayRootResp[17]["result"]!["errorCode"]!.GetValue<string>());

        // Oversized file (> 256 KB) returns CONTENT_TOO_LARGE
        var oversizedPayload = "{\"big\":\"" + new string('a', 256 * 1024) + "\"}";
        File.WriteAllText(Path.Combine(tmp.Root, "data", "auto_combat", "oversized.json"), oversizedPayload);
        var oversizedResp = await RunAsync(client, readOnlyPolicy, """
            {"jsonrpc":"2.0","id":18,"method":"combat_config.read","params":{"name":"oversized"}}
            """);
        Assert.Equal("CONTENT_TOO_LARGE", oversizedResp[18]["result"]!["errorCode"]!.GetValue<string>());

        // Valid object JSON read succeeds directly via CombatConfigStore.Read
        File.WriteAllText(Path.Combine(tmp.Root, "data", "auto_combat", "valid_obj.json"), """{"combat":{"auto_skill":true}}""");
        var directRead = CombatConfigStore.Read(tmp.Root, "valid_obj");
        Assert.Equal(true, directRead["ok"]!.GetValue<bool>());
        Assert.Equal("valid_obj", directRead["name"]!.GetValue<string>());
        Assert.Equal(true, directRead["content"]!["combat"]!["auto_skill"]!.GetValue<bool>());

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
            {"jsonrpc":"2.0","id":16,"method":"combat_config.read","params":{"name":"x"}}
            """);
        Assert.Equal("PIPE_MODE_UNSUPPORTED", pipeResp[11]["result"]!["errorCode"]!.GetValue<string>());
        Assert.Equal("PIPE_MODE_UNSUPPORTED", pipeResp[16]["result"]!["errorCode"]!.GetValue<string>());
    }

    private static void TestEmptyWorkspaceAndLockedDelete()
    {
        using var emptyTmp = new TempWorkspace("haa_ccfg_empty");
        var emptyAutoCombatDir = Path.Combine(emptyTmp.Root, "data", "auto_combat");
        Assert.False(Directory.Exists(emptyAutoCombatDir));

        var emptyDelRes = CombatConfigStore.Delete(emptyTmp.Root, "missing");
        Assert.Equal(false, emptyDelRes["ok"]!.GetValue<bool>());
        Assert.Equal("NOT_FOUND", emptyDelRes["errorCode"]!.GetValue<string>());
        var emptyReadRes = CombatConfigStore.Read(emptyTmp.Root, "missing");
        Assert.Equal(false, emptyReadRes["ok"]!.GetValue<bool>());
        Assert.Equal("NOT_FOUND", emptyReadRes["errorCode"]!.GetValue<string>());
        Assert.False(Directory.Exists(emptyAutoCombatDir),
            "Delete/Read on an empty workspace must not create data/auto_combat or .auto_combat.lock.");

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

    private static async Task TestDecoupledDomainsAsync()
    {
        using var tmp = new TempWorkspace("haa_combat_domains");
        await using var runtime = new EngineRuntime(tmp.Root);
        var client = CliEngineClient.FromLocalRuntime(runtime);
        var allowWritePolicy = PermissionPolicy.FromCliArgs(["--allow-run", "--allow-config-write"]);
        var readOnlyPolicy = PermissionPolicy.FromCliArgs(["--read-only"]);

        var writeResps = await RunAsync(client, allowWritePolicy, """
            {"jsonrpc":"2.0","id":1,"method":"combat_config.write","params":{"name":"legacy_flat","content":{"combat":{"auto_skill":true}}}}
            {"jsonrpc":"2.0","id":2,"method":"combat_config.write","params":{"name":"Formations/team_alpha","content":{"type":"formation","team":{"LEADER":{"name":"moritaka","id":5}}}}}
            {"jsonrpc":"2.0","id":3,"method":"combat_config.write","params":{"name":"supports/event_farm","content":{"type":"support","team":{"SUPPORT":{"rule":{"search_level":"free"}}}}}}
            {"jsonrpc":"2.0","id":4,"method":"combat_config.write","params":{"name":"combats/fast_4x","content":{"type":"combat","combat":{"auto_skill":true,"speed_4x":true}}}}
            """);
        Assert.Equal(true, writeResps[1]["result"]!["ok"]!.GetValue<bool>());
        Assert.Equal("formations/team_alpha", writeResps[2]["result"]!["name"]!.GetValue<string>());
        Assert.Equal("supports/event_farm", writeResps[3]["result"]!["name"]!.GetValue<string>());
        Assert.Equal("combats/fast_4x", writeResps[4]["result"]!["name"]!.GetValue<string>());

        Assert.True(File.Exists(Path.Combine(tmp.Root, "data", "auto_combat", "formations", "team_alpha.json")));
        Assert.True(File.Exists(Path.Combine(tmp.Root, "data", "auto_combat", "supports", "event_farm.json")));
        Assert.True(File.Exists(Path.Combine(tmp.Root, "data", "auto_combat", "combats", "fast_4x.json")));

        var listResp = await RunAsync(client, readOnlyPolicy, """
            {"jsonrpc":"2.0","id":5,"method":"combat_config.list","params":{}}
            """);
        var listed = listResp[5]["result"]!["names"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(4, listed.Count);
        Assert.Equal("combats/fast_4x", listed[0]);
        Assert.Equal("formations/team_alpha", listed[1]);
        Assert.Equal("legacy_flat", listed[2]);
        Assert.Equal("supports/event_farm", listed[3]);

        var readResp = await RunAsync(client, readOnlyPolicy, """
            {"jsonrpc":"2.0","id":6,"method":"combat_config.read","params":{"name":"formations/team_alpha"}}
            """);
        Assert.Equal(true, readResp[6]["result"]!["ok"]!.GetValue<bool>());
        Assert.Equal("moritaka", readResp[6]["result"]!["content"]!["team"]!["LEADER"]!["name"]!.GetValue<string>());

        var delResp = await RunAsync(client, allowWritePolicy, """
            {"jsonrpc":"2.0","id":7,"method":"combat_config.delete","params":{"name":"supports/event_farm"}}
            """);
        Assert.Equal(true, delResp[7]["result"]!["ok"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(tmp.Root, "data", "auto_combat", "supports", "event_farm.json")));

        var invalidResps = await RunAsync(client, allowWritePolicy, """
            {"jsonrpc":"2.0","id":8,"method":"combat_config.write","params":{"name":"evil/x","content":{}}}
            {"jsonrpc":"2.0","id":9,"method":"combat_config.write","params":{"name":"formations/a/b","content":{}}}
            {"jsonrpc":"2.0","id":10,"method":"combat_config.write","params":{"name":"formations/../x","content":{}}}
            {"jsonrpc":"2.0","id":11,"method":"combat_config.write","params":{"name":"formations/CON","content":{}}}
            {"jsonrpc":"2.0","id":12,"method":"combat_config.write","params":{"name":"/formations/x","content":{}}}
            {"jsonrpc":"2.0","id":13,"method":"combat_config.write","params":{"name":"formations/","content":{}}}
            {"jsonrpc":"2.0","id":14,"method":"combat_config.write","params":{"name":"formations\\x","content":{}}}
            {"jsonrpc":"2.0","id":15,"method":"combat_config.write","params":{"name":"formations/ foo","content":{}}}
            {"jsonrpc":"2.0","id":16,"method":"combat_config.write","params":{"name":"formations/ CON","content":{}}}
            {"jsonrpc":"2.0","id":17,"method":"combat_config.write","params":{"name":"formations/ foo ","content":{}}}
            {"jsonrpc":"2.0","id":18,"method":"combat_config.write","params":{"name":"formations/   ","content":{}}}
            """);
        for (var id = 8; id <= 18; id++)
            Assert.Equal("INVALID_NAME", invalidResps[id]["result"]!["errorCode"]!.GetValue<string>(), $"Expected INVALID_NAME for id={id}");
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
