using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;
using Haa.Engine.NativeAgent;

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

        runner.Add("AtomicStateStore: sparse partial updates omit unread keys and preserve unrelated sections", () =>
        {
            using var ws = new TempWorkspace();
            var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var store = new AtomicStateStore(ws.Root);
            var reader = new AppStateReader();

            // Empty update should be a no-op and not create state.json
            Assert.False(store.UpdateResources(new HomepageResourceUpdate(), now));
            Assert.False(File.Exists(store.StateFilePath));

            // 1. Single-metric DP update on missing state.json creates only DP (no AP/Stone/RF/Coin zero defaults)
            Assert.True(store.UpdateResources(new HomepageResourceUpdate(DpValue: 4), now));

            var raw1 = JsonNode.Parse(File.ReadAllText(store.StateFilePath))!.AsObject();
            var res1 = raw1["HAA"]!["resources"]!.AsObject();
            Assert.True(res1.ContainsKey("DP"));
            Assert.False(res1.ContainsKey("AP"), "AP must not be zero-initialized on DP-only update.");
            Assert.False(res1.ContainsKey("Stone"), "Stone must not be zero-initialized on DP-only update.");
            Assert.False(res1.ContainsKey("RF"), "RF must not be zero-initialized on DP-only update.");
            Assert.False(res1.ContainsKey("Coin"), "Coin must not be zero-initialized on DP-only update.");

            var snap1 = reader.ReadAppState(ws.Root, TimeSpan.FromMinutes(30), now.AddSeconds(5));
            Assert.True(snap1.Exists);
            Assert.Equal("HAA", snap1.SourceSection);
            Assert.NotNull(snap1.Dp);
            Assert.Equal(4, snap1.Dp!.Value);
            Assert.True(snap1.Dp.IsFresh);
            Assert.Null(snap1.Ap);
            Assert.Null(snap1.Stone);
            Assert.Null(snap1.Rf);
            Assert.Null(snap1.Coin);
            Assert.Equal(0, snap1.Warnings.Count, $"Expected zero warnings, got: {string.Join("; ", snap1.Warnings)}");

            // 2. Subsequent Stone-only update preserves DP and still leaves AP/RF/Coin absent
            Assert.True(store.UpdateResources(new HomepageResourceUpdate(Stone: 320), now.AddSeconds(10)));
            var raw2 = JsonNode.Parse(File.ReadAllText(store.StateFilePath))!.AsObject();
            var res2 = raw2["HAA"]!["resources"]!.AsObject();
            Assert.True(res2.ContainsKey("DP"));
            Assert.True(res2.ContainsKey("Stone"));
            Assert.False(res2.ContainsKey("AP"));
            Assert.False(res2.ContainsKey("RF"));
            Assert.False(res2.ContainsKey("Coin"));

            var snap2 = reader.ReadAppState(ws.Root, TimeSpan.FromMinutes(30), now.AddSeconds(15));
            Assert.Equal(4, snap2.Dp!.Value);
            Assert.Equal(320L, snap2.Stone);
            Assert.Null(snap2.Ap);
            Assert.Null(snap2.Rf);
            Assert.Null(snap2.Coin);
            Assert.Equal(0, snap2.Warnings.Count);

            // 3. Partial update preserves weekly_missions, custom HAA keys, and legacy MAH section
            File.WriteAllText(store.StateFilePath, """
            {
              "MAH": { "legacy_flag": true },
              "HAA": {
                "weekly_missions": { "login": { "current": 3, "target": 5 } },
                "custom_section": "keep-me"
              },
              "top_level_other": 42
            }
            """);

            Assert.True(store.UpdateResources(new HomepageResourceUpdate(Rf: 1500), now.AddSeconds(20)));
            var raw3 = JsonNode.Parse(File.ReadAllText(store.StateFilePath))!.AsObject();
            Assert.Equal(42, raw3["top_level_other"]!.GetValue<int>());
            Assert.True(raw3["MAH"]!["legacy_flag"]!.GetValue<bool>());
            Assert.Equal("keep-me", raw3["HAA"]!["custom_section"]!.GetValue<string>());
            Assert.Equal(3, raw3["HAA"]!["weekly_missions"]!["login"]!["current"]!.GetValue<int>());
            var res3 = raw3["HAA"]!["resources"]!.AsObject();
            Assert.Equal(1500, res3["RF"]!.GetValue<int>());
            Assert.False(res3.ContainsKey("DP"));
            Assert.False(res3.ContainsKey("AP"));
            Assert.False(res3.ContainsKey("Stone"));
        });

        runner.Add("AtomicStateStore: fails closed on malformed, empty, non-object, or locked existing state.json without truncating", () =>
        {
            using var ws = new TempWorkspace();
            var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var store = new AtomicStateStore(
                ws.Root,
                lockTimeout: TimeSpan.FromMilliseconds(150),
                maxIoRetries: 2,
                initialRetryDelay: TimeSpan.FromMilliseconds(10));

            Directory.CreateDirectory(Path.GetDirectoryName(store.StateFilePath)!);

            // 1. Malformed JSON
            const string malformed = """{"HAA": {"weekly_missions": {"login": 1}, broken""";
            File.WriteAllText(store.StateFilePath, malformed);
            var malformedThrew = false;
            try
            {
                store.UpdateResources(new HomepageResourceUpdate(Stone: 100), now);
            }
            catch (InvalidDataException)
            {
                malformedThrew = true;
            }
            Assert.True(malformedThrew, "Expected InvalidDataException for malformed state.json.");
            Assert.Equal(malformed, File.ReadAllText(store.StateFilePath), "Malformed state.json must not be overwritten.");

            // 2. Empty/whitespace existing file
            const string emptyContent = "   \n  ";
            File.WriteAllText(store.StateFilePath, emptyContent);
            var emptyThrew = false;
            try
            {
                store.UpdateResources(new HomepageResourceUpdate(Stone: 100), now);
            }
            catch (InvalidDataException)
            {
                emptyThrew = true;
            }
            Assert.True(emptyThrew, "Expected InvalidDataException for empty existing state.json.");
            Assert.Equal(emptyContent, File.ReadAllText(store.StateFilePath), "Empty state.json must not be overwritten.");

            // 3. Non-object JSON root
            const string arrayRoot = "[1, 2, 3]";
            File.WriteAllText(store.StateFilePath, arrayRoot);
            var nonObjectThrew = false;
            try
            {
                store.UpdateResources(new HomepageResourceUpdate(Stone: 100), now);
            }
            catch (InvalidDataException)
            {
                nonObjectThrew = true;
            }
            Assert.True(nonObjectThrew, "Expected InvalidDataException for non-object JSON root.");
            Assert.Equal(arrayRoot, File.ReadAllText(store.StateFilePath), "Non-object state.json must not be overwritten.");

            // 4. Existing state.json held exclusively locked beyond retry budget
            const string validState = """{"HAA":{"weekly_missions":{"login":5},"resources":{"Stone":77}}}""";
            File.WriteAllText(store.StateFilePath, validState);
            using (new FileStream(store.StateFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var ioThrew = false;
                try
                {
                    store.UpdateResources(new HomepageResourceUpdate(Stone: 999), now);
                }
                catch (IOException)
                {
                    ioThrew = true;
                }
                Assert.True(ioThrew, "Expected IOException when existing state.json remains exclusively locked.");
            }
            Assert.Equal(validState, File.ReadAllText(store.StateFilePath), "Locked state.json must not be truncated or modified.");
        });

        runner.AddAsync("AtomicStateStore: cross-process lock serializes multi-instance concurrent writes and handles external lock contention", async () =>
        {
            using var ws = new TempWorkspace();
            var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var seedStore = new AtomicStateStore(ws.Root);
            Directory.CreateDirectory(Path.GetDirectoryName(seedStore.StateFilePath)!);
            File.WriteAllText(seedStore.StateFilePath, """
            {
              "external_root": "preserved",
              "MAH": { "legacy_id": 7 },
              "HAA": {
                "weekly_missions": { "quest_1": { "current": 2, "target": 5 } },
                "custom_keep": "intact"
              }
            }
            """);

            // 1. Multi-instance concurrent read-modify-write stress (separate AtomicStateStore instances -> separate _fileLock)
            const int iterations = 20;
            var writers = new Task[]
            {
                Task.Run(() =>
                {
                    var s = new AtomicStateStore(ws.Root, TimeSpan.FromSeconds(15));
                    for (var i = 1; i <= iterations; i++)
                        Assert.True(s.UpdateResources(new HomepageResourceUpdate(Stone: i), now.AddSeconds(i)));
                }),
                Task.Run(() =>
                {
                    var s = new AtomicStateStore(ws.Root, TimeSpan.FromSeconds(15));
                    for (var i = 1; i <= iterations; i++)
                        Assert.True(s.UpdateResources(new HomepageResourceUpdate(Rf: 100 + i), now.AddSeconds(i)));
                }),
                Task.Run(() =>
                {
                    var s = new AtomicStateStore(ws.Root, TimeSpan.FromSeconds(15));
                    for (var i = 1; i <= iterations; i++)
                        Assert.True(s.UpdateResources(new HomepageResourceUpdate(Coin: 1000 + i), now.AddSeconds(i)));
                }),
                Task.Run(() =>
                {
                    var s = new AtomicStateStore(ws.Root, TimeSpan.FromSeconds(15));
                    for (var i = 1; i <= iterations; i++)
                        Assert.True(s.UpdateResources(new HomepageResourceUpdate(ApValue: 50 + i, ApUpperLimit: 120), now.AddSeconds(i)));
                }),
                Task.Run(() =>
                {
                    var s = new AtomicStateStore(ws.Root, TimeSpan.FromSeconds(15));
                    for (var i = 1; i <= iterations; i++)
                        Assert.True(s.UpdateResources(new HomepageResourceUpdate(DpValue: (i % 5) + 1), now.AddSeconds(i)));
                })
            };

            await Task.WhenAll(writers);

            var finalRoot = JsonNode.Parse(File.ReadAllText(seedStore.StateFilePath))!.AsObject();
            Assert.Equal("preserved", finalRoot["external_root"]!.GetValue<string>());
            Assert.Equal(7, finalRoot["MAH"]!["legacy_id"]!.GetValue<int>());
            Assert.Equal("intact", finalRoot["HAA"]!["custom_keep"]!.GetValue<string>());
            Assert.Equal(2, finalRoot["HAA"]!["weekly_missions"]!["quest_1"]!["current"]!.GetValue<int>());
            Assert.Equal(iterations, finalRoot["HAA"]!["resources"]!["Stone"]!.GetValue<int>());
            Assert.Equal(100 + iterations, finalRoot["HAA"]!["resources"]!["RF"]!.GetValue<int>());
            Assert.Equal(1000 + iterations, finalRoot["HAA"]!["resources"]!["Coin"]!.GetValue<int>());
            Assert.Equal(50 + iterations, finalRoot["HAA"]!["resources"]!["AP"]!["value"]!.GetValue<int>());
            Assert.Equal(0, Directory.GetFiles(Path.GetDirectoryName(seedStore.StateFilePath)!, "*.tmp").Length);

            // 2. Transient external lock on data/.state.json.lock delays write then succeeds cleanly
            using (var externalLock = new FileStream(seedStore.LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var delayedWrite = Task.Run(() =>
                {
                    var s = new AtomicStateStore(ws.Root);
                    return s.UpdateResources(new HomepageResourceUpdate(Stone: 999), now.AddMinutes(1));
                });

                await Task.Delay(80);
                Assert.False(delayedWrite.IsCompleted, "Write must block while external lock file is held.");
                externalLock.Dispose();

                Assert.True(await delayedWrite);
            }

            var afterUnlock = JsonNode.Parse(File.ReadAllText(seedStore.StateFilePath))!.AsObject();
            Assert.Equal(999, afterUnlock["HAA"]!["resources"]!["Stone"]!.GetValue<int>());
            Assert.Equal(2, afterUnlock["HAA"]!["weekly_missions"]!["quest_1"]!["current"]!.GetValue<int>());

            // 3. Persistent external lock exceeding lockTimeout fails closed with IOException without touching state.json
            var beforeTimeoutRaw = File.ReadAllText(seedStore.StateFilePath);
            using (new FileStream(seedStore.LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var shortTimeoutStore = new AtomicStateStore(
                    ws.Root,
                    lockTimeout: TimeSpan.FromMilliseconds(120),
                    maxIoRetries: 2,
                    initialRetryDelay: TimeSpan.FromMilliseconds(10));

                var timedOut = false;
                try
                {
                    shortTimeoutStore.UpdateResources(new HomepageResourceUpdate(Stone: 12345), now.AddMinutes(2));
                }
                catch (IOException)
                {
                    timedOut = true;
                }
                Assert.True(timedOut, "Expected IOException when cross-process lock cannot be acquired before timeout.");
            }
            Assert.Equal(beforeTimeoutRaw, File.ReadAllText(seedStore.StateFilePath));
        });

        runner.AddAsync("AppStateReader: reads cleanly under concurrent AtomicStateStore writes and transient sharing locks", async () =>
        {
            using var ws = new TempWorkspace();
            var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
            var store = new AtomicStateStore(ws.Root);
            var reader = new AppStateReader();

            Directory.CreateDirectory(Path.GetDirectoryName(store.StateFilePath)!);
            File.WriteAllText(store.StateFilePath, """
            {
              "HAA": {
                "weekly_missions": { "login": { "current": 5, "target": 5 } },
                "resources": {
                  "Stone": 10
                }
              }
            }
            """);

            using var cts = new CancellationTokenSource();
            var readerErrors = new System.Collections.Concurrent.ConcurrentBag<string>();
            var readCount = 0;

            var readerTasks = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var snap = reader.ReadAppState(ws.Root, TimeSpan.FromMinutes(30), now.AddSeconds(30));
                    Interlocked.Increment(ref readCount);
                    if (!snap.Exists || snap.SourceSection != "HAA" || snap.Warnings.Count > 0 || snap.WeeklyMissionsJson is null)
                    {
                        readerErrors.Add($"Exists={snap.Exists}, Section={snap.SourceSection}, Warnings=[{string.Join("; ", snap.Warnings)}]");
                    }
                }
            })).ToArray();

            for (var i = 1; i <= 50; i++)
            {
                Assert.True(store.UpdateResources(new HomepageResourceUpdate(Stone: 10 + i, DpValue: (i % 5) + 1), now.AddSeconds(i % 20)));
            }

            cts.Cancel();
            await Task.WhenAll(readerTasks);

            Assert.True(readCount > 0, "Expected concurrent reads to execute.");
            Assert.Equal(0, readerErrors.Count, $"Concurrent AppStateReader errors: {string.Join(" | ", readerErrors.Take(5))}");

            // Transient exclusive FileShare.None lock on state.json is retried and succeeds with zero warnings
            using (var exclusive = new FileStream(store.StateFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var readTask = Task.Run(() => reader.ReadAppState(ws.Root, TimeSpan.FromMinutes(30), now.AddSeconds(30)));
                await Task.Delay(50);
                exclusive.Dispose();

                var snap = await readTask;
                Assert.True(snap.Exists);
                Assert.Equal("HAA", snap.SourceSection);
                Assert.Equal(60L, snap.Stone);
                Assert.Equal(0, snap.Warnings.Count, $"Expected zero warnings after transient lock retry, got: {string.Join("; ", snap.Warnings)}");
            }

            // Transient FileNotFoundException window while .state.json.lock exists (Windows File.Replace gap) is retried cleanly
            var movedAside = store.StateFilePath + ".aside";
            File.Move(store.StateFilePath, movedAside);
            try
            {
                var readTask = Task.Run(() => reader.ReadAppState(ws.Root, TimeSpan.FromMinutes(30), now.AddSeconds(30)));
                await Task.Delay(35);
                File.Move(movedAside, store.StateFilePath);

                var snap = await readTask;
                Assert.True(snap.Exists);
                Assert.Equal("HAA", snap.SourceSection);
                Assert.Equal(60L, snap.Stone);
                Assert.Equal(0, snap.Warnings.Count, $"Expected zero warnings after transient replace gap retry, got: {string.Join("; ", snap.Warnings)}");
            }
            finally
            {
                if (File.Exists(movedAside) && !File.Exists(store.StateFilePath))
                    File.Move(movedAside, store.StateFilePath);
            }

            // Missing workspace state.json (no .state.json.lock) returns Exists=false immediately
            using var emptyWs = new TempWorkspace();
            var missingSnap = reader.ReadAppState(emptyWs.Root, TimeSpan.FromMinutes(30), now.AddSeconds(30));
            Assert.False(missingSnap.Exists);
            Assert.Equal(0, missingSnap.Warnings.Count);
        });
    }
}
