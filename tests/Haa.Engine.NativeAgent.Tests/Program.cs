using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Haa.Cli;
using Haa.Engine;
using Haa.Engine.Abstractions;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Rules;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Tests;

internal sealed class TestSkippedException(string reason) : Exception(reason);

internal static class Assert
{
    public static void Skip(string reason)
        => throw new TestSkippedException(reason);
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
            throw new Exception(message ?? "Expected true, got false.");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
            throw new Exception(message ?? "Expected false, got true.");
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception(message ?? $"Expected '{expected}', got '{actual}'.");
    }

    public static void Close(double expected, double actual, double tolerance, string? message = null)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new Exception(message ?? $"Expected {expected} (+/- {tolerance}), got {actual}.");
    }

    public static void Contains(string needle, string haystack, string? message = null)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
            throw new Exception(message ?? $"Expected '{haystack}' to contain '{needle}'.");
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null)
            throw new Exception(message ?? "Expected non-null value.");
    }
}

internal sealed class TempDir : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "haa_native_agent_tests_" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Root);
    public void Dispose()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { }
    }
}

internal sealed class FakeActionContext : IMaaActionContext
{
    public string SessionKey { get; set; } = "fake-session-1";
    public bool IsStopping { get; set; }
    public MaaBgrFrame? CachedFrame { get; set; }
    public Dictionary<string, string> NodeData { get; } = new(StringComparer.Ordinal);
    public List<string> RunTasks { get; } = [];
    public List<string> TouchTrace { get; } = [];
    public List<int> Sleeps { get; } = [];
    public bool ThrowOnRunTask { get; set; }

    public bool RunTask(string entry, string pipelineOverrideJson = "{}")
    {
        if (ThrowOnRunTask)
            throw new InvalidOperationException("Simulated RunTask error.");
        RunTasks.Add(entry);
        return true;
    }

    public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}") => null;
    public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}") => true;
    public string? GetNodeDataJson(string nodeName) => NodeData.TryGetValue(nodeName, out var json) ? json : null;
    public MaaBgrFrame? GetCachedImage() => CachedFrame;
    public MaaBgrFrame? CaptureScreen() => CachedFrame;
    public bool Click(int x, int y, int contact = 0, int pressure = 1) => true;

    public bool TouchDown(int contact, int x, int y, int pressure = 1)
    {
        TouchTrace.Add($"down:{contact}:{x},{y}");
        return true;
    }

    public bool TouchMove(int contact, int x, int y, int pressure = 1)
    {
        TouchTrace.Add($"move:{contact}:{x},{y}");
        return true;
    }

    public bool TouchUp(int contact)
    {
        TouchTrace.Add($"up:{contact}");
        return true;
    }

    public MaaRecognitionDetail? GetRecognitionDetail(long recoId) => null;
    public void SleepMs(int milliseconds) => Sleeps.Add(milliseconds);
}

internal sealed class FakeTinyOcrEngine(bool available, IReadOnlyList<TinyOcrItemResult> results) : ITinyOcrEngine
{
    public bool IsAvailable => available;
    public string StatusDetail => available ? "fake-tiny-ok" : "fake-tiny-unavailable";
    public int CallCount { get; private set; }
    public int LastCropCount { get; private set; }

    public IReadOnlyList<TinyOcrItemResult> RecognizeBatchBgr(
        IReadOnlyList<TinyOcrCrop> crops,
        int targetWidth = 160,
        bool digitOnly = false)
    {
        CallCount++;
        LastCropCount = crops.Count;
        return available ? results : [];
    }

    public void Dispose() { }
}

internal sealed class FakeMaaSessionForSkipTest : IMaaNativeSession
{
    public string FrameworkVersion => "v6.0.0-native-test";
    public bool IsConnected => true;
    public bool IsResourceLoaded => true;
    public bool IsTaskerInited => true;
    public bool IsAgentConnected => true;
    public event Action<MaaNativeEvent>? TaskerEvent { add { } remove { } }
    public List<string> RegisteredNativeHandlers { get; } = [];

    public void ConfigureGlobal(string logDir) { }

    public int RegisterCustomHandlers(MaaCustomHandlerRegistry registry)
    {
        RegisteredNativeHandlers.Clear();
        RegisteredNativeHandlers.AddRange(registry.AllRegisteredNames);
        return registry.Count;
    }

    public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct) => Task.FromResult(true);
    public Task<bool> ConnectControllerAsync(string adbPath, string deviceAddress, int displayShortSide, TimeSpan timeout, CancellationToken ct, string? agentBinaryPath = null) => Task.FromResult(true);
    public Task<MaaCapturedFrameInfo?> CaptureScreenAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult<MaaCapturedFrameInfo?>(null);
    public (int Width, int Height)? GetResolution() => (1280, 720);
    public string? GetDeviceUuid() => "fake-uuid";
    public string PrepareAgentClient(int timeoutMs, bool useTcp = true, string? preferredIdentifier = null) => "127.0.0.1:49999";
    public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
    public void DisconnectAgent() { }
    public Task<MaaNativeTaskResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct)
        => Task.FromResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
    public void PostStop() { }
    public void Dispose() { }
}

internal sealed class FakeSessionFactory(IMaaNativeSession session) : IMaaNativeSessionFactory
{
    public MaaRuntimeProbeResult ProbeRuntime(string? configuredRuntimeDir, string workspaceRoot)
        => new(true, workspaceRoot, Path.Combine(workspaceRoot, "MaaFramework.dll"), Path.Combine(workspaceRoot, "MaaAgentClient.dll"), [workspaceRoot]);

    public IMaaNativeSession CreateSession(string runtimeDirectory) => session;
}

internal sealed class FakeAgentProc : IAgentChildProcess
{
    public int ProcessId => 12345;
    public bool AssignedToJobObject => true;
    public bool HasExited => true;
    public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(true);
    public void ForceKillTree() { }
    public void Dispose() { }
}

internal sealed class CapturingAgentLauncher : IAgentChildProcessLauncher
{
    public Dictionary<string, string> CapturedEnv { get; private set; } = new(StringComparer.Ordinal);

    public IAgentChildProcess Start(
        string pythonExe,
        string agentScriptPath,
        string identifier,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Action<string, bool> onOutputLine)
    {
        CapturedEnv = new Dictionary<string, string>(environment, StringComparer.Ordinal);
        return new FakeAgentProc();
    }
}

public static class Program
{
    public static async Task<int> Main()
    {
        var tests = new List<(string Name, Func<Task> Body)>
        {
            ("Wave1: exact handler names match golden manifest and optional HAA_LEGACY_REPO_DIR decorators", GoldenReplayTests.TestManifestAndHandlerParityAsync),
            ("Wave1: DungeonFail navigates home unless stopping and always returns false", TestDungeonFailAsync),
            ("Wave1: Debug handles OCR log, Match log, Do touch gesture, and fallback node", TestDebugActionAsync),
            ("Wave1: MissionLogic handles reset_battle, check_weekly_stop, mark_run_complete, and timeout guard", TestMissionLogicAsync),
            ("Wave1: Counter handles challenge_count, reset, node-data consume_ap goal, and stop bounds", TestCounterActionAsync),
            ("Wave1: InfoShareAction updates typed SessionState fields and ignores mismatched types", TestInfoShareActionAsync),
            ("Wave1: ResourceRecord TinyOCR batch write, AppStateReader compatibility, and pipeline OCR fallback", TestResourceRecordAndAtomicStateAsync),
            ("Wave1: TinyOcrBridge missing-DLL graceful fallback and CTC greedy decoding", TestTinyOcrBridgeFallbackAndCtcAsync),
            ("SupportRuleVm (rule_bc.v1): passes all golden score & filter cases with zero-alloc hot loop", TestSupportRuleVmGoldenAsync),
            ("GoldenReplay (support_replay.v1): passes scoring, filtering, OCR fallback, and action trace episodes", GoldenReplayTests.TestSupportReplayV1GoldenAsync),
            ("GoldenParity (wave1_action_golden.v1): passes all six Wave 1 native action golden fixtures", GoldenReplayTests.TestWave1ActionGoldenFixturesAsync),
            ("GoldenParity (wave2_action_golden.v1): passes all five Wave 2A native action golden fixtures", GoldenReplayTests.TestWave2ActionGoldenFixturesAsync),
            ("GoldenParity (wave2b_recognizer_golden.v1): passes TraverseMatch and GroupAvatarInfo golden fixtures", GoldenReplayTests.TestWave2BRecognizerGoldenFixturesAsync),
            ("GoldenParity (wave3_action_golden.v1): passes CombatDrink, AutoCombat, Formation, and SelectSupport golden fixtures", GoldenReplayTests.TestWave3ActionGoldenFixturesAsync),
            ("Wave2A: GoBack homepage pixel check, announcement filter, revive guard, TOCTOU, and modal recovery", Wave2ActionTests.TestGoBackActionAsync),
            ("Wave2A: WeeklyMission JP/TW/CN scan, cross-language progress migration, and atomic state persistence", Wave2ActionTests.TestWeeklyMissionActionAsync),
            ("Wave2A: TeamSelect and CloseTeamSelect scroll direction, stall guard, RANK abort, and modal close", Wave2ActionTests.TestTeamSelectAndCloseActionsAsync),
            ("Wave2A: QuestSelect bracket variants, split-row merge, AP cost extraction, and consume_ap budget guard", Wave2ActionTests.TestQuestSelectActionAsync),
            ("Wave2A: Wave2NativeAgentModule registered in NativeAgentCatalog.Default (auto/wave1/wave2)", Wave2ActionTests.TestWave2ModuleRegistrationAndCatalogAsync),
            ("Wave2B: AvatarIndexV2 missing/corrupt/pickle/truncated fail-closed NPY/NPZ loader", VisionAndRecognizerTests.TestAvatarIndexV2ErrorHandlingAsync),
            ("Wave2B: AvatarIdentifierV2 synthetic Y24C8/11-variants/chroma-bank/color-trust/AR parity", VisionAndRecognizerTests.TestAvatarIdentifierV2SyntheticParityAsync),
            ("Wave2B: AvatarIdentifierV2 zero-LOH steady-state GC allocation regression (720p crops & low-star chroma)", VisionAndRecognizerTests.TestAvatarIdentifierV2AllocationRegressionAsync),
            ("Wave2B: AvatarIdentifierV2 real-index 4,091-char parity and latency benchmark", VisionAndRecognizerTests.TestAvatarIdentifierV2RealIndexAndBenchmarkAsync),
            ("Wave2B: TraverseMatchRecognizer early-stop, dominance, portrait verification, and jpg fallback", VisionAndRecognizerTests.TestTraverseMatchRecognizerUnitAsync),
            ("Phase4: AvatarIdentifierV2 zero-loose-file locate, CharacterGridRoi scan, and TraverseMatch atlas fallback", VisionAndRecognizerTests.TestZeroLooseFileAtlasFallbackAsync),
            ("Wave2B: GroupAvatarInfoRecognizer AvatarIdentifierV2 fast path, fallback, fuzzy OCR, and seed stats", VisionAndRecognizerTests.TestGroupAvatarInfoRecognizerUnitAsync),
            ("Wave2B: Wave2BRecognizerModule and 17-handler NativeAgentCatalog C-ABI lifecycle", VisionAndRecognizerTests.TestWave2BModuleAnd13HandlerCatalogAsync),
            ("Wave3A: CombatDrink OCR row-merge, ceil(MaxAp/2), BudgetV1Document caps, Ranpoil, and session sync", Wave3ActionTests.TestCombatDrinkActionAsync),
            ("Wave3A: AutoCombat grid drag/swap, MENU brightness defeat retreat, loot log, and script config", Wave3ActionTests.TestAutoCombatActionAsync),
            ("Wave3B: Formation fast modal verify skip, disband/rebuild, slot normalization, and TOTAL COST overload", Wave3ActionTests.TestFormationActionAsync),
            ("Wave3B: SupportRuleEngine tab planning, indented filter tree, AR effect filter, and scoring/fallback", Wave3ActionTests.TestSupportRuleEngineAsync),
            ("Wave3B: SelectSupport multi-page zigzag scan, exact return-to-slot relocation, and support_replay.v1 dump", Wave3ActionTests.TestSelectSupportActionAsync),
            ("Wave3B: Wave3NativeAgentModule and 17/17 = 100% NativeAgentCatalog registration", Wave3ActionTests.TestWave3ModuleAnd17HandlerCatalogAsync),
            ("Wave3B: Zero-Python Cutover verification (synthetic + real HAA-wt-exp-lite pipeline bundles)", Wave3ActionTests.TestZeroPythonCutoverAsync),
            ("Wave0: MaaCustomHandlerRegistry GCHandle lifecycle, rollback on failure, and C-ABI callback pointers", TestCustomHandlerRegistryLifecycleAsync),
            ("Wave0: MaaExecutionBackend registers native handlers and injects HAA_AGENT_SKIP_HANDLERS", TestSkipHandlersEnvPropagationAsync),
            ("CLI/Diagnostics: --native-handlers auto|none|<csv> wiring in haa doctor and haa_diagnose_inspect", TestCliAndDoctorNativeHandlersAsync),
            ("Wave3Contracts: TraverseMetadataCatalog ar.json effects and NativeHandlerRegistrationContext helpers", TestWave3ContractsAndCatalogMetadataAsync),
            ("Wave1: InfoShareAction remaining_ap int/null sync and ResourceRecordAction AP session sync", TestRemainingApSyncAsync),
            ("Wave1: MissionLogic and ResourceRecord timeout guard persists across retries and resets after timeout abort", TestWave1TimeoutGuardLifecycleAsync),
            ("Wave2A: WeeklyMission, QuestSelect, and TeamSelect in-loop and cross-retry timeout guard enforcement", Wave2ActionTests.TestWave2TimeoutGuardInLoopAndCrossRetryAsync),
            ("SupportRuleVm: negative/leading-dot numeric literals and RegexMatchTimeoutException fail-closed handling", TestSupportRuleVmFilterHardeningAsync),
            ("RuntimeHardening: NativeTimeoutGuard session isolation, MaaActionContext scope, and EndRun cleanup", TestTimeoutGuardSessionIsolationAndCleanupAsync),
            ("RuntimeHardening: NativeSessionStore.OnTaskBoundary resets per-task state and timeout guards while preserving session totals", TestSessionStoreOnTaskBoundaryAsync),
            ("RuntimeHardening: NativeSessionStore in-memory BeginRun binds budget/state without disk I/O", TestInMemorySessionStoreLifecycleAsync),
            ("RuntimeHardening: TinyOcrBridge 64-bit crop bounds, InitializedMaxWidth, and SafeHandle disposal/finalization", TestTinyOcrBridgeSafetyAndSafeHandleAsync),
            ("RuntimeHardening: NativeAgentCatalog lazy TinyOcrBridge disposal via EngineRuntime and dry-run zero-instantiation", TestLazyTinyOcrDisposalAndDryRunDiagnosticsAsync),
            ("NativeAssetLocator: external --assets resolution across all 5 categories, local overrides, and haa doctor warn/ok diagnostics", TestNativeAssetLocatorAndExternalAssetsDoctorAsync),
            ("Diagnostics: native_agent.tiny_ocr reports ok/warn/info across Windows, missing files, eager-load, and non-Windows", TestTinyOcrDiagnosticCheckAsync),
            ("Wave3B: negated structured & custom character filters in SupportRuleEngine and SelectSupportAction", Wave3ActionTests.TestNegatedCharacterFiltersEndToEndAsync),
            ("Wave2B: AvatarIndexV2 flat binary (.hbin) zero-LOH MemoryMappedFile round-trip, parity, and disposal", VisionAndRecognizerTests.TestAvatarIndexV2FlatBinaryMmapRoundTripAsync),
            ("v0.5.0: SupportScrollStream 1D NCC dy estimator, deduplication, early brake, and fail-closed sentinel", VisionAndRecognizerTests.TestSupportScrollStreamUnitAsync),
            ("v0.5.0: SelectSupport click-exit verify, yellow SUPPORT retry, and domain-only presets", Wave3ActionTests.TestSelectSupportV050ReliabilityAndDomainPresetsAsync)
        };
        Phase2CustomizationTests.Register(tests);
        Phase4HaaTextOcrTests.Register(tests);
        SupportRelocateReplayTests.Register(tests);

        var passed = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var (name, body) in tests)
        {
            try
            {
                await body();
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (TestSkippedException ex)
            {
                Console.WriteLine($"[SKIP] {name}: {ex.Message}");
                skipped++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
                failed++;
            }
        }

        Console.WriteLine($"NativeAgent test summary: {passed} passed, {skipped} skipped, {failed} failed (total {tests.Count}).");
        return failed == 0 ? 0 : 1;
    }

