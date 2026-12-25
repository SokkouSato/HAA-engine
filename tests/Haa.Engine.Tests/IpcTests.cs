using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;

namespace Haa.Engine.Tests;

public static class IpcTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("IPC: path-scoped pipe name HAA_ENGINE_<hash> is deterministic across path forms", () =>
        {
            var p1 = PathHashing.BuildEnginePipeName(@"D:\Temp\HAA-Install\");
            var p2 = PathHashing.BuildEnginePipeName(@"d:\temp\haa-install");
            Assert.Equal(p1, p2);
            Assert.True(p1.StartsWith("HAA_ENGINE_", StringComparison.Ordinal));
            Assert.Equal("HAA_ENGINE_".Length + 16, p1.Length);
        });

        runner.AddAsync("IPC: >64KB payload roundtrip and 12-way concurrent connections with zero accept gap", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            await using var runtime = new EngineRuntime(ws.Root, assets);
            var pipeName = PathHashing.BuildEnginePipeName(ws.Root);
            await using var server = new EnginePipeServer(runtime, pipeName);
            server.Start();

            var client = new EnginePipeClient(pipeName, TimeSpan.FromSeconds(5));
            Assert.True(await client.TryPingAsync());

            // 1. Construct a >150 KB haa.inventory.v1 snapshot (> 64 KB frame limit test!)
            var largeItems = new Dictionary<string, InventoryItemEntry>(StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 1200; i++)
            {
                largeItems[$"item_large_{i:D4}"] = new InventoryItemEntry(
                    Quantity: i + 1,
                    Name: $"Material Item Description Padding {i:D4} " + new string('X', 80),
                    Category: "material",
                    ObservedAtUtc: now);
            }

            var bigSnapshot = new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "evt-large-frame-001",
                CapturedAtUtc: now,
                Source: "ipc-large-test",
                PlayerSpaceId: "ipc-space",
                Scope: "full",
                Items: largeItems);

            var payloadJson = System.Text.Json.JsonSerializer.Serialize(bigSnapshot, EngineJsonContext.Default.InventorySnapshotV1);
            Assert.True(payloadJson.Length > 128 * 1024, $"Expected payload > 128 KB, got {payloadJson.Length} bytes.");

            var importRes = await client.ImportInventoryAsync(bigSnapshot);
            Assert.True(importRes.Ok, importRes.Message);
            Assert.Equal(1200, importRes.TotalItems);

            // 1b. Query imported inventory via IPC `inventory.query`
            var queryRes = await client.QueryInventoryAsync(new InventoryQueryRequest(
                PlayerSpaceId: "ipc-space",
                NameContains: "0042",
                MinQuantity: 40,
                IncludeResources: false,
                IncludeCharacters: false,
                IncludeArCards: false,
                Limit: 50));
            Assert.True(queryRes.Ok, queryRes.Message);
            Assert.Equal(1, queryRes.ReturnedItemCount);
            Assert.Equal("item_large_0042", queryRes.Spaces[0].Items[0].ItemId);

            // 2. 12 concurrent clients hitting the pipe simultaneously (zero accept gap verification)
            var burstTasks = Enumerable.Range(0, 12)
                .Select(async idx =>
                {
                    var c = new EnginePipeClient(pipeName, TimeSpan.FromSeconds(15));
                    var cat = await c.DescribeCatalogAsync(idx % 2 == 0 ? "zh_cn" : "en_us");
                    Assert.True(cat.Tasks.Count >= 1);
                    var st = await c.GetStateSnapshotAsync();
                    Assert.Equal(runtime.InstallHash, st.InstallHash);
                })
                .ToArray();
            await Task.WhenAll(burstTasks);
        });
    }
}
