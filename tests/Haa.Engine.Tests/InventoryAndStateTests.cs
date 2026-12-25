using Haa.Engine.Abstractions;

namespace Haa.Engine.Tests;

public static class InventoryAndStateTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("AppStateReader: reads HAA state.json, computes freshness, and rejects future timestamps", () =>
        {
            using var ws = new TempWorkspace();
            var dataDir = Path.Combine(ws.Root, "data");
            Directory.CreateDirectory(dataDir);

            var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var freshTs = now.AddMinutes(-5).ToUnixTimeSeconds();
            var futureTs = now.AddMinutes(10).ToUnixTimeSeconds();

            File.WriteAllText(Path.Combine(dataDir, "state.json"), $$"""
            {
              "HAA": {
                "resources": {
                  "AP": { "value": 88, "upper_limit": 120, "last_updated": {{freshTs}} },
                  "DP": { "value": 3, "last_updated": {{futureTs}} },
                  "Stone": 250,
                  "RF": 1400,
                  "Coin": 987654
                },
                "weekly_missions": { "login": { "current": 5, "target": 5, "completed": true } }
              }
            }
            """);

            var reader = new AppStateReader();
            var snap = reader.ReadAppState(ws.Root, TimeSpan.FromMinutes(30), now);

            Assert.True(snap.Exists);
            Assert.Equal("HAA", snap.SourceSection);
            Assert.NotNull(snap.Ap);
            Assert.Equal(88, snap.Ap!.Value);
            Assert.Equal(120, snap.Ap.UpperLimit);
            Assert.True(snap.Ap.IsFresh);
            Assert.False(snap.Ap.IsFutureTimestamp);

            // Future timestamp on DP MUST be rejected (IsFutureTimestamp=true, IsFresh=false)
            Assert.NotNull(snap.Dp);
            Assert.True(snap.Dp!.IsFutureTimestamp);
            Assert.False(snap.Dp.IsFresh);
            Assert.True(snap.Warnings.Any(w => w.Contains("future timestamp", StringComparison.OrdinalIgnoreCase)));

            Assert.Equal(250L, snap.Stone);
            Assert.Equal(1400L, snap.Rf);
            Assert.Equal(987654L, snap.Coin);
        });

        runner.Add("InventoryStore: haa.inventory.v1 import, idempotent eventId dedup, monotonic timestamp protection, and partial/full merge", () =>
        {
            using var ws = new TempWorkspace();
            var store = new InventoryStore(ws.Root);

            var t1 = new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
            var t2 = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var t3 = new DateTimeOffset(2026, 12, 25, 11, 0, 0, TimeSpan.Zero);
            var now = new DateTimeOffset(2026, 12, 25, 11, 1, 0, TimeSpan.Zero);

            // 1. Initial full import at t2
            var snap1 = new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "evt-001",
                CapturedAtUtc: t2,
                Source: "haa-mitm-reader",
                PlayerSpaceId: "player-main",
                Scope: "full",
                Resources: new Dictionary<string, InventoryResourceValue?>
                {
                    ["coin"] = new(500000, null, t2),
                    ["stone"] = new(120, null, t2)
                },
                Items: new Dictionary<string, InventoryItemEntry>
                {
                    ["item_1001"] = new(10, "Fire Seed", "material", t2),
                    ["item_1002"] = new(5, "Water Seed", "material", t2)
                },
                Characters:
                [
                    new InventoryCharacterEntry("char_101", Level: 70, LimitBreak: 3, SkillLevel: 100, ObservedAtUtc: t2)
                ],
                ArCards:
                [
                    new InventoryArCardEntry("ar_201", Level: 50, LimitBreak: 2, ObservedAtUtc: t2)
                ],
                Provenance: new InventoryProvenance("haa-mitm-reader", "0.1.0", "proxy-export", "test"));

            var r1 = store.Import(snap1, now);
            Assert.True(r1.Ok);
            Assert.False(r1.Duplicate);
            Assert.Equal(2, r1.TotalItems);
            Assert.Equal(1, r1.TotalCharacters);
            Assert.Equal(1, r1.TotalArCards);

            // 2. Duplicate eventId MUST be idempotent
            var rDup = store.Import(snap1, now);
            Assert.True(rDup.Ok);
            Assert.True(rDup.Duplicate);
            Assert.Equal(0, rDup.AppliedCount);

            // 3. Older snapshot at t1 MUST NOT overwrite newer t2 facts (monotonic timestamp protection)
            var staleSnap = new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "evt-002-stale",
                CapturedAtUtc: t1,
                Source: "old-export",
                PlayerSpaceId: "player-main",
                Scope: "partial",
                Items: new Dictionary<string, InventoryItemEntry>
                {
                    ["item_1001"] = new(1, "Fire Seed", "material", t1),
                    ["item_1003"] = new(99, "Wind Seed", "material", t1)
                });

            var rStale = store.Import(staleSnap, now);
            Assert.True(rStale.Ok);
            Assert.Equal(1, rStale.SkippedStaleCount);
            Assert.Equal(1, rStale.AppliedCount);
            var space = store.GetPlayerSpace("player-main")!;
            Assert.Equal(10, space.Items["item_1001"].Value.Quantity); // Preserved newer t2 value!
            Assert.Equal(99, space.Items["item_1003"].Value.Quantity); // Added absent item

            // 4. Newer partial update at t3 updates item_1001 only
            var newerPartial = new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "evt-003-partial",
                CapturedAtUtc: t3,
                Source: "ocr",
                PlayerSpaceId: "player-main",
                Scope: "partial",
                Items: new Dictionary<string, InventoryItemEntry>
                {
                    ["item_1001"] = new(25, "Fire Seed", "material", t3)
                });
            var rPartial = store.Import(newerPartial, now);
            Assert.True(rPartial.Ok);
            Assert.Equal(3, rPartial.TotalItems);
            Assert.Equal(25, store.GetPlayerSpace("player-main")!.Items["item_1001"].Value.Quantity);

            // 5. Full snapshot at t2+30m prunes older absent items (item_1002 at t2, item_1003 at t1)
            //    while PRESERVING item_1001 observed at newer t3!
            var t2Mid = t2.AddMinutes(30);
            var fullMid = new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "evt-004-full",
                CapturedAtUtc: t2Mid,
                Source: "mitm",
                PlayerSpaceId: "player-main",
                Scope: "full",
                Items: new Dictionary<string, InventoryItemEntry>
                {
                    ["item_2000"] = new(4, "New Relic", "material", t2Mid)
                });
            var rFull = store.Import(fullMid, now);
            Assert.True(rFull.Ok);
            Assert.True(rFull.PrunedCount >= 2);
            var reloaded = new InventoryStore(ws.Root);
            var reloadedSpace = reloaded.GetPlayerSpace("player-main")!;
            Assert.True(reloadedSpace.Items.ContainsKey("item_1001"), "Newer t3 item must survive older full snapshot.");
            Assert.True(reloadedSpace.Items.ContainsKey("item_2000"));
            Assert.False(reloadedSpace.Items.ContainsKey("item_1002"));
            Assert.False(reloadedSpace.Items.ContainsKey("item_1003"));

            // 6. Reject future timestamp and bad schemaVersion
            var futureSnap = snap1 with { EventId = "evt-future", CapturedAtUtc = now.AddMinutes(5) };
            var rFuture = store.Import(futureSnap, now);
            Assert.False(rFuture.Ok);
            Assert.Equal("FUTURE_TIMESTAMP_REJECTED", rFuture.ErrorCode);

            var badVer = snap1 with { SchemaVersion = 2, EventId = "evt-v2" };
            var rBadVer = store.Import(badVer, now);
            Assert.False(rBadVer.Ok);
            Assert.Equal("UNSUPPORTED_SCHEMA_VERSION", rBadVer.ErrorCode);
        });

        runner.Add("InventoryStore: imports HAA-mitm-reader canonical haa.inventory.v1 JSON (scalar/null resources and numeric IDs)", () =>
        {
            using var ws = new TempWorkspace();
            var store = new InventoryStore(ws.Root);
            var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

            const string mitmReaderJson = """
            {
              "schemaVersion": 1,
              "eventId": "sha256-0123456789abcdef0123456789abcdef",
              "capturedAtUtc": "2026-12-25T11:30:00Z",
              "source": "haa-mitm-reader",
              "playerSpaceId": "ps_a1b2c3d4e5f60718",
              "scope": "full",
              "resources": {
                "ap": 88,
                "apMax": 120,
                "dp": 3,
                "coin": 543210,
                "stone": 77,
                "rf": null
              },
              "items": {
                "1001": { "quantity": 12, "name": "Fire Seed", "category": "material", "observedAtUtc": "2026-12-25T11:30:00Z" }
              },
              "characters": [
                { "cardId": 100101, "level": 70, "limitBreak": 3, "skillLevel": 100, "observedAtUtc": "2026-12-25T11:30:00Z" }
              ],
              "arCards": [
                { "arId": 200201, "level": 50, "limitBreak": 2, "observedAtUtc": "2026-12-25T11:30:00Z" }
              ],
              "provenance": {
                "captureTool": "haa-mitm-reader",
                "endpoints": ["/api/mypage"]
              }
            }
            """;

            var parsed = System.Text.Json.JsonSerializer.Deserialize(mitmReaderJson, EngineJsonContext.Default.InventorySnapshotV1);
            Assert.NotNull(parsed);
            var res = store.Import(parsed!, now);
            Assert.True(res.Ok, res.Message);
            Assert.Equal(1, res.TotalItems);
            Assert.Equal(1, res.TotalCharacters);
            Assert.Equal(1, res.TotalArCards);

            var space = store.GetPlayerSpace("ps_a1b2c3d4e5f60718")!;
            Assert.Equal(543210L, space.Resources["coin"].Value.Value);
            Assert.Equal(88L, space.Resources["ap"].Value.Value);
            Assert.False(space.Resources.ContainsKey("rf"));
            Assert.True(space.Characters.ContainsKey("100101"));
            Assert.True(space.ArCards.ContainsKey("200201"));
        });

        runner.Add("InventoryStore.Query: filters by playerSpaceId, itemId, nameContains, category, minQuantity, cardId, arId, includes, and limit", () =>
        {
            using var ws = new TempWorkspace();
            var store = new InventoryStore(ws.Root);
            var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

            store.Import(new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "evt-q-1",
                CapturedAtUtc: now.AddMinutes(-2),
                Source: "haa-mitm-reader",
                PlayerSpaceId: "space-a",
                Scope: "full",
                Resources: new Dictionary<string, InventoryResourceValue?>
                {
                    ["ap"] = new(90, 120, now.AddMinutes(-2)),
                    ["coin"] = new(500000, null, now.AddMinutes(-2))
                },
                Items: new Dictionary<string, InventoryItemEntry>
                {
                    ["1001"] = new(15, "Fire Seed", "material", now.AddMinutes(-2)),
                    ["1002"] = new(3, "Water Seed", "material", now.AddMinutes(-2)),
                    ["2001"] = new(2, "Lil Salomon Ticket", "ticket", now.AddMinutes(-2))
                },
                Characters:
                [
                    new InventoryCharacterEntry("100101", 70, 3, 100, now.AddMinutes(-2)),
                    new InventoryCharacterEntry("100102", 50, 1, 80, now.AddMinutes(-2))
                ],
                ArCards:
                [
                    new InventoryArCardEntry("200201", 50, 2, now.AddMinutes(-2))
                ]), now);

            store.Import(new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "evt-q-2",
                CapturedAtUtc: now.AddMinutes(-1),
                Source: "haa-mitm-reader",
                PlayerSpaceId: "space-b",
                Scope: "full",
                Items: new Dictionary<string, InventoryItemEntry>
                {
                    ["1001"] = new(99, "Fire Seed", "material", now.AddMinutes(-1))
                }), now);

            // 1. Filter by playerSpaceId + nameContains (case-insensitive) + minQuantity + include toggles
            var q1 = store.Query(new InventoryQueryRequest(
                PlayerSpaceId: "space-a",
                NameContains: "seed",
                Category: "MATERIAL",
                MinQuantity: 10,
                IncludeResources: false,
                IncludeItems: true,
                IncludeCharacters: false,
                IncludeArCards: false));
            Assert.True(q1.Ok);
            Assert.Equal(1, q1.TotalSpacesMatched);
            Assert.Equal(0, q1.ReturnedResourceCount);
            Assert.Equal(1, q1.ReturnedItemCount);
            Assert.Equal("1001", q1.Spaces[0].Items[0].ItemId);
            Assert.Equal(15, q1.Spaces[0].Items[0].Quantity);

            // 2. Filter by cardId and arId
            var q2 = store.Query(new InventoryQueryRequest(
                PlayerSpaceId: "space-a",
                CardId: "100101",
                ArId: "200201",
                IncludeResources: false,
                IncludeItems: false,
                IncludeCharacters: true,
                IncludeArCards: true));
            Assert.True(q2.Ok);
            Assert.Equal(1, q2.ReturnedCharacterCount);
            Assert.Equal("100101", q2.Spaces[0].Characters[0].CardId);
            Assert.Equal(1, q2.ReturnedArCardCount);
            Assert.Equal("200201", q2.Spaces[0].ArCards[0].ArId);

            // 3. Filter by itemId across all spaces
            var q3 = store.Query(new InventoryQueryRequest(
                ItemId: "1001",
                IncludeResources: false,
                IncludeCharacters: false,
                IncludeArCards: false));
            Assert.True(q3.Ok);
            Assert.Equal(2, q3.TotalSpacesMatched);
            Assert.Equal(2, q3.ReturnedItemCount);

            // 4. Limit and truncation
            var qTrunc = store.Query(new InventoryQueryRequest(PlayerSpaceId: "space-a", Limit: 2));
            Assert.True(qTrunc.Ok);
            Assert.True(qTrunc.Truncated);
            Assert.Equal(2, qTrunc.ReturnedResourceCount + qTrunc.ReturnedItemCount + qTrunc.ReturnedCharacterCount + qTrunc.ReturnedArCardCount);

            // 5. Negative minQuantity rejected
            var qBad = store.Query(new InventoryQueryRequest(MinQuantity: -1));
            Assert.False(qBad.Ok);
            Assert.Equal("INVALID_QUERY_FILTER", qBad.ErrorCode);
        });
    }
}