    private static Task TestDungeonFailAsync()
    {
        var action = new DungeonFailAction();
        Assert.Equal("DungeonFail", action.Name);

        var ctx = new FakeActionContext { IsStopping = false };
        var ok = action.Run(ctx, new MaaActionParam(1, "Dungeon.Fail", "DungeonFail", "", 0, default));
        Assert.False(ok);
        Assert.Equal(1, ctx.RunTasks.Count);
        Assert.Equal("Global.GoBackToHomePage", ctx.RunTasks[0]);

        // When stopping, must NOT invoke RunTask
        var stoppingCtx = new FakeActionContext { IsStopping = true };
        Assert.False(action.Run(stoppingCtx, new MaaActionParam(2, "Dungeon.Fail", "DungeonFail", "", 0, default)));
        Assert.Equal(0, stoppingCtx.RunTasks.Count);

        // Swallows RunTask exceptions safely
        var throwingCtx = new FakeActionContext { ThrowOnRunTask = true };
        Assert.False(action.Run(throwingCtx, new MaaActionParam(3, "Dungeon.Fail", "DungeonFail", "", 0, default)));

        return Task.CompletedTask;
    }

    private static Task TestDebugActionAsync()
    {
        using var tmp = new TempDir();
        var store = new AtomicStateStore(tmp.Root);
        var logs = new List<string>();
        var action = new DebugAction(store, msg => logs.Add(msg));
        Assert.Equal("Debug", action.Name);

        var ctx = new FakeActionContext();
        var ocrDetail = new MaaRecognitionDetail(1, "Debug.OCR", "OCR", true, new MaaRect(1, 2, 3, 4), """{"all":[{"text":"123"}]}""", [], []);
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Debug.OCR", "Debug", "", 1, default, ocrDetail)));
        var logFile = Path.Combine(tmp.Root, "debug", "ocr_detail.log");
        Assert.True(File.Exists(logFile));
        Assert.Contains("Debug.OCR:", File.ReadAllText(logFile));

        Assert.True(action.Run(ctx, new MaaActionParam(1, "Debug.Match", "Debug", "", 1, default, ocrDetail)));
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Debug.Do", "Debug", "", 0, default)));
        Assert.Equal(3, ctx.TouchTrace.Count);
        Assert.Equal("down:0:330,550", ctx.TouchTrace[0]);
        Assert.Equal("move:0:330,15", ctx.TouchTrace[1]);
        Assert.Equal("up:0", ctx.TouchTrace[2]);
        Assert.Equal(2, ctx.Sleeps.Count);
        Assert.Equal(500, ctx.Sleeps[0]);
        Assert.Equal(1000, ctx.Sleeps[1]);

        Assert.True(action.Run(ctx, new MaaActionParam(1, "Debug.Other", "Debug", "", 0, default)));
        Assert.True(logs.Any(l => l.Contains("Debug.Other", StringComparison.Ordinal)));
        return Task.CompletedTask;
    }

    private static Task TestMissionLogicAsync()
    {
        var sessions = new NativeSessionStore();
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var guard = new NativeTimeoutGuard(() => now);
        var action = new MissionLogicAction(sessions, guard);
        Assert.Equal("MissionLogic", action.Name);

        var ctx = new FakeActionContext { SessionKey = "sess-ml" };
        var st = sessions.GetOrCreate(ctx.SessionKey);
        st.Counter = 7;
        st.CombatSet = true;
        st.ConsumedAp = 120;

        // Node-name fallback: Dungeon.Entry -> reset_battle
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Dungeon.Entry", "MissionLogic", "", 0, default)));
        Assert.Equal(1, st.Counter);
        Assert.False(st.CombatSet);
        Assert.Equal(0, st.ConsumedAp);

        // Explicit op check_weekly_stop with is_first_run=true resets show_support -> returns false
        st.IsFirstRun = true;
        st.ShowSupport = true;
        Assert.False(action.Run(ctx, new MaaActionParam(1, "CustomNode", "MissionLogic", """{"op":"check_weekly_stop"}""", 0, default)));
        Assert.False(st.ShowSupport);

        // mark_run_complete sets is_first_run=false
        Assert.True(action.Run(ctx, new MaaActionParam(1, "ShowSupporterScreen.SetRun", "MissionLogic", "", 0, default)));
        Assert.False(st.IsFirstRun);

        // Now show_support=true causes check_weekly_stop to return true (skip)
        st.ShowSupport = true;
        Assert.True(action.Run(ctx, new MaaActionParam(1, "CheckWeeklyMissions.Stop", "MissionLogic", "", 0, default)));

        // P1 regression: verify all 3 mutation branches persist across GetOrCreate file reloads
        using var tmp = new TempDir();
        var filePath = Path.Combine(tmp.Root, "ml.session.json");
        var persistedSessions = new NativeSessionStore();
        persistedSessions.BeginRun("sess-ml-file", filePath);
        var persistedAction = new MissionLogicAction(persistedSessions, guard);
        var pCtx = new FakeActionContext { SessionKey = "sess-ml-file" };

        var pSt = persistedSessions.GetOrCreate("sess-ml-file");
        pSt.Counter = 9;
        pSt.CombatSet = true;
        pSt.ConsumedAp = 75;
        pSt.IsFirstRun = true;
        pSt.ShowSupport = true;
        persistedSessions.Save("sess-ml-file");

        // Branch 1: reset_battle must persist across reload
        Assert.True(persistedAction.Run(pCtx, new MaaActionParam(1, "Dungeon.Entry", "MissionLogic", "", 0, default)));
        var afterReset = persistedSessions.GetOrCreate("sess-ml-file");
        Assert.Equal(1, afterReset.Counter, "reset_battle counter must persist across reload.");
        Assert.False(afterReset.CombatSet, "reset_battle combat_set must persist across reload.");
        Assert.Equal(0, afterReset.ConsumedAp, "reset_battle consumed_ap must persist across reload.");

        // Branch 2: check_weekly_stop clears show_support when is_first_run=true and persists across reload
        Assert.False(persistedAction.Run(pCtx, new MaaActionParam(1, "CheckWeeklyMissions.Stop", "MissionLogic", "", 0, default)));
        var afterWeeklyStop = persistedSessions.GetOrCreate("sess-ml-file");
        Assert.False(afterWeeklyStop.ShowSupport, "check_weekly_stop show_support=false must persist across reload.");

        // Branch 3: mark_run_complete sets is_first_run=false and persists across reload
        Assert.True(persistedAction.Run(pCtx, new MaaActionParam(1, "ShowSupporterScreen.SetRun", "MissionLogic", "", 0, default)));
        var afterMarkComplete = persistedSessions.GetOrCreate("sess-ml-file");
        Assert.False(afterMarkComplete.IsFirstRun, "mark_run_complete is_first_run=false must persist across reload.");

        persistedSessions.EndRun("sess-ml-file");

        return Task.CompletedTask;
    }

