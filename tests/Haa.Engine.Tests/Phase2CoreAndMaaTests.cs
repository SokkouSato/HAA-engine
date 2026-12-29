using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;
using Haa.Engine.Maa;

namespace Haa.Engine.Tests;

public static class Phase2CoreAndMaaTests
{
    private sealed class FakeAdbEnv(params string[] paths) : IAdbEnvironment
    {
        public bool FileExists(string path) => paths.Contains(path, StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath) => paths;
    }

    private sealed class FakeAdbRunner : IAdbCommandRunner
    {
        public Task<AdbTextCommandResult> RunTextAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AdbTextCommandResult(0, "List of devices attached\nemulator-5554 device\n", "", false));

        public Task<AdbBinaryCommandResult> RunBinaryAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AdbBinaryCommandResult(0, [], "", false));
    }

    private sealed class LogWritingMaaSession(int logFileCount) : IMaaNativeSession
    {
        private string? _logDir;

        public string FrameworkVersion => "v6.0.0-test";
        public bool IsConnected => true;
        public bool IsResourceLoaded => true;
        public bool IsTaskerInited => true;
        public bool IsAgentConnected => false;
        public event Action<MaaNativeEvent>? TaskerEvent { add { } remove { } }

        public void ConfigureGlobal(string logDir) => _logDir = logDir;
        public int RegisterCustomHandlers(MaaCustomHandlerRegistry registry) => 0;
        public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> ConnectControllerAsync(
            string adbPath,
            string deviceAddress,
            int displayShortSide,
            TimeSpan timeout,
            CancellationToken ct,
            string? agentBinaryPath = null) => Task.FromResult(true);

        public Task<MaaCapturedFrameInfo?> CaptureScreenAsync(TimeSpan timeout, CancellationToken ct)
            => Task.FromResult<MaaCapturedFrameInfo?>(new MaaCapturedFrameInfo(1280, 720, 3, 1280 * 720 * 3));

        public (int Width, int Height)? GetResolution() => (1280, 720);
        public string? GetDeviceUuid() => "uuid-test";
        public string PrepareAgentClient(int timeoutMs, bool useTcp = true, string? preferredIdentifier = null) => "id";
        public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(false);
        public void DisconnectAgent() { }

        public Task<MaaNativeTaskResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(_logDir))
            {
                Directory.CreateDirectory(_logDir);
                var baseTime = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
                for (var i = 0; i < logFileCount; i++)
                {
                    var path = Path.Combine(_logDir, $"maa_{i:D3}.log");
                    File.WriteAllText(path, $"log line {i}");
                    File.SetLastWriteTimeUtc(path, baseTime.AddSeconds(i));
                }
                var lockFile = Path.Combine(_logDir, "maa.lock");
                File.WriteAllText(lockFile, "lock");
                File.SetLastWriteTimeUtc(lockFile, baseTime.AddDays(-1));
            }
            return Task.FromResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
        }

        public void PostStop() { }
        public void Dispose() { }
    }

    private sealed class FakeSessionFactory(MaaRuntimeProbeResult probe, IMaaNativeSession session) : IMaaNativeSessionFactory
    {
        public MaaRuntimeProbeResult ProbeRuntime(string? configuredRuntimeDir, string workspaceRoot) => probe;
        public IMaaNativeSession CreateSession(string runtimeDirectory) => session;
    }

    private sealed class FakeDeviceProvider : IDeviceProvider
    {
        public Task<DeviceDiscoverResult> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DeviceDiscoverResult([new DeviceInfo("emu-1", "emu-1", "adb", true, "1280x720", null)], DateTimeOffset.UtcNow));

        public Task<ScreenCaptureResult> CaptureScreenAsync(string deviceId, string? reason = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScreenCaptureResult(false, "NOT_USED", "not used", null, null, 0, 0, null, null, DateTimeOffset.UtcNow));
    }

    public static void Register(TestRunner runner)
    {
        runner.AddAsync("Phase2 CatalogOverrides: applies *.patch.json in Ordinal order, deep-merges pipeline_override, invalidates cache, and EngineRuntime passes RootDirectory", TestCatalogOverridesAndCacheAsync);
        runner.Add("Phase2 CatalogOverrides: fails closed on forbidden keys, non-object root, unsupported keys, and unsafe path escapes", TestCatalogOverridesFailClosed);
        runner.Add("Phase2 InventoryStore: pre-validates all sections all-or-nothing (future timestamps and negative item quantities) and bounds AppliedEventIds to 512", TestInventoryAllOrNothingAndBoundedEvents);
        runner.AddAsync("Phase2 MaaDiagnostics: emits maa.agent_binary as ok when directory exists and info when missing", TestMaaAgentBinaryDiagnosticsAsync);
        runner.AddAsync("Phase2 MaaExecutionBackend: PruneLogDirectory respects file count, byte limit, excludes .lock files, and runs on teardown", TestMaaLogDirectoryPruningAsync);
    }

    private static async Task TestCatalogOverridesAndCacheAsync()
    {
        using var ws = new TempWorkspace("haa_p2_overrides");
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
        var overridesDir = Path.Combine(ws.Root, "overrides");
        Directory.CreateDirectory(overridesDir);

        // 01 sets default_case to challenge_count and patches stage.coin.n3 (object-keyed cases)
        var patch01 = Path.Combine(overridesDir, "01_base.patch.json");
        File.WriteAllText(patch01, """
        {
          "option": {
            "challenge_goal": {
              "default_case": "challenge_count"
            },
            "choose_stage_AP": {
              "cases": {
                "金币n3": {
                  "pipeline_override": {
                    "Combat.Select": { "max_hit": 3 },
                    "Extra.Node": { "enabled": true }
                  }
                }
              }
            }
          }
        }
        """);

        // 02 overrides default_case back to consume_ap and adds another key via array-form cases
        var patch02 = Path.Combine(overridesDir, "02_override.patch.json");
        File.WriteAllText(patch02, """
        {
          "option": {
            "challenge_goal": {
              "default_case": "consume_ap"
            },
            "choose_stage_AP": {
              "cases": [
                {
                  "name": "金币n3",
                  "pipeline_override": {
                    "Combat.Select": { "max_hit": 7 },
                    "Extra.Second": { "repeat": 2 }
                  }
                }
              ]
            }
          }
        }
        """);

        var loader = new CatalogLoader();

        // Without workspaceRoot, overrides are NOT applied.
        var baseDoc = loader.Load(assets, "zh_cn");
        Assert.Equal("consume_ap", baseDoc.Options["challenge_goal"].DefaultCase);
        var baseCasePo = baseDoc.Options["choose_stage_AP"].Cases.First(c => c.Name == "金币n3").PipelineOverride!;
        Assert.Null(baseCasePo["Extra.Node"]);

        // With workspaceRoot, 01 then 02 apply in Ordinal order.
        var patchedDoc = loader.Load(assets, "zh_cn", bypassCache: false, workspaceRoot: ws.Root);
        Assert.Equal("consume_ap", patchedDoc.Options["challenge_goal"].DefaultCase);
        var patchedCasePo = patchedDoc.Options["choose_stage_AP"].Cases.First(c => c.Name == "金币n3").PipelineOverride!;
        Assert.Equal("DailyRes.Coin.Entry", patchedCasePo["Combat.Select"]!["next"]!.GetValue<string>());
        Assert.Equal(7, patchedCasePo["Combat.Select"]!["max_hit"]!.GetValue<int>());
        Assert.True(patchedCasePo["Extra.Node"]!["enabled"]!.GetValue<bool>());
        Assert.Equal(2, patchedCasePo["Extra.Second"]!["repeat"]!.GetValue<int>());

        // Editing patch02 invalidates cache without bypassCache=true.
        File.WriteAllText(patch02, """
        {
          "option": {
            "challenge_goal": {
              "default_case": "challenge_count"
            }
          }
        }
        """);
        File.SetLastWriteTimeUtc(patch02, DateTime.UtcNow.AddSeconds(5));

        var reloadedDoc = loader.Load(assets, "zh_cn", bypassCache: false, workspaceRoot: ws.Root);
        Assert.Equal("challenge_count", reloadedDoc.Options["challenge_goal"].DefaultCase);
        var reloadedCasePo = reloadedDoc.Options["choose_stage_AP"].Cases.First(c => c.Name == "金币n3").PipelineOverride!;
        Assert.Equal(3, reloadedCasePo["Combat.Select"]!["max_hit"]!.GetValue<int>());
        Assert.Null(reloadedCasePo["Extra.Second"]);

        // EngineRuntime passes RootDirectory so DescribeCatalog and PreviewService observe overrides.
        await using var runtime = new EngineRuntime(ws.Root, assets);
        var described = runtime.DescribeCatalog("zh_cn");
        Assert.Equal("challenge_count", described.Options["challenge_goal"].DefaultCase);
    }

    private static void TestCatalogOverridesFailClosed()
    {
        var forbiddenCases = new[]
        {
            """{"option":{"challenge_goal":{"default_case":"consume_ap","pre_run_script":"calc.exe"}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"post_run_script":"rm -rf /"}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"child_exec":"cmd.exe"}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"auth_key":"secret"}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"AuthKey":"secret"}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"SHELL":"bash"}}}}}}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"Command":"whoami"}}}}}}}""",
            """["not-an-object"]""",
            """{"agent":{"child_exec":"python"}}""",
            """{"option":{"challenge_goal":{"cases":{"consume_ap":{"pipeline_override":{"N":{"template":"../../outside.png"}}}}}}}""",
            """{"option":{"../escape":{"default_case":"consume_ap"}}}"""
        };

        foreach (var badJson in forbiddenCases)
        {
            using var ws = new TempWorkspace("haa_p2_bad_override");
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var overridesDir = Path.Combine(ws.Root, "overrides");
            Directory.CreateDirectory(overridesDir);
            File.WriteAllText(Path.Combine(overridesDir, "bad.patch.json"), badJson);

            var loader = new CatalogLoader();
            var threw = false;
            try
            {
                _ = loader.Load(assets, "zh_cn", bypassCache: true, workspaceRoot: ws.Root);
            }
            catch (InvalidDataException)
            {
                threw = true;
            }
            Assert.True(threw, $"Expected InvalidDataException for override payload: {badJson}");
        }
    }

    private static void TestInventoryAllOrNothingAndBoundedEvents()
    {
        using var ws = new TempWorkspace("haa_p2_inv");
        var store = new InventoryStore(ws.Root);
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var validTs = now.AddMinutes(-5);
        var futureTs = now.AddMinutes(5);

        // 1. New space rejected due to future ArCards timestamp: must NOT insert empty space or persist.
        var badNewSpace = new InventorySnapshotV1(
            SchemaVersion: 1,
            EventId: "evt-bad-new",
            CapturedAtUtc: validTs,
            Source: "mitm",
            PlayerSpaceId: "space-new",
            Scope: "full",
            Resources: new Dictionary<string, InventoryResourceValue?> { ["coin"] = new(100, null, validTs) },
            Items: new Dictionary<string, InventoryItemEntry> { ["1001"] = new(5, "Seed", "mat", validTs) },
            Characters: [new InventoryCharacterEntry("c1", 50, 1, 1, validTs)],
            ArCards: [new InventoryArCardEntry("ar1", 10, 0, futureTs)]);

        var rBadNew = store.Import(badNewSpace, now);
        Assert.False(rBadNew.Ok);
        Assert.Equal("FUTURE_TIMESTAMP_REJECTED", rBadNew.ErrorCode);
        Assert.Null(store.GetPlayerSpace("space-new"));
        Assert.Equal(0, store.GetSummary().PlayerSpaces.Count);
        Assert.Null(new InventoryStore(ws.Root).GetPlayerSpace("space-new"));

        // 2. Seed valid existing space.
        var goodSeed = new InventorySnapshotV1(
            SchemaVersion: 1,
            EventId: "evt-seed",
            CapturedAtUtc: validTs,
            Source: "mitm",
            PlayerSpaceId: "space-existing",
            Scope: "full",
            Resources: new Dictionary<string, InventoryResourceValue?> { ["coin"] = new(500, null, validTs) },
            Items: new Dictionary<string, InventoryItemEntry> { ["1001"] = new(10, "Seed", "mat", validTs) });
        Assert.True(store.Import(goodSeed, now).Ok);

        // 3. Existing space rejected due to negative item quantity after valid Resources: zero partial mutations.
        var badNegQty = new InventorySnapshotV1(
            SchemaVersion: 1,
            EventId: "evt-neg-qty",
            CapturedAtUtc: now.AddMinutes(-1),
            Source: "mitm",
            PlayerSpaceId: "space-existing",
            Scope: "partial",
            Resources: new Dictionary<string, InventoryResourceValue?> { ["coin"] = new(999999, null, now.AddMinutes(-1)) },
            Items: new Dictionary<string, InventoryItemEntry> { ["1002"] = new(-3, "BadItem", "mat", now.AddMinutes(-1)) });

        var rNeg = store.Import(badNegQty, now);
        Assert.False(rNeg.Ok);
        Assert.Equal("INVALID_ITEM_QUANTITY", rNeg.ErrorCode);

        var existingSpace = store.GetPlayerSpace("space-existing")!;
        Assert.Equal(500L, existingSpace.Resources["coin"].Value.Value);
        Assert.False(existingSpace.Items.ContainsKey("1002"));
        Assert.False(existingSpace.AppliedEventIds.Contains("evt-neg-qty", StringComparer.Ordinal));

        // 4. Existing space rejected due to future Characters timestamp: zero partial mutations.
        var badFutureChar = new InventorySnapshotV1(
            SchemaVersion: 1,
            EventId: "evt-bad-char",
            CapturedAtUtc: now.AddMinutes(-1),
            Source: "mitm",
            PlayerSpaceId: "space-existing",
            Scope: "partial",
            Resources: new Dictionary<string, InventoryResourceValue?> { ["coin"] = new(888, null, now.AddMinutes(-1)) },
            Items: new Dictionary<string, InventoryItemEntry> { ["1003"] = new(7, "NewItem", "mat", now.AddMinutes(-1)) },
            Characters: [new InventoryCharacterEntry("c_future", 1, 0, 1, futureTs)]);

        var rFutureChar = store.Import(badFutureChar, now);
        Assert.False(rFutureChar.Ok);
        Assert.Equal("FUTURE_TIMESTAMP_REJECTED", rFutureChar.ErrorCode);
        Assert.Equal(500L, existingSpace.Resources["coin"].Value.Value);
        Assert.False(existingSpace.Items.ContainsKey("1003"));
        Assert.False(existingSpace.AppliedEventIds.Contains("evt-bad-char", StringComparer.Ordinal));

        // 5. AppliedEventIds is bounded to MaxRetainedEventIds (512), trimming oldest from front.
        Assert.Equal(512, InventoryStore.MaxRetainedEventIds);
        for (var i = 0; i < 520; i++)
        {
            var snap = new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: $"evt-seq-{i:D4}",
                CapturedAtUtc: validTs.AddSeconds(i),
                Source: "mitm",
                PlayerSpaceId: "space-bounded",
                Scope: "partial",
                Resources: new Dictionary<string, InventoryResourceValue?> { ["coin"] = new(i, null, validTs.AddSeconds(i)) });
            Assert.True(store.Import(snap, now.AddHours(1)).Ok);
        }

        var boundedSpace = store.GetPlayerSpace("space-bounded")!;
        Assert.Equal(512, boundedSpace.AppliedEventIds.Count);
        Assert.Equal("evt-seq-0008", boundedSpace.AppliedEventIds[0]);
        Assert.Equal("evt-seq-0519", boundedSpace.AppliedEventIds[^1]);

        var reloadedBounded = new InventoryStore(ws.Root).GetPlayerSpace("space-bounded")!;
        Assert.Equal(512, reloadedBounded.AppliedEventIds.Count);
        Assert.Equal("evt-seq-0008", reloadedBounded.AppliedEventIds[0]);
        Assert.Equal("evt-seq-0519", reloadedBounded.AppliedEventIds[^1]);
    }

    private static async Task TestMaaAgentBinaryDiagnosticsAsync()
    {
        using var ws = new TempWorkspace("haa_p2_agentbin");
        var probe = new MaaRuntimeProbeResult(
            Found: false,
            RuntimeDirectory: null,
            FrameworkLibraryPath: null,
            AgentClientLibraryPath: null,
            SearchedDirectories: [ws.Root],
            AdbPath: @"C:\mock\adb.exe",
            AdbFound: true,
            OnlineDeviceCount: 0);

        // Missing directory -> info (never error)
        var missingChecks = MaaDiagnosticsProvider.BuildChecksFromProbe(probe, Path.Combine(ws.Root, "MissingAgentBin"));
        var missingChk = missingChecks.Single(c => c.Id == "maa.agent_binary");
        Assert.Equal("maa", missingChk.Category);
        Assert.Equal("info", missingChk.Status);

        // Existing directory -> ok
        var agentBinDir = Path.Combine(ws.Root, "MaaAgentBinary");
        Directory.CreateDirectory(agentBinDir);
        var presentChecks = MaaDiagnosticsProvider.BuildChecksFromProbe(probe, agentBinDir);
        var presentChk = presentChecks.Single(c => c.Id == "maa.agent_binary");
        Assert.Equal("maa", presentChk.Category);
        Assert.Equal("ok", presentChk.Status);

        // ProbeChecksAsync discovers <workspaceRoot>/MaaAgentBinary automatically
        var asyncChecks = await MaaDiagnosticsProvider.ProbeChecksAsync(
            options: null,
            workspaceRoot: ws.Root,
            adbRunner: new FakeAdbRunner(),
            adbEnv: new FakeAdbEnv(@"C:\mock\adb.exe"));
        var asyncAgentChk = asyncChecks.Single(c => c.Id == "maa.agent_binary");
        Assert.Equal("ok", asyncAgentChk.Status);
    }

    private static async Task TestMaaLogDirectoryPruningAsync()
    {
        using var ws = new TempWorkspace("haa_p2_logs");
        var baseTime = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);

        // 1. File count pruning excludes .lock files
        var countDir = Path.Combine(ws.Root, "count_logs");
        Directory.CreateDirectory(countDir);
        for (var i = 0; i < 8; i++)
        {
            var p = Path.Combine(countDir, $"run_{i:D2}.log");
            File.WriteAllText(p, "abc");
            File.SetLastWriteTimeUtc(p, baseTime.AddMinutes(i));
        }
        var lockPath1 = Path.Combine(countDir, "maa.lock");
        File.WriteAllText(lockPath1, "lock-content");
        File.SetLastWriteTimeUtc(lockPath1, baseTime.AddDays(-10));

        var deletedByCount = MaaExecutionBackend.PruneLogDirectory(countDir, maxFiles: 3, maxTotalBytes: 1024 * 1024);
        Assert.Equal(5, deletedByCount);
        Assert.True(File.Exists(lockPath1), ".lock file must never be deleted.");
        var remainingCountNames = Directory.GetFiles(countDir, "*.log").Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(3, remainingCountNames.Count);
        Assert.Equal("run_05.log", remainingCountNames[0]);
        Assert.Equal("run_06.log", remainingCountNames[1]);
        Assert.Equal("run_07.log", remainingCountNames[2]);

        // 2. Byte budget pruning excludes .lock files
        var byteDir = Path.Combine(ws.Root, "byte_logs");
        Directory.CreateDirectory(byteDir);
        for (var i = 0; i < 5; i++)
        {
            var p = Path.Combine(byteDir, $"b_{i:D2}.log");
            File.WriteAllBytes(p, new byte[100]);
            File.SetLastWriteTimeUtc(p, baseTime.AddMinutes(i));
        }
        var lockPath2 = Path.Combine(byteDir, "active.lock");
        File.WriteAllBytes(lockPath2, new byte[1000]);
        File.SetLastWriteTimeUtc(lockPath2, baseTime.AddDays(-10));

        var deletedByBytes = MaaExecutionBackend.PruneLogDirectory(byteDir, maxFiles: 24, maxTotalBytes: 250);
        Assert.Equal(3, deletedByBytes);
        Assert.True(File.Exists(lockPath2), ".lock file must be excluded from byte budget and preserved.");
        var remainingByteNames = Directory.GetFiles(byteDir, "*.log").Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToList();
        Assert.Equal(2, remainingByteNames.Count);
        Assert.Equal("b_03.log", remainingByteNames[0]);
        Assert.Equal("b_04.log", remainingByteNames[1]);

        // 3. Session teardown invokes PruneLogDirectory on maa-logs/<intentId>
        var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
        var pipelineDir = Path.Combine(assets, "resource", "base", "pipeline");
        Directory.CreateDirectory(pipelineDir);
        File.WriteAllText(Path.Combine(pipelineDir, "combat.json"), """{"Combat.Entry":{"next":[]}}""");
        var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
        var preview = previewSvc.Preview(new RunDraft(
            Tasks: [new TaskDraft("Combat.Entry", new Dictionary<string, OptionValue>
            {
                ["choose_stage_AP"] = new() { Value = "stage.coin.n3" }
            })],
            Budget: new RunBudget(MaxSpentAp: 30, MaxRuns: 1),
            DeviceId: "emu-1"));
        Assert.True(preview.Ok);

        var fakeAdb = Path.Combine(ws.Root, "adb.exe");
        File.WriteAllText(fakeAdb, "");

        using var backend = new MaaExecutionBackend(
            options: new MaaBackendOptions(AdbPath: fakeAdb, AgentMode: "disabled"),
            deviceProvider: new FakeDeviceProvider(),
            sessionFactory: new FakeSessionFactory(
                new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]),
                new LogWritingMaaSession(logFileCount: 30)),
            adbPathResolver: () => fakeAdb,
            adbEnvironment: new FakeAdbEnv(fakeAdb));

        var intentId = "int_p2_log_prune";
        var execRes = await backend.ExecuteAsync(
            new ExecutionContextInfo(intentId, preview.Commitment!, ws.Root),
            CancellationToken.None);
        Assert.True(execRes.Succeeded, execRes.Message);

        var sessionLogDir = Path.Combine(ws.Root, "data", "execution", "maa-logs", intentId);
        Assert.True(Directory.Exists(sessionLogDir));
        Assert.True(File.Exists(Path.Combine(sessionLogDir, "maa.lock")), "Teardown pruning must preserve .lock file.");
        Assert.Equal(24, Directory.GetFiles(sessionLogDir, "*.log").Length);
    }
}