    private static Task TestCounterActionAsync()
    {
        var sessions = new NativeSessionStore();
        var action = new CounterAction(sessions);
        Assert.Equal("Counter", action.Name);

        var ctx = new FakeActionContext { SessionKey = "sess-cnt" };
        var st = sessions.GetOrCreate(ctx.SessionKey);

        // 3 runs target: run 1 -> true (counter=2), run 2 -> true (counter=3), run 3 -> false (reset counter=1)
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Combat.Count", "Counter", "3", 0, default)));
        Assert.Equal(2, st.Counter);
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Combat.Count", "Counter", """{"target":3}""", 0, default)));
        Assert.Equal(3, st.Counter);
        Assert.False(action.Run(ctx, new MaaActionParam(1, "Combat.Count", "Counter", """{"challenge_goal_mode":"challenge_count","challenge_goal_value":3}""", 0, default)));
        Assert.Equal(1, st.Counter);

        // CountClear resets counter to 1 and returns true
        st.Counter = 5;
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Global.AutoCombat.CountClear", "Counter", "3", 0, default)));
        Assert.Equal(1, st.Counter);

        // consume_ap goal via node data: target=50, stage_ap_cost=25, consumed=25 -> 25+25<=50 -> continue (true)
        ctx.NodeData["Global.AutoCombat.Drink1"] = """
        {
          "action": {
            "param": {
              "custom_action_param": {
                "challenge_goal_mode": "consume_ap",
                "challenge_goal_value": 50
              }
            }
          }
        }
        """;
        st.StageApCost = 25;
        st.ConsumedAp = 25;
        st.CompletedRuns = 1;
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Combat.Count", "Counter", """{"challenge_goal_mode":"consume_ap"}""", 0, default)));
        Assert.Equal(2, st.Counter);

        // Next run would exceed 50 (consumed=30, cost=25 -> 55 > 50) -> stop & reset battle state!
        st.ConsumedAp = 30;
        Assert.False(action.Run(ctx, new MaaActionParam(1, "Combat.Count", "Counter", """{"challenge_goal_mode":"consume_ap"}""", 0, default)));
        Assert.Equal(1, st.Counter);
        Assert.Equal(0, st.ConsumedAp);

        // Explicit challenge_goal_value=0 stops immediately (zero-budget guard)
        Assert.False(action.Run(ctx, new MaaActionParam(1, "Combat.Count", "Counter", """{"challenge_goal_mode":"consume_ap","challenge_goal_value":0}""", 0, default)));

        return Task.CompletedTask;
    }

    private static Task TestInfoShareActionAsync()
    {
        var sessions = new NativeSessionStore();
        var action = new InfoShareAction(sessions);
        Assert.Equal("InfoShareAction", action.Name);

        var ctx = new FakeActionContext { SessionKey = "sess-info" };
        var st = sessions.GetOrCreate(ctx.SessionKey);

        // Valid typed updates
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Node", "InfoShareAction",
            """{"is_first_run":true,"current_lang":"ja_jp","counter":4,"leader_pos":[100,200],"drink_times":{"Mini":2}}""",
            0, default)));
        Assert.True(st.IsFirstRun);
        Assert.Equal("ja_jp", st.CurrentLang);
        Assert.Equal(4, st.Counter);
        Assert.Equal(2, st.LeaderPos.Count);
        Assert.Equal(2, st.DrinkTimes["Mini"]);

        // Type mismatch must be ignored without throwing or corrupting field
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Node", "InfoShareAction",
            """{"counter":"not-an-int","is_first_run":"yes","unknown_key":123}""",
            0, default)));
        Assert.Equal(4, st.Counter);
        Assert.True(st.IsFirstRun);

        // Empty / null / malformed params still return true
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Node", "InfoShareAction", "", 0, default)));
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Node", "InfoShareAction", "null", 0, default)));
        Assert.True(action.Run(ctx, new MaaActionParam(1, "Node", "InfoShareAction", "{bad json", 0, default)));

        return Task.CompletedTask;
    }

    private static Task TestResourceRecordAndAtomicStateAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 12, 25, 14, 30, 0, TimeSpan.Zero);

        // Pre-populate state.json with unrelated key to confirm atomic merge preserves it
        var statePath = Path.Combine(tmp.Root, "data", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        File.WriteAllText(statePath, """{"HAA":{"custom_keep":"preserved"}}""");

        var store = new AtomicStateStore(tmp.Root);
        var tinyMock = new FakeTinyOcrEngine(
            available: true,
            results:
            [
                new TinyOcrItemResult("1,234", 0.96f),   // Stone
                new TinyOcrItemResult("56", 0.91f),      // RF
                new TinyOcrItemResult("987,654", 0.95f), // Coin
                new TinyOcrItemResult("85 / 120", 0.93f) // AP
            ]);

        var action = new ResourceRecordAction(store, tinyMock, clock: () => now);
        Assert.Equal("ResourceRecord", action.Name);

        var frame = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3);
        var ctx = new FakeActionContext { CachedFrame = frame };

        Assert.True(action.Run(ctx, new MaaActionParam(1, "ResourceRecord.Batch", "ResourceRecord", "", 0, default)));
        Assert.Equal(1, tinyMock.CallCount);
        Assert.Equal(4, tinyMock.LastCropCount);

        // Verify exact schema compatibility with core AppStateReader!
        var reader = new AppStateReader();
        var snap = reader.ReadAppState(tmp.Root, nowUtc: now.AddSeconds(10));
        Assert.True(snap.Exists);
        Assert.Equal("HAA", snap.SourceSection);
        Assert.Equal(1234L, snap.Stone);
        Assert.Equal(56L, snap.Rf);
        Assert.Equal(987654L, snap.Coin);
        Assert.NotNull(snap.Ap);
        Assert.Equal(85, snap.Ap!.Value);
        Assert.Equal(120, snap.Ap.UpperLimit);
        Assert.True(snap.Ap.IsFresh);

        // Verify unrelated key preserved & no stray .tmp files
        var rawObj = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        Assert.Equal("preserved", rawObj["HAA"]!["custom_keep"]!.GetValue<string>());
        Assert.Equal(0, Directory.GetFiles(Path.GetDirectoryName(statePath)!, "*.tmp").Length);

        // Test fallback to pipeline OCR when TinyOCR unavailable (AP, DP, Stone, RF)
        var fallbackAction = new ResourceRecordAction(store, new FakeTinyOcrEngine(false, []), clock: () => now.AddSeconds(30));
        var dpDetail = new MaaRecognitionDetail(10, "ResourceRecord.DP", "TemplateMatch", true, default, "{}",
            [new MaaOcrItem("", default, 0.9), new MaaOcrItem("", default, 0.9)], []);
        Assert.True(fallbackAction.Run(ctx, new MaaActionParam(1, "ResourceRecord.DP", "ResourceRecord", "", 10, default, dpDetail)));

        var apDetail = new MaaRecognitionDetail(11, "ResourceRecord.AP", "OCR", true, default, "{}",
            [new MaaOcrItem("102/120", default, 0.95)], []);
        Assert.True(fallbackAction.Run(ctx, new MaaActionParam(1, "ResourceRecord.AP", "ResourceRecord", """{"metric":"AP"}""", 11, default, apDetail)));

        var snap2 = reader.ReadAppState(tmp.Root, nowUtc: now.AddSeconds(35));
        Assert.Equal(2, snap2.Dp!.Value);
        Assert.Equal(102, snap2.Ap!.Value);
        Assert.Equal(120, snap2.Ap.UpperLimit);

        return Task.CompletedTask;
    }

    private static Task TestTinyOcrBridgeFallbackAndCtcAsync()
    {
        using var tmp = new TempDir();
        using var bridge = new TinyOcrBridge(tmp.Root, explicitDirectory: Path.Combine(tmp.Root, "missing-ocr"));
        Assert.False(bridge.IsAvailable);
        Assert.Contains("not found", bridge.StatusDetail);
        Assert.Equal(0, bridge.RecognizeBatchBgr([]).Count);

        // Verify CTC greedy collapse + blank removal + confidence mean
        var vocab = new[] { "", "0", "1", "2", "/" };
        var decoded = TinyOcrBridge.DecodeCtc([0, 2, 2, 0, 1, 4, 2, 1, 1], [0.9f, 0.8f, 0.9f, 0.9f, 1.0f, 0.9f, 0.7f, 0.6f, 0.9f], vocab);
        Assert.Equal("10/10", decoded.Text);
        Assert.Close((0.8 + 1.0 + 0.9 + 0.7 + 0.6) / 5.0, decoded.Confidence, 1e-5);

        return Task.CompletedTask;
    }

    private static Task TestSupportRuleVmGoldenAsync()
    {
        var goldenPath = FindGoldenPath();
        var root = JsonNode.Parse(File.ReadAllText(goldenPath))!.AsObject();
        Assert.Equal("rule_bc.v1.golden", root["schema"]!.GetValue<string>());
        var tol = root["tolerance"]!.GetValue<double>();
        var defaultCandObj = root["default_candidate"]!.AsObject();
        var arDataObj = root["default_ar_data"]!.AsObject();

        Assert.Equal(23, SupportRuleVm.AliasCount);

        var scoreCases = root["score_cases"]!.AsArray();
        Assert.True(scoreCases.Count >= 20);
        foreach (var node in scoreCases.OfType<JsonObject>())
        {
            var id = node["id"]!.GetValue<string>();
            var expr = node["expression"]!.GetValue<string>();
            var expectValid = node["expect_valid"]!.GetValue<bool>();
            var candObj = node["candidate"] as JsonObject ?? defaultCandObj;
            var stats = BuildStats(candObj);

            var compiled = SupportRuleVm.CompileScoreFormula(expr);
            if (!expectValid)
            {
                if (compiled.IsValid)
                {
                    var evalErr = compiled.Program!.Evaluate(stats);
                    Assert.False(evalErr.Ok, $"Score case '{id}' expected error but got {evalErr.Score}");
                }
            }
            else
            {
                Assert.True(compiled.IsValid, $"Score case '{id}' failed compile: {compiled.Error}");
                Assert.Equal("rule_bc.v1", compiled.Program!.FormatVersion);
                var expected = node["expected"]!.GetValue<double>();
                var eval = compiled.Program.Evaluate(stats);
                Assert.True(eval.Ok, $"Score case '{id}' failed eval: {eval.Error}");
                Assert.Close(expected, eval.Score, tol, $"Score case '{id}' mismatch");
            }
        }

        // Verify zero-allocation hot-loop evaluation on compiled score formula
        var hotProg = SupportRuleVm.CompileScoreFormula("0.4 * HP + 0.6 * ATK + 50 * AR_Lv + max(Level, Skill)").Program!;
        var hotStats = BuildStats(defaultCandObj);
        // Warmup JIT
        _ = hotProg.Evaluate(hotStats);
        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        double sink = 0;
        for (var i = 0; i < 1000; i++)
            sink += hotProg.Evaluate(hotStats).Score;
        var afterBytes = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(sink > 0);
        Assert.Equal(0L, afterBytes - beforeBytes, "Expected 0 heap allocations in SupportRuleVm score hot loop.");

        var filterCases = root["filter_cases"]!.AsArray();
        Assert.True(filterCases.Count >= 12);
        foreach (var node in filterCases.OfType<JsonObject>())
        {
            var id = node["id"]!.GetValue<string>();
            var expr = node["expression"]!.GetValue<string>();
            var expectValid = node["expect_valid"]!.GetValue<bool>();
            var candObj = node["candidate"] as JsonObject ?? defaultCandObj;
            var cand = BuildCandidate(candObj, arDataObj);

            var compiled = SupportRuleVm.CompileFilterExpression(expr);
            if (!expectValid)
            {
                Assert.False(compiled.IsValid, $"Filter case '{id}' expected compile rejection.");
            }
            else
            {
                Assert.True(compiled.IsValid, $"Filter case '{id}' failed compile: {compiled.Error}");
                Assert.Equal("rule_bc.v1", compiled.Program!.FormatVersion);
                var expected = node["expected"]!.GetValue<bool>();
                var actual = compiled.Program.Evaluate(cand);
                Assert.Equal(expected, actual, $"Filter case '{id}' mismatch");
            }
        }

        return Task.CompletedTask;
    }

    private static Task TestCustomHandlerRegistryLifecycleAsync()
    {
        using var tmp = new TempDir();
        var reg = Wave1NativeAgentRegistration.CreateRegistry(tmp.Root, "auto");
        Assert.Equal(17, reg.Count);
        Assert.Equal("AutoCombat,CloseTeamSelect,CombatDrink,Counter,Debug,DungeonFail,Formation,GoBack,GroupAvatarInfo,InfoShareAction,MissionLogic,QuestSelect,ResourceRecord,SelectSupport,TeamSelect,TraverseMatch,WeeklyMission", reg.BuildSkipHandlersEnvValue());

        var actionPtr = MaaCustomHandlerRegistry.GetActionCallbackPointer();
        var recoPtr = MaaCustomHandlerRegistry.GetRecognitionCallbackPointer();
        Assert.True(actionPtr != nint.Zero, "Expected non-zero [UnmanagedCallersOnly] action callback pointer.");
        Assert.True(recoPtr != nint.Zero, "Expected non-zero [UnmanagedCallersOnly] recognition callback pointer.");

        var registered = new List<(string Name, nint Cb, nint Arg)>();
        var registeredRecos = new List<(string Name, nint Cb, nint Arg)>();
        var unregistered = new List<string>();
        var unregisteredRecos = new List<string>();

        var binding = reg.AttachToResource(
            resourceHandle: new nint(0x1234),
            registerAction: (_, name, cb, arg) => { registered.Add((name, cb, arg)); return true; },
            unregisterAction: (_, name) => { unregistered.Add(name); return true; },
            registerRecognition: (_, name, cb, arg) => { registeredRecos.Add((name, cb, arg)); return true; },
            unregisterRecognition: (_, name) => { unregisteredRecos.Add(name); return true; });

        Assert.Equal(15, binding.RegisteredActionCount);
        Assert.Equal(2, binding.RegisteredRecognitionCount);
        Assert.Equal(17, binding.ActivePinCount);
        Assert.Equal(15, registered.Count);
        Assert.Equal(2, registeredRecos.Count);
        Assert.True(registered.All(r => r.Cb == actionPtr && r.Arg != nint.Zero));
        Assert.True(registeredRecos.All(r => r.Cb == recoPtr && r.Arg != nint.Zero));

        // Verify all GCHandles are alive before Dispose
        foreach (var (_, _, arg) in registered)
            Assert.True(GCHandle.FromIntPtr(arg).IsAllocated);
        foreach (var (_, _, arg) in registeredRecos)
            Assert.True(GCHandle.FromIntPtr(arg).IsAllocated);

        // Dispose frees all GCHandles and unregisters all handlers (idempotent)
        binding.Dispose();
        Assert.True(binding.IsDisposed);
        Assert.Equal(0, binding.ActivePinCount);
        Assert.Equal(15, unregistered.Count);
        Assert.Equal(2, unregisteredRecos.Count);
        binding.Dispose(); // idempotent second call must not throw
        Assert.Equal(15, unregistered.Count);
        Assert.Equal(2, unregisteredRecos.Count);

        // Rollback test: if 3rd registration fails, first 2 GCHandles MUST be unregistered & freed
        var failUnreg = new List<string>();
        var seenCount = 0;
        var threw = false;
        try
        {
            _ = reg.AttachToResource(
                resourceHandle: new nint(0x5678),
                registerAction: (_, _, _, _) => ++seenCount < 3,
                unregisterAction: (_, name) => { failUnreg.Add(name); return true; },
                registerRecognition: (_, _, _, _) => true,
                unregisterRecognition: (_, _) => true);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        Assert.True(threw);
        Assert.Equal(2, failUnreg.Count);

        return Task.CompletedTask;
    }

    private static async Task TestSkipHandlersEnvPropagationAsync()
    {
        using var tmp = new TempDir();
        var assets = CreateMinimalAssets(tmp.Root);
        var fakeAgentScript = Path.Combine(tmp.Root, "agent", "main.py");
        Directory.CreateDirectory(Path.GetDirectoryName(fakeAgentScript)!);
        File.WriteAllText(fakeAgentScript, "# dummy\n");
        var fakePython = Path.Combine(tmp.Root, "python.exe");
        File.WriteAllText(fakePython, "");

        var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
        var preview = previewSvc.Preview(new RunDraft(
            Tasks: [new TaskDraft("Resource.Entry")],
            Budget: new RunBudget(MaxSpentAp: 0, MaxRuns: 1, AllowPremium: false),
            DeviceId: "127.0.0.1:16384"));
        Assert.True(preview.Ok, string.Join("; ", preview.Errors.Select(e => e.Message)));

        var session = new FakeMaaSessionForSkipTest();
        var launcher = new CapturingAgentLauncher();
        var registry = Wave1NativeAgentRegistration.CreateRegistry(tmp.Root, "Counter,ResourceRecord");
        var devices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", true, "1280x720")]);
        var events = new List<EngineEvent>();

        var backend = new MaaExecutionBackend(
            options: new MaaBackendOptions(
                AssetsDirectory: assets,
                PythonExecutable: fakePython,
                AgentScriptPath: fakeAgentScript),
            deviceProvider: devices,
            sessionFactory: new FakeSessionFactory(session),
            agentLauncher: launcher,
            adbPathResolver: () => @"C:\mock\adb.exe",
            customHandlers: registry);

        var res = await backend.ExecuteAsync(
            new ExecutionContextInfo("intent-skip-1", preview.Commitment!, tmp.Root, e => events.Add(e)),
            CancellationToken.None);

        Assert.True(res.Succeeded, res.Message);
        Assert.Equal(2, session.RegisteredNativeHandlers.Count);
        Assert.Equal("Counter,ResourceRecord", launcher.CapturedEnv["HAA_AGENT_SKIP_HANDLERS"]);
        Assert.True(events.Any(e => e.EventType == "maa.native_handlers_registered"));
    }

    private static async Task TestCliAndDoctorNativeHandlersAsync()
    {
        // Mode parser checks
        var (mAuto, listAuto) = Wave1NativeAgentRegistration.ParseNativeHandlersMode("auto");
        Assert.Equal("auto", mAuto);
        Assert.Equal(17, listAuto.Count);

        var (mNone, listNone) = Wave1NativeAgentRegistration.ParseNativeHandlersMode("none");
        Assert.Equal("none", mNone);
        Assert.Equal(0, listNone.Count);

        var (mCsv, listCsv) = Wave1NativeAgentRegistration.ParseNativeHandlersMode("resourcerecord, counter");
        Assert.Equal("Counter,ResourceRecord", mCsv);
        Assert.Equal(2, listCsv.Count);

        var badThrew = false;
        try { Wave1NativeAgentRegistration.ParseNativeHandlersMode("DoesNotExist"); }
        catch (ArgumentException) { badThrew = true; }
        Assert.True(badThrew);

        // Verify `haa doctor --native-handlers auto` and `--native-handlers none` and MCP `haa_diagnose_inspect`
        using var tmp = new TempDir();
        var assets = CreateMinimalAssets(tmp.Root);

        // 1. CLI `haa doctor --native-handlers Counter,ResourceRecord`
        var prevOut = Console.Out;
        try
        {
            using var sw = new StringWriter();
            Console.SetOut(sw);
            var code = await Haa.Cli.Program.Main([
                "doctor", "--root", tmp.Root, "--assets", assets, "--standalone",
                "--native-handlers", "Counter,ResourceRecord"
            ]);
            Assert.Equal(0, code);
            var report = JsonSerializer.Deserialize(sw.ToString(), EngineJsonContext.Default.DiagnosticReport);
            Assert.NotNull(report);
            var nativeChk = report!.Checks.Single(c => c.Id == "native_agent.handlers");
            Assert.Equal("ok", nativeChk.Status);
            Assert.Contains("Counter, ResourceRecord", nativeChk.Message);
            Assert.Contains("skip_env=Counter,ResourceRecord", nativeChk.Detail ?? "");
        }
        finally
        {
            Console.SetOut(prevOut);
        }

        // 2. MCP `haa_diagnose_inspect` reports Wave 1 native handlers by default
        var prevLegacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        var prevAvatarIndex = Environment.GetEnvironmentVariable("HAA_AVATAR_INDEX_V2_PATH");
        var prevOcrTiny = Environment.GetEnvironmentVariable("HAA_OCR_TINY_DIR");
        Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", null);
        Environment.SetEnvironmentVariable("HAA_AVATAR_INDEX_V2_PATH", null);
        Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", null);
        try
        {
            await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(
                tmp.Root,
                assets,
                preferPipe: false,
                maaOptions: new MaaBackendOptions(NativeHandlersMode: "auto"));
            using var log = new StringWriter();
            var mcp = new McpServer(client, PermissionPolicy.ReadOnly, log);
            using var input = new StringReader("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"haa_diagnose_inspect","arguments":{}}}""" + "\n");
            using var output = new StringWriter();
            await mcp.RunAsync(input, output);
            var resp = JsonNode.Parse(output.ToString().Trim())!.AsObject();
            var checks = resp["result"]!["structuredContent"]!["checks"]!.AsArray();
            var mcpNative = checks.OfType<JsonObject>().Single(c => c["id"]!.GetValue<string>() == "native_agent.handlers");
            Assert.Equal("warn", mcpNative["status"]!.GetValue<string>());
            Assert.Contains("ResourceRecord", mcpNative["message"]!.GetValue<string>());
            Assert.Contains("missing_assets=avatar_index,traverse_metadata,traverse_images", mcpNative["detail"]!.GetValue<string>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", prevLegacyRepo);
            Environment.SetEnvironmentVariable("HAA_AVATAR_INDEX_V2_PATH", prevAvatarIndex);
            Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", prevOcrTiny);
        }
    }

    private static string FindGoldenPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var cand = Path.Combine(dir.FullName, "tests", "golden", "support_rules_golden.json");
            if (File.Exists(cand))
                return cand;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate tests/golden/support_rules_golden.json.");
    }

    internal static SupportCardStats BuildStats(JsonObject obj)
    {
        double Num(string key)
        {
            if (obj[key] is JsonValue jv)
            {
                if (jv.GetValueKind() == JsonValueKind.True) return 1.0;
                if (jv.GetValueKind() == JsonValueKind.False) return 0.0;
                if (jv.TryGetValue<double>(out var d)) return d;
            }
            return 0.0;
        }

        return new SupportCardStats
        {
            Hp = Num("HP"),
            Atk = Num("ATK"),
            Level = Num("Level"),
            Skill = Num("Skill"),
            SaLv = Num("S.A.Lv"),
            ArLv = Num("AR_Lv"),
            SLevel = Num("SLevel"),
            SSkill = Num("SSkill"),
            SHp = Num("SHP"),
            SAtk = Num("SATK"),
            IsFriend = Num("is_friend")
        };
    }

    internal static SupportCardCandidate BuildCandidate(JsonObject obj, JsonObject arData)
    {
        var arNames = new List<string>();
        if (obj["AR"] is JsonObject arObj)
        {
            if (arObj["matched"] is JsonValue mv && mv.GetValueKind() == JsonValueKind.True &&
                arObj["name"] is JsonValue nv && nv.GetValueKind() == JsonValueKind.String)
            {
                arNames.Add(nv.GetValue<string>());
            }
            if (arObj["matched_names"] is JsonArray mn)
            {
                foreach (var el in mn)
                {
                    if (el is JsonValue sv && sv.GetValueKind() == JsonValueKind.String)
                    {
                        var s = sv.GetValue<string>();
                        if (!arNames.Contains(s))
                            arNames.Add(s);
                    }
                }
            }
        }

        var arEffects = new List<string>();
        foreach (var arName in arNames)
        {
            if (arData[arName] is JsonObject entry && entry["effect"] is JsonObject effObj)
            {
                foreach (var (k, _) in effObj)
                {
                    var low = k.Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(low) && !arEffects.Contains(low))
                        arEffects.Add(low);
                }
            }
        }

        return new SupportCardCandidate
        {
            Stats = BuildStats(obj),
            Character = obj["character_name"] is JsonValue cv && cv.GetValueKind() == JsonValueKind.String ? cv.GetValue<string>() : "",
            Element = obj["element"] is JsonValue ev && ev.GetValueKind() == JsonValueKind.String ? ev.GetValue<string>() : "",
            ArNames = arNames,
            ArEffects = arEffects
        };
    }

    private static string CreateMinimalAssets(string root)
    {
        var assets = Path.Combine(root, "assets");
        Directory.CreateDirectory(Path.Combine(assets, "resource", "base"));
        Directory.CreateDirectory(Path.Combine(assets, "data"));
        File.WriteAllText(Path.Combine(assets, "interface.json"), """
        {
          "interface_version": 2,
          "resource": [{ "name": "Official_CN", "path": ["resource/base"] }],
          "task": [{ "name": "Resource", "entry": "Resource.Entry", "option": [] }],
          "option": {}
        }
        """);
        File.WriteAllText(Path.Combine(assets, "data", "task_capabilities.json"), """{"schemaVersion":1,"tasks":{}}""");
        return assets;
    }

    private static Task TestWave3ContractsAndCatalogMetadataAsync()
    {
        using var tmp = new TempDir();
        var indexDir = Path.Combine(tmp.Root, "assets", "index");
        Directory.CreateDirectory(indexDir);
        File.WriteAllText(Path.Combine(indexDir, "ar.json"), """
        {
          "ar_coin_up": {
            "path": "ar/ar_coin_up.png",
            "effect": { "coin_up": 15, "Rank_Exp": 10 }
          },
          "ar_empty": {
            "path": "ar/ar_empty.png"
          }
        }
        """);

        var sessions = new NativeSessionStore();
        var budget = new BudgetV1Document("budget.v1", "w3-ctx", "dig", false, 90, 3, 1, 0, 0, true, false, DateTimeOffset.UtcNow);
        sessions.BeginRun("w3-ctx", Path.Combine(tmp.Root, "session_w3.json"), budget, Path.Combine(tmp.Root, "budget_w3.json"));

        var ctx = new NativeHandlerRegistrationContext(
            tmp.Root,
            sessions,
            new AtomicStateStore(Path.Combine(tmp.Root, "state.json")),
            new FakeTinyOcrEngine(available: false, []),
            new NativeTimeoutGuard());

        // TraverseMetadataCatalog preserves ArPaths and exposes typed ArEntries + GetArEffects
        var meta = ctx.GetTraverseMetadata();
        Assert.Equal("ar/ar_coin_up.png", meta.ArPaths["ar_coin_up"]);
        Assert.True(meta.ArEntries.ContainsKey("ar_coin_up"));
        var effects = meta.GetArEffects("ar_coin_up");
        Assert.Equal(2, effects.Count);
        Assert.True(effects.Contains("coin_up"));
        Assert.True(effects.Contains("rank_exp"));
        Assert.Equal(0, meta.GetArEffects("ar_empty").Count);

        // SupportRuleVm helpers wired on NativeHandlerRegistrationContext evaluate areff rules
        var candidate = new SupportCardCandidate
        {
            Stats = new SupportCardStats { Atk = 5000, Level = 80 },
            Character = "Moritaka",
            Element = "Fire",
            ArNames = ["ar_coin_up"],
            ArEffects = effects
        };
        var filterCompile = ctx.CompileFilterExpression("areff=='coin_up' && ATK>=4000");
        Assert.True(filterCompile.IsValid, filterCompile.Error);
        var filterEval = ctx.EvaluateFilter("areff=='coin_up' && ATK>=4000", candidate);
        Assert.True(filterEval.IsValid && filterEval.Matched);
        var scoreCompile = ctx.CompileScoreFormula("ATK * 0.01 + Level");
        Assert.True(scoreCompile.IsValid, scoreCompile.Error);
        var scoreEval = ctx.EvaluateScore("ATK * 0.01 + Level", candidate.Stats);
        Assert.True(scoreEval.Ok, scoreEval.Error);
        Assert.Close(130.0, scoreEval.Score, 1e-6);

        // Run-scoped budget accessible through context
        Assert.Equal(90, ctx.GetBudget("w3-ctx")!.MaxSpentAp);
        Assert.Equal(Path.Combine(tmp.Root, "budget_w3.json"), ctx.GetBudgetFilePath("w3-ctx"));

        sessions.EndRun("w3-ctx");
        Assert.Equal((BudgetV1Document?)null, ctx.GetBudget("w3-ctx"));

        // SingleSessionMode EndRun must clear _singleBudget and _singleBudgetFilePath
        var singleStore = new NativeSessionStore { SingleSessionMode = true };
        var singleBudgetPath = Path.Combine(tmp.Root, "budget_single.json");
        singleStore.BeginRun("single-1", Path.Combine(tmp.Root, "session_single.json"), budget, singleBudgetPath);
        Assert.Equal(90, singleStore.GetBudget("single-1")!.MaxSpentAp);
        Assert.Equal(singleBudgetPath, singleStore.GetBudgetFilePath("single-1"));
        singleStore.EndRun("single-1");
        Assert.Equal((BudgetV1Document?)null, singleStore.GetBudget("single-1"));
        Assert.Equal((string?)null, singleStore.GetBudgetFilePath("single-1"));
        return Task.CompletedTask;
    }

    private static Task TestRemainingApSyncAsync()
    {
        using var tmp = new TempDir();
        var sessions = new NativeSessionStore();
        var sessionPath = Path.Combine(tmp.Root, "session_ap.json");
        sessions.BeginRun("ap-sync", sessionPath);

        var ctx = new FakeActionContext { SessionKey = "ap-sync" };
        var info = new InfoShareAction(sessions);

        // 1. InfoShareAction sets integer remaining_ap
        Assert.True(info.Run(ctx, new MaaActionParam(1, "Info.AP", "InfoShareAction", """{"remaining_ap":85,"ap_upper_limit":120}""", 0, default)));
        Assert.Equal((int?)85, sessions.Read("ap-sync", s => s.RemainingAp));
        Assert.Equal(120, sessions.Read("ap-sync", s => s.ApUpperLimit));

        // 2. Non-int non-null values are ignored
        Assert.True(info.Run(ctx, new MaaActionParam(2, "Info.AP", "InfoShareAction", """{"remaining_ap":"99"}""", 0, default)));
        Assert.Equal((int?)85, sessions.Read("ap-sync", s => s.RemainingAp));
        Assert.True(info.Run(ctx, new MaaActionParam(3, "Info.AP", "InfoShareAction", """{"remaining_ap":true}""", 0, default)));
        Assert.Equal((int?)85, sessions.Read("ap-sync", s => s.RemainingAp));

        // 3. Explicit JSON null clears remaining_ap
        Assert.True(info.Run(ctx, new MaaActionParam(4, "Info.AP", "InfoShareAction", """{"remaining_ap":null}""", 0, default)));
        Assert.Equal((int?)null, sessions.Read("ap-sync", s => s.RemainingAp));

        // 4. ResourceRecordAction syncs RemainingAp and ApUpperLimit via pipeline OCR fallback
        var stateStore = new AtomicStateStore(Path.Combine(tmp.Root, "state.json"));
        var resourceAction = new ResourceRecordAction(stateStore, tinyOcr: null, sessions: sessions);
        var apDetail = new MaaRecognitionDetail(
            1,
            "ResourceRecord.AP",
            "OCR",
            true,
            new MaaRect(320, 626, 76, 30),
            "{}",
            [new MaaOcrItem("77/130", new MaaRect(320, 626, 76, 30), 0.99)],
            [new MaaOcrItem("77/130", new MaaRect(320, 626, 76, 30), 0.99)]);
        Assert.True(resourceAction.Run(ctx, new MaaActionParam(5, "ResourceRecord.AP", "ResourceRecord", """{"metric":"AP"}""", 1, default, apDetail)));
        Assert.Equal((int?)77, sessions.Read("ap-sync", s => s.RemainingAp));
        Assert.Equal(130, sessions.Read("ap-sync", s => s.ApUpperLimit));

        // 5. ResourceRecordAction syncs RemainingAp and ApUpperLimit via TinyOCR batch path
        var fakeTiny = new FakeTinyOcrEngine(
            available: true,
            results:
            [
                new TinyOcrItemResult("100", 0.95f),
                new TinyOcrItemResult("50", 0.95f),
                new TinyOcrItemResult("1000", 0.95f),
                new TinyOcrItemResult("112/140", 0.95f)
            ]);
        ctx.CachedFrame = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3, 1280 * 3);
        var tinyResourceAction = new ResourceRecordAction(stateStore, tinyOcr: fakeTiny, sessions: sessions);
        Assert.True(tinyResourceAction.Run(ctx, new MaaActionParam(6, "ResourceRecord.Batch", "ResourceRecord", """{"metric":"Batch"}""", 2, default)));
        Assert.Equal((int?)112, sessions.Read("ap-sync", s => s.RemainingAp));
        Assert.Equal(140, sessions.Read("ap-sync", s => s.ApUpperLimit));

        sessions.EndRun("ap-sync");
        return Task.CompletedTask;
    }

    private static Task TestWave1TimeoutGuardLifecycleAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var guard = new NativeTimeoutGuard(clock: () => now);
        var sessions = new NativeSessionStore();
        sessions.BeginRun("tg-w1", Path.Combine(tmp.Root, "session_tg.json"));
        var ctx = new FakeActionContext { SessionKey = "tg-w1" };

        // 1. MissionLogicAction: check_weekly_stop returns false -> monitoring persists across retries until timeout
        var ml = new MissionLogicAction(sessions, guard);
        var stopParam = new MaaActionParam(1, "CheckWeeklyMissions.Stop", "MissionLogic", """{"op":"check_weekly_stop"}""", 0, default);
        Assert.False(ml.Run(ctx, stopParam));
        now = now.AddSeconds(200);
        Assert.False(ml.Run(ctx, stopParam));
        now = now.AddSeconds(200); // total 400s > 300s -> triggers timeout abort and resets window
        Assert.False(ml.Run(ctx, stopParam));

        // After timeout abort, window is reset so a successful call succeeds cleanly
        sessions.Update("tg-w1", s => { s.IsFirstRun = false; s.ShowSupport = true; });
        now = now.AddSeconds(10);
        Assert.True(ml.Run(ctx, stopParam));
        // Successful completion stopped monitoring, so advancing >300s starts a fresh window
        now = now.AddSeconds(400);
        Assert.True(ml.Run(ctx, stopParam));

        // 2. ResourceRecordAction: successful run stops monitoring; pre-elapsed timeout trips and resets window
        var stateStore = new AtomicStateStore(Path.Combine(tmp.Root, "state_tg.json"));
        var rr = new ResourceRecordAction(stateStore, timeoutGuard: guard);
        var rrParam = new MaaActionParam(2, "ResourceRecord.Stone", "ResourceRecord", """{"metric":"Stone"}""", 0, default);
        Assert.True(rr.Run(ctx, rrParam));
        now = now.AddSeconds(400);
        Assert.True(rr.Run(ctx, rrParam)); // did not trip because prior success stopped monitoring

        // Manually start monitoring for ResourceRecord.Stone and advance past timeout -> trips and resets
        Assert.False(guard.CheckTimeout("ResourceRecord.Stone"));
        now = now.AddSeconds(350);
        Assert.False(rr.Run(ctx, rrParam)); // timed out and stopped monitoring
        now = now.AddSeconds(5);
        Assert.True(rr.Run(ctx, rrParam)); // fresh window succeeds

        sessions.EndRun("tg-w1");
        return Task.CompletedTask;
    }

    private static Task TestSupportRuleVmFilterHardeningAsync()
    {
        var candidate = new SupportCardCandidate
        {
            Stats = new SupportCardStats { Hp = 1000, Atk = 500, Level = 1, Skill = 0 },
            Character = "aaaaaaaaaaaaaaaaaaaaaaaaaaaa!",
            Element = "Fire",
            ArNames = ["ar_1"],
            ArEffects = ["coin_up"]
        };

        // 1. Negative and leading-dot numeric literals
        var r1 = SupportRuleVm.EvaluateFilter("ATK > -5", candidate);
        Assert.True(r1.IsValid && r1.Matched, r1.Error);
        var r2 = SupportRuleVm.EvaluateFilter("ATK < -5", candidate);
        Assert.True(r2.IsValid && !r2.Matched, r2.Error);
        var r3 = SupportRuleVm.EvaluateFilter("Skill > -0.5", candidate);
        Assert.True(r3.IsValid && r3.Matched, r3.Error);
        var r4 = SupportRuleVm.EvaluateFilter("Level > .5", candidate);
        Assert.True(r4.IsValid && r4.Matched, r4.Error);
        var r5 = SupportRuleVm.EvaluateFilter("Skill > .5", candidate);
        Assert.True(r5.IsValid && !r5.Matched, r5.Error);
        var r6 = SupportRuleVm.EvaluateFilter("Skill > -.5", candidate);
        Assert.True(r6.IsValid && r6.Matched, r6.Error);

        // 2. Bare '-' and '.' must still be rejected
        foreach (var bad in new[] { "ATK > -", "ATK > .", "ATK > -." })
        {
            var res = SupportRuleVm.CompileFilterExpression(bad);
            Assert.False(res.IsValid, $"Expected invalid filter for '{bad}'.");
        }

        // 3. Catastrophic/polynomial backtracking regex (>2 unbounded quantifiers) is rejected fail-closed at compile time
        var slowPattern = ".*a.*a.*a.*a.*a.*a.*a.*b";
        var evilCandidate = new SupportCardCandidate
        {
            Stats = candidate.Stats,
            Character = new string('a', 60) + "!",
            Element = "Fire",
            ArNames = [],
            ArEffects = []
        };
        var evilRes = SupportRuleVm.EvaluateFilter($"char ~= '{slowPattern}'", evilCandidate);
        Assert.False(evilRes.IsValid, "Polynomial unbounded quantifier regex should be rejected at compile time.");
        Assert.False(evilRes.Matched);

        // 4. Deterministic RegexMatchTimeoutException MUST fail closed to false even under !~ and !(...)
        var timeoutRegex = new Regex("(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(1));
        var timeoutCandidate = new SupportCardCandidate
        {
            Stats = candidate.Stats,
            Character = new string('a', 35) + "!",
            Element = "Fire",
            ArNames = [new string('a', 35) + "!"],
            ArEffects = []
        };
        foreach (var expr in new[] { "char ~= 'x'", "char !~ 'x'", "!(char ~= 'x')", "not (ar ~= 'x')", "!(char ~= 'x') || ATK > 0" })
        {
            var compiled = SupportRuleVm.CompileFilterExpression(expr);
            Assert.True(compiled.IsValid && compiled.Program is not null, compiled.Error);
            Assert.Equal(1, compiled.Program!.RegexPool.Length);
            compiled.Program.RegexPool[0] = timeoutRegex;
            Assert.False(compiled.Program.Evaluate(timeoutCandidate), $"Filter '{expr}' must fail closed to false on RegexMatchTimeoutException.");
        }
        return Task.CompletedTask;
    }

    private static Task TestTimeoutGuardSessionIsolationAndCleanupAsync()
    {
        var now = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var guard = new NativeTimeoutGuard(clock: () => now);
        var sessions = new NativeSessionStore();
        sessions.AttachTimeoutGuard(guard);

        // 1. Leaking a timestamp in intent-a and advancing 301s must NOT trigger timeout in intent-b
        Assert.False(guard.CheckTimeout("intent-a", "Combat.Node"));
        now = now.AddSeconds(301);
        Assert.True(guard.CheckTimeout("intent-a", "Combat.Node"), "intent-a must time out after 301s.");
        Assert.False(guard.CheckTimeout("intent-b", "Combat.Node"), "intent-b must start a fresh window.");

        // 2. Intra-run retries within intent-b still trip after >300s
        now = now.AddSeconds(150);
        Assert.False(guard.CheckTimeout("intent-b", "Combat.Node"));
        now = now.AddSeconds(151);
        Assert.True(guard.CheckTimeout("intent-b", "Combat.Node"), "intent-b must time out after 301s.");

        // 3. Ambient MaaActionContext.PushSessionScope routes single-arg CheckTimeout/StopMonitoring by session
        using (MaaActionContext.PushSessionScope("intent-c"))
        {
            Assert.False(guard.CheckTimeout("Ambient.Node"));
        }
        now = now.AddSeconds(305);
        using (MaaActionContext.PushSessionScope("intent-d"))
        {
            Assert.False(guard.CheckTimeout("Ambient.Node"), "Ambient scope intent-d must not collide with intent-c.");
        }
        using (MaaActionContext.PushSessionScope("intent-c"))
        {
            Assert.True(guard.CheckTimeout("Ambient.Node"), "Ambient scope intent-c must time out after 305s.");
            guard.StopMonitoring("Ambient.Node");
            Assert.False(guard.CheckTimeout("Ambient.Node"), "StopMonitoring must reset intent-c's entry.");
        }

        // 4. NativeSessionStore.EndRun clears ONLY the finished session's entries, leaving other active sessions intact
        sessions.BeginRun("intent-a", sessionStateFilePath: null);
        sessions.BeginRun("intent-b", sessionStateFilePath: null);
        sessions.EndRun("intent-a");

        // intent-a now starts fresh even without advancing clock, while intent-b remains timed out
        Assert.False(guard.CheckTimeout("intent-a", "Combat.Node"), "EndRun(intent-a) must clear intent-a timeout entries.");
        Assert.True(guard.CheckTimeout("intent-b", "Combat.Node"), "EndRun(intent-a) must not affect intent-b.");

        sessions.EndRun("intent-b");
        guard.ClearAll();
        Assert.Equal(0, guard.ActiveEntryCount);
        return Task.CompletedTask;
    }

    private static Task TestSessionStoreOnTaskBoundaryAsync()
    {
        using var tmp = new TempDir();
        var now = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var guard = new NativeTimeoutGuard(clock: () => now);
        var store = new NativeSessionStore();
        store.AttachTimeoutGuard(guard);

        var sessionPath = Path.Combine(tmp.Root, "boundary.session.json");
        store.BeginRun("run-boundary-1", sessionPath);
        store.BeginRun("run-other", sessionStateFilePath: null);

        store.Update("run-boundary-1", s =>
        {
            s.IsFirstRun = false;
            s.CurrentLang = "jp";
            s.ShowSupport = true;
            s.CombatSet = true;
            s.AutoCombatMode = true;
            s.CompletedRuns = 3;
            s.StageApCost = 25;
            s.ConsumedAp = 75;
            s.RemainingAp = 45;
            s.ApUpperLimit = 120;
            s.LastLootSummary = "金币 +1000";
            s.LastLootRunIndex = 3;
            s.ChallengeGoalMode = "consume_ap";
            s.ChallengeGoalValue = 100;
            s.LeaderPos = [100, 200];
            s.DrinkTimes["Half"] = 2;
            s.SessionCompletedRuns = 3;
            s.SessionConsumedAp = 75;
            s.SessionDrinkTimes["Half"] = 2;
        });

        Assert.False(guard.CheckTimeout("run-boundary-1", "Combat.Node"));
        Assert.False(guard.CheckTimeout("run-other", "Combat.Node"));
        now = now.AddSeconds(305);
        Assert.True(guard.CheckTimeout("run-boundary-1", "Combat.Node"));
        Assert.True(guard.CheckTimeout("run-other", "Combat.Node"));

        store.OnTaskBoundary("run-boundary-1");

        var after = store.GetSnapshot("run-boundary-1");
        Assert.False(after.CombatSet);
        Assert.False(after.AutoCombatMode);
        Assert.Equal(0, after.CompletedRuns);
        Assert.Equal(0, after.StageApCost);
        Assert.Equal(0, after.ConsumedAp);
        Assert.Equal((int?)null, after.RemainingAp);
        Assert.Equal(0, after.ApUpperLimit);
        Assert.Equal("", after.LastLootSummary);
        Assert.Equal(0, after.LastLootRunIndex);
        Assert.Equal("", after.ChallengeGoalMode);
        Assert.Equal(0, after.ChallengeGoalValue);
        Assert.Equal(0, after.LeaderPos.Count);
        Assert.Equal(0, after.DrinkTimes["Half"]);

        // Session-wide totals and session metadata remain intact
        Assert.Equal(3, after.SessionCompletedRuns);
        Assert.Equal(75, after.SessionConsumedAp);
        Assert.Equal(2, after.SessionDrinkTimes["Half"]);
        Assert.Equal("jp", after.CurrentLang);
        Assert.False(after.IsFirstRun);
        Assert.True(after.ShowSupport);

        // Timeout guard for run-boundary-1 was cleared, while run-other remains intact
        Assert.False(guard.CheckTimeout("run-boundary-1", "Combat.Node"));
        Assert.True(guard.CheckTimeout("run-other", "Combat.Node"));

        store.EndRun("run-other");
        store.EndRun("run-boundary-1");
        return Task.CompletedTask;
    }

    private static Task TestInMemorySessionStoreLifecycleAsync()
    {
        using var tmp = new TempDir();
        var store = new NativeSessionStore();
        var budget = new BudgetV1Document("budget.v1", "mem-run-1", "digest-mem", false, 80, 3, 2, 1, 0, true, false, DateTimeOffset.UtcNow);

        // 1. AllowPremium=true is still rejected even when sessionStateFilePath is null
        var threwPremium = false;
        try
        {
            store.BeginRun("mem-premium", sessionStateFilePath: null, budget with { AllowPremium = true });
        }
        catch (InvalidOperationException)
        {
            threwPremium = true;
        }
        Assert.True(threwPremium, "AllowPremium=true must be rejected for in-memory runs.");

        // 2. In-memory BeginRun binds budget and fresh state with zero disk files
        store.BeginRun("mem-run-1", sessionStateFilePath: null, budget, budgetFilePath: null);
        Assert.Equal((string?)null, store.GetSessionFilePath("mem-run-1"));
        Assert.Equal(80, store.GetBudget("mem-run-1")!.MaxSpentAp);
        Assert.Equal((string?)null, store.GetBudgetFilePath("mem-run-1"));

        store.Update("mem-run-1", s => { s.ConsumedAp = 30; s.CompletedRuns = 1; });
        Assert.Equal(30, store.Read("mem-run-1", s => s.ConsumedAp));
        Assert.Equal(1, store.GetSnapshot("mem-run-1").CompletedRuns);

        store.EndRun("mem-run-1");
        Assert.Equal(0, store.ActiveSessionCount);
        Assert.Equal((BudgetV1Document?)null, store.GetBudget("mem-run-1"));
        Assert.Equal(0, Directory.GetFiles(tmp.Root).Length);

        // 3. Disk-backed EndRun removes both .session.json and .session.json.lock
        var diskPath = Path.Combine(tmp.Root, "disk-run.session.json");
        var lockPath = NativeSessionStore.GetLockFilePath(diskPath);
        store.BeginRun("disk-run", diskPath, budget);
        Assert.True(File.Exists(diskPath));
        Assert.True(File.Exists(lockPath));
        store.EndRun("disk-run");
        Assert.False(File.Exists(diskPath), "EndRun must delete session.json.");
        Assert.False(File.Exists(lockPath), "EndRun must delete session.json.lock.");
        return Task.CompletedTask;
    }

    private static Task TestTinyOcrBridgeSafetyAndSafeHandleAsync()
    {
        using var tmp = new TempDir();

        // 1. Constructor maxWidth 16-byte alignment (default 560 matching combat_drink) and targetWidth preservation up to MaxWidth (4096)
        using var defaultBridge = new TinyOcrBridge(tmp.Root);
        Assert.Equal(560, defaultBridge.InitializedMaxWidth);
        Assert.Equal(480, defaultBridge.ResolveAlignedTargetWidth(480));
        Assert.Equal(4096, defaultBridge.ResolveAlignedTargetWidth(4096));
        Assert.Equal(4096, defaultBridge.ResolveAlignedTargetWidth(8192));
        Assert.Equal(304, defaultBridge.ResolveAlignedTargetWidth(300));
        Assert.Equal(160, defaultBridge.ResolveAlignedTargetWidth(155));
        Assert.Equal(16, defaultBridge.ResolveAlignedTargetWidth(1));

        using var customBridge = new TinyOcrBridge(tmp.Root, maxWidth: 200);
        Assert.Equal(208, customBridge.InitializedMaxWidth);
        Assert.Equal(480, customBridge.ResolveAlignedTargetWidth(480));
        Assert.Equal(512, customBridge.ResolveAlignedTargetWidth(512));

        // 2. 64-bit crop bounds validation before pinning
        var smallBuf = new byte[100];
        var invalidCrops = new (string Label, TinyOcrCrop Crop)[]
        {
            ("null buffer", new TinyOcrCrop(null!, 0, 1, 1, 3)),
            ("zero width", new TinyOcrCrop(smallBuf, 0, 1, 0, 3)),
            ("negative height", new TinyOcrCrop(smallBuf, 0, -2, 1, 3)),
            ("negative offset", new TinyOcrCrop(smallBuf, -1, 1, 1, 3)),
            ("stride < Width * 3", new TinyOcrCrop(smallBuf, 0, 2, 10, 29)),
            ("span exceeds Buffer.Length", new TinyOcrCrop(smallBuf, 10, 4, 10, 30)),
            ("32-bit int overflow in Height * Stride", new TinyOcrCrop(smallBuf, 0, 100_000, 10_000, 30_000))
        };

        foreach (var (label, crop) in invalidCrops)
        {
            var threw = false;
            try
            {
                defaultBridge.RecognizeBatchBgr([crop]);
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            Assert.True(threw, $"Expected ArgumentException/ArgumentOutOfRangeException for invalid crop: {label}");
        }

        // Valid crop passes validation (returns empty because DLL is unavailable)
        var validCrop = new TinyOcrCrop(new byte[30 * 4], 0, 4, 10, 30);
        var validRes = defaultBridge.RecognizeBatchBgr([validCrop], targetWidth: 512);
        Assert.Equal(0, validRes.Count);

        // 3. SafeHandle deterministic ordering (destroy before free) and idempotency
        var order = new List<string>();
        var handle = new TinyOcrNativeHandle(
            libHandle: (nint)0x1111,
            engineHandle: (nint)0x2222,
            destroyEngine: h => order.Add($"destroy:0x{h.ToInt64():x}"),
            freeLibrary: h => order.Add($"free:0x{h.ToInt64():x}"));
        handle.Dispose();
        handle.Dispose(); // idempotent second call
        Assert.Equal(2, order.Count);
        Assert.Equal("destroy:0x2222", order[0]);
        Assert.Equal("free:0x1111", order[1]);

        // 4. SafeHandle finalizer releases engine before library without explicit Dispose
        var finalizedOrder = new List<string>();
        static void AllocateUnclosedHandle(List<string> log)
        {
            _ = new TinyOcrNativeHandle(
                libHandle: (nint)0x3333,
                engineHandle: (nint)0x4444,
                destroyEngine: h => log.Add($"destroy:0x{h.ToInt64():x}"),
                freeLibrary: h => log.Add($"free:0x{h.ToInt64():x}"));
        }
        AllocateUnclosedHandle(finalizedOrder);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.Equal(2, finalizedOrder.Count);
        Assert.Equal("destroy:0x4444", finalizedOrder[0]);
        Assert.Equal("free:0x3333", finalizedOrder[1]);
        return Task.CompletedTask;
    }

    private sealed class CountingTinyOcrEngine : ITinyOcrEngine
    {
        public int DisposeCount { get; private set; }
        public bool IsAvailable => false;
        public string StatusDetail => "counting-fake";
        public IReadOnlyList<TinyOcrItemResult> RecognizeBatchBgr(IReadOnlyList<TinyOcrCrop> crops, int targetWidth = 160, bool digitOnly = false) => [];
        public void Dispose() => DisposeCount++;
    }

    private static async Task TestLazyTinyOcrDisposalAndDryRunDiagnosticsAsync()
    {
        using var tmp = new TempDir();

        // 1. Selecting only non-OCR handlers creates ZERO TinyOcrBridge instances
        var createdCount = 0;
        using (var nonOcrRegistry = new MaaCustomHandlerRegistry())
        {
            var registered = NativeAgentCatalog.Default.Register(
                nonOcrRegistry,
                tmp.Root,
                nativeHandlersMode: "Counter,Debug,DungeonFail,InfoShareAction,MissionLogic",
                options: null,
                tinyOcrFactory: () =>
                {
                    createdCount++;
                    return new CountingTinyOcrEngine();
                });
            Assert.Equal(5, registered);
            Assert.Equal(0, createdCount);
            Assert.Equal(0, nonOcrRegistry.OwnedResourceCount);
        }

        // 2. Selecting OCR handlers creates ZERO instances during Register (truly lazy)
        CountingTinyOcrEngine? catalogCreated = null;
        var ocrRegistry = new MaaCustomHandlerRegistry();
        var ocrRegistered = NativeAgentCatalog.Default.Register(
            ocrRegistry,
            tmp.Root,
            nativeHandlersMode: "ResourceRecord,QuestSelect,AutoCombat",
            options: null,
            tinyOcrFactory: () =>
            {
                createdCount++;
                catalogCreated = new CountingTinyOcrEngine();
                return catalogCreated;
            });
        Assert.Equal(3, ocrRegistered);
        Assert.Equal(0, createdCount);
        Assert.Equal(0, ocrRegistry.OwnedResourceCount);

        // Registering all 17 handlers in auto mode also creates ZERO instances
        using (var autoRegistry = new MaaCustomHandlerRegistry())
        {
            var autoCreated = 0;
            var autoRegCount = NativeAgentCatalog.Default.Register(
                autoRegistry,
                tmp.Root,
                nativeHandlersMode: "auto",
                options: null,
                tinyOcrFactory: () =>
                {
                    autoCreated++;
                    return new CountingTinyOcrEngine();
                });
            Assert.Equal(17, autoRegCount);
            Assert.Equal(0, autoCreated);
            Assert.Equal(0, autoRegistry.OwnedResourceCount);
        }

        // First OCR execution triggers factory ONCE and registers owned resource; second execution reuses it
        Assert.True(ocrRegistry.TryGetAction(ResourceRecordAction.HandlerName, out var rrAction));
        var ocrCtx = new FakeActionContext
        {
            CachedFrame = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3)
        };
        rrAction!.Run(ocrCtx, new MaaActionParam(1, "ResourceRecord.Batch", ResourceRecordAction.HandlerName, "", 0, default));
        Assert.Equal(1, createdCount);
        Assert.NotNull(catalogCreated);
        Assert.Equal(1, ocrRegistry.OwnedResourceCount);
        Assert.Equal(0, catalogCreated!.DisposeCount);

        rrAction.Run(ocrCtx, new MaaActionParam(2, "ResourceRecord.Batch", ResourceRecordAction.HandlerName, "", 0, default));
        Assert.Equal(1, createdCount);
        Assert.Equal(1, ocrRegistry.OwnedResourceCount);

        var backend = new MaaExecutionBackend(customHandlers: ocrRegistry);
        var runtime = new EngineRuntime(tmp.Root, backend: backend);
        await runtime.DisposeAsync();
        Assert.Equal(1, catalogCreated.DisposeCount);

        // Disposing runtime before any OCR call keeps createdCount == 0
        var unusedCreated = 0;
        var unusedRegistry = new MaaCustomHandlerRegistry();
        NativeAgentCatalog.Default.Register(
            unusedRegistry,
            tmp.Root,
            nativeHandlersMode: "ResourceRecord",
            options: null,
            tinyOcrFactory: () =>
            {
                unusedCreated++;
                return new CountingTinyOcrEngine();
            });
        await using (new EngineRuntime(tmp.Root, backend: new MaaExecutionBackend(customHandlers: unusedRegistry)))
        {
        }
        Assert.Equal(0, unusedCreated);

        // 3. Caller-supplied TinyOcrEngine is NEVER disposed by MaaCustomHandlerRegistry
        var callerSupplied = new CountingTinyOcrEngine();
        using (var callerRegistry = NativeAgentCatalog.Default.CreateRegistry(
            tmp.Root,
            nativeHandlersMode: "ResourceRecord",
            options: new NativeAgentOptions(TinyOcrEngine: callerSupplied)))
        {
            Assert.True(callerRegistry.TryGetAction(ResourceRecordAction.HandlerName, out var callerAction));
            callerAction!.Run(ocrCtx, new MaaActionParam(3, "ResourceRecord.Batch", ResourceRecordAction.HandlerName, "", 0, default));
            Assert.Equal(0, callerRegistry.OwnedResourceCount);
        }
        Assert.Equal(0, callerSupplied.DisposeCount);

        // 3b. Triggering lazy TinyOCR after MaaCustomHandlerRegistry.Dispose throws ObjectDisposedException and immediately disposes engine
        var disposedRegistry = new MaaCustomHandlerRegistry();
        CountingTinyOcrEngine? leakedCandidate = null;
        NativeAgentCatalog.Default.Register(
            disposedRegistry,
            tmp.Root,
            nativeHandlersMode: "ResourceRecord",
            options: null,
            tinyOcrFactory: () =>
            {
                leakedCandidate = new CountingTinyOcrEngine();
                return leakedCandidate;
            });
        Assert.True(disposedRegistry.TryGetAction(ResourceRecordAction.HandlerName, out var postDisposeAction));
        disposedRegistry.Dispose();
        var threwOnDisposedReg = false;
        try
        {
            postDisposeAction!.Run(ocrCtx, new MaaActionParam(4, "ResourceRecord.Batch", ResourceRecordAction.HandlerName, "", 0, default));
        }
        catch (ObjectDisposedException)
        {
            threwOnDisposedReg = true;
        }
        Assert.True(threwOnDisposedReg, "Resolving owned TinyOCR after registry disposal must throw ObjectDisposedException.");
        Assert.NotNull(leakedCandidate);
        Assert.Equal(1, leakedCandidate!.DisposeCount);

        // 4. Dry-run CliEngineClient.CreateRuntime produces identical native_agent.handlers diagnostics without instantiating handlers
        var defaultAssetsDir = Path.Combine(tmp.Root, "assets");
        using var fullRegistry = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "auto", new NativeAgentOptions(AssetsDirectory: defaultAssetsDir));
        var expectedDiag = NativeAgentCatalog.Default.BuildDiagnosticCheck(fullRegistry, "auto", tmp.Root, assetsDirectory: defaultAssetsDir);
        var metadataDiag = NativeAgentCatalog.Default.BuildDiagnosticCheck("auto", tmp.Root, assetsDirectory: defaultAssetsDir);
        Assert.Equal(expectedDiag.Id, metadataDiag.Id);
        Assert.Equal(expectedDiag.Status, metadataDiag.Status);
        Assert.Equal(expectedDiag.Message, metadataDiag.Message);
        Assert.Equal(expectedDiag.Detail, metadataDiag.Detail);

        await using var dryRunRuntime = CliEngineClient.CreateRuntime(tmp.Root, backendMode: "dry-run");
        var report = await dryRunRuntime.InspectDiagnosticsAsync();
        var dryCheck = report.Checks.FirstOrDefault(c => c.Id == "native_agent.handlers");
        Assert.NotNull(dryCheck);
        Assert.Equal(expectedDiag.Status, dryCheck!.Status);
        Assert.Equal(expectedDiag.Message, dryCheck.Message);
        Assert.Equal(expectedDiag.Detail, dryCheck.Detail);
    }

    private static async Task TestNativeAssetLocatorAndExternalAssetsDoctorAsync()
    {
        var prevLegacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        var prevAvatarIndex = Environment.GetEnvironmentVariable("HAA_AVATAR_INDEX_V2_PATH");
        var prevOcrTiny = Environment.GetEnvironmentVariable("HAA_OCR_TINY_DIR");
        Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", null);
        Environment.SetEnvironmentVariable("HAA_AVATAR_INDEX_V2_PATH", null);
        Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", null);
        try
        {
            await RunNativeAssetLocatorAndExternalAssetsDoctorCoreAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", prevLegacyRepo);
            Environment.SetEnvironmentVariable("HAA_AVATAR_INDEX_V2_PATH", prevAvatarIndex);
            Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", prevOcrTiny);
        }
    }

    private static async Task RunNativeAssetLocatorAndExternalAssetsDoctorCoreAsync()
    {
        using var rootTmp = new TempDir();
        using var extTmp = new TempDir();

        var extAssets = Path.Combine(extTmp.Root, "shared_assets");
        var ocrDir = Path.Combine(extAssets, "model", "ocr_tiny");
        var indexDir = Path.Combine(extAssets, "index");
        var imgDir = Path.Combine(extAssets, "resource", "base", "image");
        var combatDir = Path.Combine(extAssets, "data", "auto_combat");
        Directory.CreateDirectory(ocrDir);
        Directory.CreateDirectory(indexDir);
        Directory.CreateDirectory(imgDir);
        Directory.CreateDirectory(combatDir);

        File.WriteAllText(Path.Combine(ocrDir, TinyOcrBridge.DllFileName), "stub-dll");
        File.WriteAllText(Path.Combine(ocrDir, TinyOcrBridge.WeightsFileName), "stub-weights");
        File.WriteAllText(Path.Combine(ocrDir, TinyOcrBridge.KeysFileName), "a\nb\n");
        File.WriteAllBytes(Path.Combine(indexDir, NativeAssetLocator.AvatarIndexFileName), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(indexDir, "characters.json"), """{"cthugha":{"01":{"element":"fire","path":"char/cthugha_01.png"}}}""");
        File.WriteAllText(Path.Combine(combatDir, "quest.json"), """{"source":"external_assets","fight":{"pos":{}}}""");

        // 1. All 5 native asset categories resolve from external --assets when --root is empty
        var locator = new NativeAssetLocator(rootTmp.Root, extAssets);
        var tinyPaths = locator.ResolveTinyOcrAssets();
        Assert.True(tinyPaths.Found, "TinyOCR should resolve from <assets>/model/ocr_tiny.");
        Assert.Equal(Path.GetFullPath(Path.Combine(ocrDir, TinyOcrBridge.DllFileName)), tinyPaths.DllPath);
        Assert.Equal(Path.GetFullPath(Path.Combine(indexDir, NativeAssetLocator.AvatarIndexFileName)), locator.ResolveAvatarIndexPath());
        Assert.Equal(Path.GetFullPath(indexDir), locator.ResolveTraverseIndexDirectory());
        Assert.Equal(Path.GetFullPath(imgDir), locator.ResolveTraverseImageDirectory());

        var extCfg = AutoCombatAction.FindCombatConfig(rootTmp.Root, "quest.json", extAssets);
        Assert.NotNull(extCfg);
        Assert.Equal("external_assets", extCfg!["source"]!.GetValue<string>());

        // Backward-compatible static helpers forward external assetsDirectory properly
        Assert.True(TinyOcrBridge.ResolveAssetPaths(rootTmp.Root, assetsDirectory: extAssets).Found);
        Assert.Equal(Path.GetFullPath(Path.Combine(indexDir, NativeAssetLocator.AvatarIndexFileName)), AvatarIndexV2.ResolveIndexPath(rootTmp.Root, assetsDirectory: extAssets));
        Assert.Equal(Path.GetFullPath(indexDir), TraverseMetadataCatalog.ResolveIndexDirectory(rootTmp.Root, extAssets));
        var catalog = TraverseMetadataCatalog.LoadFromWorkspace(rootTmp.Root, extAssets);
        Assert.True(catalog.CharacterEntries.ContainsKey("cthugha"));

        // 2. Local <root>/data/auto_combat overrides <assets>/data/auto_combat, while path traversal stays blocked
        var localCombatDir = Path.Combine(rootTmp.Root, "data", "auto_combat");
        Directory.CreateDirectory(localCombatDir);
        File.WriteAllText(Path.Combine(localCombatDir, "quest.json"), """{"source":"local_override","fight":{"pos":{}}}""");
        var localCfg = AutoCombatAction.FindCombatConfig(rootTmp.Root, "quest.json", extAssets);
        Assert.NotNull(localCfg);
        Assert.Equal("local_override", localCfg!["source"]!.GetValue<string>());

        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(rootTmp.Root, "../escape.json", extAssets));
        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(rootTmp.Root, "/etc/passwd", extAssets));
        Assert.Equal((JsonObject?)null, AutoCombatAction.FindCombatConfig(rootTmp.Root, @"C:\Windows\win.ini", extAssets));

        // 3. haa doctor (both dry-run and maa modes) reports ok when all required native assets exist in external --assets
        await using (var dryOkRuntime = CliEngineClient.CreateRuntime(rootTmp.Root, extAssets, backendMode: "dry-run"))
        {
            var report = await dryOkRuntime.InspectDiagnosticsAsync();
            var chk = report.Checks.Single(c => c.Id == "native_agent.handlers");
            Assert.Equal("ok", chk.Status);
            Assert.Contains("missing_assets=none", chk.Detail ?? "");
            Assert.Contains(Path.GetFullPath(extAssets), chk.Detail ?? "");
        }

        await using (var maaOkRuntime = CliEngineClient.CreateRuntime(rootTmp.Root, extAssets, backendMode: "maa"))
        {
            var report = await maaOkRuntime.InspectDiagnosticsAsync();
            var chk = report.Checks.Single(c => c.Id == "native_agent.handlers");
            Assert.Equal("ok", chk.Status);
            Assert.Contains("missing_assets=none", chk.Detail ?? "");
        }

        // 4. Deleting avatar index causes haa doctor to report warn (not error) with clear missing-asset detail and exit 0
        File.Delete(Path.Combine(indexDir, NativeAssetLocator.AvatarIndexFileName));
        await using (var dryWarnRuntime = CliEngineClient.CreateRuntime(rootTmp.Root, extAssets, backendMode: "dry-run"))
        {
            var report = await dryWarnRuntime.InspectDiagnosticsAsync();
            var chk = report.Checks.Single(c => c.Id == "native_agent.handlers");
            Assert.Equal("warn", chk.Status);
            Assert.Contains("avatar_index", chk.Message);
            Assert.Contains("missing_assets=avatar_index", chk.Detail ?? "");
        }

        var prevOut = Console.Out;
        try
        {
            using var sw = new StringWriter();
            Console.SetOut(sw);
            var exitCode = await Haa.Cli.Program.Main([
                "doctor", "--root", rootTmp.Root, "--assets", extAssets, "--standalone"
            ]);
            Assert.Equal(0, exitCode);
            var cliReport = JsonSerializer.Deserialize(sw.ToString(), EngineJsonContext.Default.DiagnosticReport);
            Assert.NotNull(cliReport);
            var cliChk = cliReport!.Checks.Single(c => c.Id == "native_agent.handlers");
            Assert.Equal("warn", cliChk.Status);
            Assert.Contains("missing_assets=avatar_index", cliChk.Detail ?? "");
        }
        finally
        {
            Console.SetOut(prevOut);
        }
    }

    private static Task TestTinyOcrDiagnosticCheckAsync()
    {
        var prevLegacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        var prevOcrTiny = Environment.GetEnvironmentVariable("HAA_OCR_TINY_DIR");
        var prevEager = Environment.GetEnvironmentVariable(NativeAgentCatalog.EagerLoadAssetsEnvVar);
        Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", null);
        Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", null);
        Environment.SetEnvironmentVariable(NativeAgentCatalog.EagerLoadAssetsEnvVar, null);
        try
        {
            using var tmp = new TempDir();
            var assetsDir = Path.Combine(tmp.Root, "assets");
            var ocrDir = Path.Combine(assetsDir, "model", "ocr_tiny");
            Directory.CreateDirectory(ocrDir);

            // 1. Windows with all 3 files missing -> status "warn" listing all 3 missing files
            var winMissingAll = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                tmp.Root,
                assetsDirectory: assetsDir,
                eagerLoadOverride: false,
                isWindowsOverride: true);
            Assert.Equal("native_agent.tiny_ocr", winMissingAll.Id);
            Assert.Equal("native_agent", winMissingAll.Category);
            Assert.Equal("warn", winMissingAll.Status);
            Assert.Contains(TinyOcrBridge.DllFileName, winMissingAll.Detail ?? "");
            Assert.Contains(TinyOcrBridge.WeightsFileName, winMissingAll.Detail ?? "");
            Assert.Contains(TinyOcrBridge.KeysFileName, winMissingAll.Detail ?? "");
            Assert.Contains("tiny_ocr=fallback", winMissingAll.Detail ?? "");

            // 2. Windows with partial files (only keys_v6_tiny.txt missing) -> status "warn" listing only missing file
            File.WriteAllText(Path.Combine(ocrDir, TinyOcrBridge.DllFileName), "stub-dll");
            File.WriteAllText(Path.Combine(ocrDir, TinyOcrBridge.WeightsFileName), "stub-weights");
            var winMissingKeys = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                tmp.Root,
                assetsDirectory: assetsDir,
                eagerLoadOverride: false,
                isWindowsOverride: true);
            Assert.Equal("warn", winMissingKeys.Status);
            Assert.Contains($"missing_files={TinyOcrBridge.KeysFileName}", winMissingKeys.Detail ?? "");
            Assert.False((winMissingKeys.Detail ?? "").Contains(TinyOcrBridge.DllFileName, StringComparison.Ordinal),
                "Present DLL should not be listed in missing_files.");

            // 3. Windows with all 3 files present (non-eager) -> status "ok" with available detail
            File.WriteAllText(Path.Combine(ocrDir, TinyOcrBridge.KeysFileName), "0\n1\n");
            var winAvailable = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                tmp.Root,
                assetsDirectory: assetsDir,
                eagerLoadOverride: false,
                isWindowsOverride: true);
            Assert.Equal("native_agent.tiny_ocr", winAvailable.Id);
            Assert.Equal("ok", winAvailable.Status);
            Assert.Contains("tiny_ocr=available", winAvailable.Detail ?? "");
            Assert.Contains("missing_files=none", winAvailable.Detail ?? "");

            // 4. Windows eager-load: available engine -> status "ok" with tiny_ocr=loaded; unavailable engine -> status "warn"
            using var fakeLoaded = new FakeTinyOcrEngine(available: true, results: []);
            var winEagerOk = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                tmp.Root,
                assetsDirectory: assetsDir,
                eagerLoadOverride: true,
                isWindowsOverride: true,
                eagerTinyOcrOverride: fakeLoaded);
            Assert.Equal("ok", winEagerOk.Status);
            Assert.Contains("tiny_ocr=loaded", winEagerOk.Detail ?? "");
            Assert.Contains("eager_load=true", winEagerOk.Detail ?? "");

            using var fakeFailed = new FakeTinyOcrEngine(available: false, results: []);
            var winEagerWarn = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                tmp.Root,
                assetsDirectory: assetsDir,
                eagerLoadOverride: true,
                isWindowsOverride: true,
                eagerTinyOcrOverride: fakeFailed);
            Assert.Equal("warn", winEagerWarn.Status);
            Assert.Contains("tiny_ocr=fallback", winEagerWarn.Detail ?? "");
            Assert.Contains("eager_load=true", winEagerWarn.Detail ?? "");

            // 5. Non-Windows platform -> always status "info" (whether files are present or missing)
            var nonWinPresent = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                tmp.Root,
                assetsDirectory: assetsDir,
                eagerLoadOverride: false,
                isWindowsOverride: false);
            Assert.Equal("native_agent.tiny_ocr", nonWinPresent.Id);
            Assert.Equal("info", nonWinPresent.Status);
            Assert.Contains("platform=non-windows", nonWinPresent.Detail ?? "");

            File.Delete(Path.Combine(ocrDir, TinyOcrBridge.DllFileName));
            var nonWinMissing = NativeAgentCatalog.Default.BuildTinyOcrDiagnosticCheck(
                tmp.Root,
                assetsDirectory: assetsDir,
                eagerLoadOverride: false,
                isWindowsOverride: false);
            Assert.Equal("info", nonWinMissing.Status);
            Assert.Contains(TinyOcrBridge.DllFileName, nonWinMissing.Detail ?? "");

            // 6. BuildDiagnosticChecks emits both native_agent.handlers (preserving existing behavior) and native_agent.tiny_ocr
            using var reg = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "auto", new NativeAgentOptions(AssetsDirectory: assetsDir));
            var checks = NativeAgentCatalog.Default.BuildDiagnosticChecks(reg, "auto", tmp.Root, assetsDirectory: assetsDir);
            Assert.Equal(2, checks.Count);
            Assert.Equal("native_agent.handlers", checks[0].Id);
            Assert.Equal("native_agent.tiny_ocr", checks[1].Id);
            var singleCheck = NativeAgentCatalog.Default.BuildDiagnosticCheck(reg, "auto", tmp.Root, assetsDirectory: assetsDir);
            Assert.Equal(singleCheck, checks[0]);

            var dryChecks = NativeAgentCatalog.Default.BuildDiagnosticChecks("auto", tmp.Root, assetsDirectory: assetsDir);
            Assert.Equal(2, dryChecks.Count);
            Assert.Equal("native_agent.handlers", dryChecks[0].Id);
            Assert.Equal("native_agent.tiny_ocr", dryChecks[1].Id);
            Assert.Equal(checks[1].Status, dryChecks[1].Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAA_LEGACY_REPO_DIR", prevLegacyRepo);
            Environment.SetEnvironmentVariable("HAA_OCR_TINY_DIR", prevOcrTiny);
            Environment.SetEnvironmentVariable(NativeAgentCatalog.EagerLoadAssetsEnvVar, prevEager);
        }

        return Task.CompletedTask;
    }
}
