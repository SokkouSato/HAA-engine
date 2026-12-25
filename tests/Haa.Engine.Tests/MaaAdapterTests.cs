using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Cli;
using Haa.Engine.Abstractions;
using Haa.Engine.Maa;

namespace Haa.Engine.Tests;

public static class MaaAdapterTests
{
    private static readonly byte[] SamplePng1x1 = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private sealed class FakeAdbEnvironment(params string[] adbPaths) : IAdbEnvironment
    {
        public bool FileExists(string path) => adbPaths.Contains(path, StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath) => adbPaths;
    }

    private sealed class FakeAdbCommandRunner : IAdbCommandRunner
    {
        public Func<string, IReadOnlyList<string>, AdbTextCommandResult>? OnText { get; set; }
        public Func<string, IReadOnlyList<string>, AdbBinaryCommandResult>? OnBinary { get; set; }
        public List<string> Invocations { get; } = [];

        public Task<AdbTextCommandResult> RunTextAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(string.Join(" ", arguments));
            var res = OnText?.Invoke(executablePath, arguments) ?? new AdbTextCommandResult(0, "", "", false);
            return Task.FromResult(res);
        }

        public Task<AdbBinaryCommandResult> RunBinaryAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(string.Join(" ", arguments));
            var res = OnBinary?.Invoke(executablePath, arguments) ?? new AdbBinaryCommandResult(0, [], "", false);
            return Task.FromResult(res);
        }
    }

    private sealed class FakeMaaSession : IMaaNativeSession
    {
        public string FrameworkVersion => "v6.0.0-test";
        public bool IsConnected { get; private set; }
        public bool IsResourceLoaded { get; private set; }
        public bool IsTaskerInited { get; set; } = true;
        public bool IsAgentConnected { get; private set; }
        public event Action<MaaNativeEvent>? TaskerEvent;
        public List<(string Entry, string OverrideJson)> ExecutedTasks { get; } = [];
        public List<string> LoadedBundles { get; } = [];
        public string? LastAgentBinaryPath { get; private set; }
        public bool LastUseTcpAgent { get; private set; }
        public string? LastPreferredAgentId { get; private set; }
        public int PostStopCount;
        public int DisconnectAgentCount;
        public int DisposeCount;
        public bool IgnoreGracefulStop { get; set; }
        public bool FailResourceLoad { get; set; }
        public bool FailControllerConnect { get; set; }
        public MaaCapturedFrameInfo? FrameToReturn { get; set; } = new(1280, 720, 3, 1280 * 720 * 3);
        public TaskCompletionSource<bool> TaskStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<MaaNativeTaskResult> TaskFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ConfigureGlobal(string logDir) { }

        public int RegisterCustomHandlers(MaaCustomHandlerRegistry registry) => registry.Count;

        public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct)
        {
            if (FailResourceLoad)
                return Task.FromResult(false);
            LoadedBundles.Clear();
            LoadedBundles.AddRange(bundlePaths);
            IsResourceLoaded = true;
            return Task.FromResult(true);
        }

        public Task<bool> ConnectControllerAsync(
            string adbPath,
            string deviceAddress,
            int displayShortSide,
            TimeSpan timeout,
            CancellationToken ct,
            string? agentBinaryPath = null)
        {
            LastAgentBinaryPath = agentBinaryPath;
            if (FailControllerConnect)
                return Task.FromResult(false);
            IsConnected = true;
            return Task.FromResult(true);
        }

        public Task<MaaCapturedFrameInfo?> CaptureScreenAsync(TimeSpan timeout, CancellationToken ct)
            => Task.FromResult(FrameToReturn);

        public (int Width, int Height)? GetResolution() => IsConnected ? (1920, 1080) : null;

        public string? GetDeviceUuid() => IsConnected ? "fake-uuid-5554" : null;

        public string PrepareAgentClient(int timeoutMs, bool useTcp = true, string? preferredIdentifier = null)
        {
            LastUseTcpAgent = useTcp;
            LastPreferredAgentId = preferredIdentifier;
            return useTcp ? "127.0.0.1:45678" : (preferredIdentifier ?? "haa-ipc-id");
        }

        public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct)
        {
            IsAgentConnected = true;
            return Task.FromResult(true);
        }

        public void DisconnectAgent()
        {
            IsAgentConnected = false;
            Interlocked.Increment(ref DisconnectAgentCount);
        }

        public async Task<MaaNativeTaskResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct)
        {
            ExecutedTasks.Add((entry, pipelineOverrideJson));
            TaskerEvent?.Invoke(new MaaNativeEvent("Task.Starting", "{\"entry\":\"" + entry + "\"}"));
            TaskStarted.TrySetResult(true);

            if (!IgnoreGracefulStop)
            {
                using var reg = ct.Register(() =>
                    TaskFinish.TrySetResult(new MaaNativeTaskResult(false, MaaStatus.Cancelled, "Graceful stop")));
                return await TaskFinish.Task;
            }

            return await TaskFinish.Task;
        }

        public void PostStop() => Interlocked.Increment(ref PostStopCount);

        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }

    private sealed class FakeMaaSessionFactory(MaaRuntimeProbeResult probe, FakeMaaSession? session = null) : IMaaNativeSessionFactory
    {
        public MaaRuntimeProbeResult ProbeRuntime(string? configuredRuntimeDir, string workspaceRoot) => probe;
        public IMaaNativeSession CreateSession(string runtimeDirectory)
            => session ?? throw new InvalidOperationException("No fake session supplied.");
    }

    private sealed class FakeAgentProcess : IAgentChildProcess
    {
        public int ProcessId => 42424;
        public bool AssignedToJobObject => true;
        public bool HasExited { get; private set; }
        public int ForceKillCount;

        public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(true);

        public void ForceKillTree()
        {
            Interlocked.Increment(ref ForceKillCount);
            HasExited = true;
        }

        public void Dispose()
        {
            HasExited = true;
        }
    }

    private sealed class FakeAgentLauncher(FakeAgentProcess proc) : IAgentChildProcessLauncher
    {
        public IReadOnlyDictionary<string, string>? CapturedEnv { get; private set; }

        public IAgentChildProcess Start(
            string pythonExe,
            string agentScriptPath,
            string identifier,
            string workingDirectory,
            IReadOnlyDictionary<string, string> environment,
            Action<string, bool> onOutputLine)
        {
            CapturedEnv = new Dictionary<string, string>(environment, StringComparer.Ordinal);
            onOutputLine("agent ready", false);
            return proc;
        }
    }

    private static RunDraft CreateSampleDraft(string? deviceId = null) => new(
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
        Budget: new RunBudget(MaxSpentAp: 60, MaxRuns: 2, AllowPremium: false, MaxMiniPotions: 1, MaxHalfPotions: 0, MaxFullPotions: 0),
        DeviceId: deviceId);

    public static void Register(TestRunner runner)
    {
        runner.Add("Haa.Engine.Maa: ADB devices -l parsing, wm size parsing, and focused activity parsing", () =>
        {
            const string sampleOutput = """
            * daemon not running; starting now at tcp:5037
            * daemon started successfully
            List of devices attached
            127.0.0.1:16384        device product:MuMu model:MuMu_12 device:mumu transport_id:1
            emulator-5554          device product:sdk_gphone64_x86_64 model:LDPlayer9 device:generic_x86_64
            127.0.0.1:5555         offline
            USB001                 unauthorized
            """;

            var parsed = AdbDeviceProvider.ParseAdbDevicesOutput(sampleOutput);
            Assert.Equal(4, parsed.Count);
            Assert.Equal("127.0.0.1:16384", parsed[0].Serial);
            Assert.Equal("device", parsed[0].State);
            Assert.Equal("MuMu_12", parsed[0].Model);
            Assert.Equal("emulator-5554", parsed[1].Serial);
            Assert.Equal("LDPlayer9", parsed[1].Model);
            Assert.Equal("offline", parsed[2].State);
            Assert.Equal("unauthorized", parsed[3].State);

            Assert.Equal("1280x720", AdbDeviceProvider.ParseWmSizeOutput("Physical size: 1920x1080\nOverride size: 1280x720"));
            Assert.Equal("1920x1080", AdbDeviceProvider.ParseWmSizeOutput("Physical size: 1920x1080"));

            var normalTag = AdbDeviceProvider.ParseFocusedActivityTag(
                "  mCurrentFocus=Window{a1b2c3 u0 jp.co.lifewonders.housamo/com.unity3d.player.UnityPlayerActivity}");
            Assert.Equal("jp.co.lifewonders.housamo/com.unity3d.player.UnityPlayerActivity", normalTag);
            Assert.False(AdbDeviceProvider.IsBlockedScreen(normalTag));

            var authTag = AdbDeviceProvider.ParseFocusedActivityTag(
                "  mCurrentFocus=Window{d4e5f6 u0 jp.co.lifewonders.housamo/.AccountTransferAuthActivity}");
            Assert.Equal("jp.co.lifewonders.housamo/.AccountTransferAuthActivity", authTag);
            Assert.True(AdbDeviceProvider.IsBlockedScreen(authTag));

            Assert.True(AdbDeviceProvider.TryParsePngDimensions(SamplePng1x1, out var w, out var h));
            Assert.Equal(1, w);
            Assert.Equal(1, h);
        });

        runner.AddAsync("Haa.Engine.Maa: AdbDeviceProvider discovery, screencap PNG capture, and AUTH_SCREEN_BLOCKED guard", async () =>
        {
            // 1. Missing ADB -> ADB_NOT_FOUND
            var noAdbProvider = new AdbDeviceProvider(
                env: new FakeAdbEnvironment(),
                runner: new FakeAdbCommandRunner());
            var noAdbDisc = await noAdbProvider.DiscoverAsync();
            Assert.Equal(0, noAdbDisc.Devices.Count);
            var noAdbCap = await noAdbProvider.CaptureScreenAsync("127.0.0.1:16384");
            Assert.False(noAdbCap.Ok);
            Assert.Equal("ADB_NOT_FOUND", noAdbCap.ErrorCode);

            // 2. Discover + auth-screen block + valid PNG capture + offline check
            var runnerMock = new FakeAdbCommandRunner();
            var currentFocusWindow = "  mCurrentFocus=Window{111 u0 jp.co.lifewonders.housamo/.AccountTransferAuthActivity}";

            runnerMock.OnText = (_, args) =>
            {
                var cmd = string.Join(" ", args);
                if (cmd == "devices -l")
                {
                    return new AdbTextCommandResult(0,
                        "List of devices attached\n127.0.0.1:16384 device model:MuMu_12\n127.0.0.1:5555 offline\n",
                        "", false);
                }
                if (cmd.EndsWith("shell wm size", StringComparison.Ordinal))
                {
                    return new AdbTextCommandResult(0, "Physical size: 1280x720\n", "", false);
                }
                if (cmd.Contains("dumpsys window displays", StringComparison.Ordinal))
                {
                    return new AdbTextCommandResult(0, currentFocusWindow, "", false);
                }
                return new AdbTextCommandResult(0, "", "", false);
            };
            runnerMock.OnBinary = (_, _) => new AdbBinaryCommandResult(0, SamplePng1x1, "", false);

            var provider = new AdbDeviceProvider(
                env: new FakeAdbEnvironment(@"C:\mock\adb.exe"),
                runner: runnerMock);

            var disc = await provider.DiscoverAsync();
            Assert.Equal(2, disc.Devices.Count);
            Assert.True(disc.Devices[0].Online);
            Assert.Equal("127.0.0.1:16384", disc.Devices[0].DeviceId);
            Assert.Equal("1280x720", disc.Devices[0].Resolution);
            Assert.False(disc.Devices[1].Online);

            // Offline device -> DEVICE_OFFLINE
            var offCap = await provider.CaptureScreenAsync("127.0.0.1:5555");
            Assert.False(offCap.Ok);
            Assert.Equal("DEVICE_OFFLINE", offCap.ErrorCode);

            // Auth activity -> AUTH_SCREEN_BLOCKED without running screencap!
            runnerMock.Invocations.Clear();
            var authCap = await provider.CaptureScreenAsync("127.0.0.1:16384", "inspect");
            Assert.False(authCap.Ok);
            Assert.Equal("AUTH_SCREEN_BLOCKED", authCap.ErrorCode);
            Assert.False(runnerMock.Invocations.Any(i => i.Contains("screencap", StringComparison.Ordinal)),
                "screencap MUST NOT run when focused activity is blocked.");

            // Normal activity -> valid PNG captured
            currentFocusWindow = "  mCurrentFocus=Window{222 u0 jp.co.lifewonders.housamo/com.unity3d.player.UnityPlayerActivity}";
            var okCap = await provider.CaptureScreenAsync("127.0.0.1:16384", "inspect");
            Assert.True(okCap.Ok, okCap.Message);
            Assert.Equal("image/png", okCap.MimeType);
            Assert.Equal(1, okCap.Width);
            Assert.Equal(1, okCap.Height);
            Assert.Equal(Convert.ToBase64String(SamplePng1x1), okCap.ImageBase64);
        });

        runner.Add("Haa.Engine.Maa: WindowsJobObject creation, process assignment, termination, and cleanup", () =>
        {
            using var job = new WindowsJobObject();
            if (!OperatingSystem.IsWindows())
                return;

            Assert.True(job.IsCreated, "Expected Windows Job Object handle to be created.");

            // Spawn a harmless background child process (`cmd /c ping -n 20 127.0.0.1 >nul`), assign to job, terminate job.
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("ping -n 20 127.0.0.1 >nul");

            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            var assigned = job.TryAssignProcess(proc!);
            Assert.True(assigned, "Expected child process to be assigned to Windows Job Object.");

            var terminated = job.Terminate(1);
            Assert.True(terminated, "Expected TerminateJobObject to succeed.");
            Assert.True(proc!.WaitForExit(3000), "Expected job-assigned child process to exit immediately after TerminateJobObject.");
        });

        runner.Add("Haa.Engine.Maa: budget.v1 serialization, pipeline override injection, and allowPremium guard", () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var preview = previewSvc.Preview(CreateSampleDraft("127.0.0.1:16384"));
            Assert.True(preview.Ok);

            var doc = MaaBudgetPayloadBuilder.CreateDocument("run_test_01", preview.Commitment!);
            var json = MaaBudgetPayloadBuilder.SerializeBudgetV1Json(doc);
            var parsed = JsonNode.Parse(json)!.AsObject();
            Assert.Equal("budget.v1", parsed["schema"]!.GetValue<string>());
            Assert.False(parsed["allow_premium"]!.GetValue<bool>());
            Assert.Equal(60, parsed["max_spent_ap"]!.GetValue<int>());
            Assert.Equal(2, parsed["max_runs"]!.GetValue<int>());
            Assert.Equal(1, parsed["max_mini_potions"]!.GetValue<int>());

            var persistedPath = MaaBudgetPayloadBuilder.PersistBudgetV1File(ws.Root, doc);
            Assert.True(File.Exists(persistedPath));
            Assert.Equal(json, File.ReadAllText(persistedPath));

            var merged = MaaBudgetPayloadBuilder.EnsurePipelineBudgetOverride("{}", preview.Commitment!.Budget);
            Assert.Contains("Global.AutoCombat.Budget", merged);
            Assert.Contains("\"schema\":\"budget.v1\"", merged);
            Assert.Contains("\"allow_premium\":false", merged);

            var threw = false;
            try
            {
                MaaBudgetPayloadBuilder.EnsurePipelineBudgetOverride("{}", new RunBudget(AllowPremium: true));
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
            Assert.True(threw, "Expected allowPremium=true to throw.");
        });

        runner.AddAsync("Haa.Engine.Maa: MaaExecutionBackend structured missing-runtime/ADB/offline errors", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var commitment = previewSvc.Preview(CreateSampleDraft("127.0.0.1:16384")).Commitment!;

            // 1. Missing MaaFramework runtime -> MAA_RUNTIME_NOT_FOUND
            var events = new List<EngineEvent>();
            var missingRuntimeBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(MaaRuntimeDirectory: Path.Combine(ws.Root, "no-such-maa")),
                deviceProvider: new DeviceService(),
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(false, null, null, null, [ws.Root])),
                adbPathResolver: () => @"C:\mock\adb.exe");

            var r1 = await missingRuntimeBackend.ExecuteAsync(
                new ExecutionContextInfo("run_missing_maa", commitment, ws.Root, evt => events.Add(evt)),
                CancellationToken.None);
            Assert.False(r1.Succeeded);
            Assert.Equal("MAA_RUNTIME_NOT_FOUND", r1.ReasonCode);
            Assert.True(events.Any(e => e.ReasonCode == "MAA_RUNTIME_NOT_FOUND"));

            // 2. Missing ADB -> ADB_NOT_FOUND
            var missingAdbBackend = new MaaExecutionBackend(
                deviceProvider: new DeviceService(),
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root])),
                adbPathResolver: () => null);
            var r2 = await missingAdbBackend.ExecuteAsync(
                new ExecutionContextInfo("run_missing_adb", commitment, ws.Root),
                CancellationToken.None);
            Assert.False(r2.Succeeded);
            Assert.Equal("ADB_NOT_FOUND", r2.ReasonCode);

            // 3. Offline device -> DEVICE_OFFLINE
            var offlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: false, "1280x720")]);
            var offlineBackend = new MaaExecutionBackend(
                deviceProvider: offlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root])),
                adbPathResolver: () => @"C:\mock\adb.exe");
            var r3 = await offlineBackend.ExecuteAsync(
                new ExecutionContextInfo("run_offline", commitment, ws.Root),
                CancellationToken.None);
            Assert.False(r3.Succeeded);
            Assert.Equal("DEVICE_OFFLINE", r3.ReasonCode);
        });

        runner.AddAsync("Haa.Engine.Maa: two-stage stop (PostStop -> force tree kill), budget.v1 env, and event forwarding", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var fakeAgentScript = Path.Combine(ws.Root, "agent", "main.py");
            Directory.CreateDirectory(Path.GetDirectoryName(fakeAgentScript)!);
            File.WriteAllText(fakeAgentScript, "# dummy agent\n");
            var fakePython = Path.Combine(ws.Root, "python.exe");
            File.WriteAllText(fakePython, "");

            var onlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: true, "1280x720")]);

            // Stage 1: graceful cancel -> invokes session.PostStop(), records forwarded EngineEvents in ledger
            var gracefulSession = new FakeMaaSession { IgnoreGracefulStop = false };
            var gracefulAgentProc = new FakeAgentProcess();
            var gracefulLauncher = new FakeAgentLauncher(gracefulAgentProc);
            var gracefulBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, PythonExecutable: fakePython, AgentScriptPath: fakeAgentScript),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", "MaaAgentClient.dll", [ws.Root]), gracefulSession),
                agentLauncher: gracefulLauncher,
                adbPathResolver: () => @"C:\mock\adb.exe");

            await using (var runtime = new EngineRuntime(ws.Root, assets, backend: gracefulBackend, deviceProvider: onlineDevices))
            {
                var p = runtime.Coordinator.Preview(CreateSampleDraft("127.0.0.1:16384"));
                var s = await runtime.Coordinator.SubmitAsync(new RunSubmitRequest(p.Commitment!.ContentDigest, "maa-graceful-1"));
                Assert.True(s.Ok);

                await gracefulSession.TaskStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.NotNull(gracefulLauncher.CapturedEnv);
                Assert.True(File.Exists(gracefulLauncher.CapturedEnv!["HAA_BUDGET_V1_PATH"]));

                var cancelRes = await runtime.Coordinator.CancelAsync(new RunCancelRequest(s.IntentId!, Force: false));
                Assert.True(cancelRes.Ok);

                var terminal = await runtime.Coordinator.WaitForTerminalAsync(s.IntentId!, TimeSpan.FromSeconds(5));
                Assert.NotNull(terminal);
                Assert.Equal(RunState.Stopped, terminal!.State);
                Assert.True(gracefulSession.PostStopCount >= 1);
                Assert.Equal(0, gracefulAgentProc.ForceKillCount);

                var events = runtime.Coordinator.ReadEvents(new EventsReadRequest(0, 100, s.IntentId));
                Assert.True(events.Events.Any(e => e.EventType == "maa.budget_injected"));
                Assert.True(events.Events.Any(e => e.EventType == "maa.agent_started"));
                Assert.True(events.Events.Any(e => e.EventType == "maa.task_event"));
            }

            // Stage 2: force stop on stuck session -> invokes PostStop + DisconnectAgent + ForceKillTree
            var stuckSession = new FakeMaaSession { IgnoreGracefulStop = true };
            var stuckAgentProc = new FakeAgentProcess();
            var stuckLauncher = new FakeAgentLauncher(stuckAgentProc);
            var stuckBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, PythonExecutable: fakePython, AgentScriptPath: fakeAgentScript),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", "MaaAgentClient.dll", [ws.Root]), stuckSession),
                agentLauncher: stuckLauncher,
                adbPathResolver: () => @"C:\mock\adb.exe");

            await using (var runtime = new EngineRuntime(ws.Root, assets, backend: stuckBackend, deviceProvider: onlineDevices))
            {
                var p = runtime.Coordinator.Preview(CreateSampleDraft("127.0.0.1:16384"));
                var s = await runtime.Coordinator.SubmitAsync(new RunSubmitRequest(p.Commitment!.ContentDigest, "maa-force-1"));
                Assert.True(s.Ok);

                await stuckSession.TaskStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var cancelForce = await runtime.Coordinator.CancelAsync(new RunCancelRequest(s.IntentId!, Force: true));
                Assert.True(cancelForce.Ok);

                var terminal = await runtime.Coordinator.WaitForTerminalAsync(s.IntentId!, TimeSpan.FromSeconds(5));
                Assert.NotNull(terminal);
                Assert.Equal(RunState.Stopped, terminal!.State);
                Assert.Equal("FORCE_STOPPED", terminal.Receipt!.ReasonCode);
                Assert.True(stuckSession.PostStopCount >= 1);
                Assert.True(stuckSession.DisconnectAgentCount >= 1);
                Assert.True(stuckAgentProc.ForceKillCount >= 1);
            }

            // Verify CLI backend wiring accepts dry-run and maa, rejects unknown
            Assert.Equal("dry-run", CliEngineClient.NormalizeBackendMode(null));
            Assert.Equal("maa", CliEngineClient.NormalizeBackendMode("MAA"));
            await using var maaRuntime = CliEngineClient.CreateRuntime(ws.Root, assets, backendMode: "maa");
            Assert.True(maaRuntime.Devices is AdbDeviceProvider);
        });

        runner.Add("Haa.Engine.Maa: locator resolves interface.json resource bundles, src/agent/main.py, python, and MaaAgentBinary", () =>
        {
            using var ws = new TempWorkspace();
            var assets = Path.Combine(ws.Root, "assets");
            var baseBundle = Path.Combine(assets, "resource", "base");
            var enBundle = Path.Combine(assets, "resource", "resource_en");
            Directory.CreateDirectory(baseBundle);
            Directory.CreateDirectory(enBundle);

            File.WriteAllText(Path.Combine(assets, "interface.json"), """
            {
              "interface_version": 2,
              "resource": [
                { "name": "Official_CN", "path": ["resource/base"] },
                { "name": "Official_EN", "path": ["resource/base", "resource/resource_en"] }
              ]
            }
            """);

            var cnRes = MaaExecutionBackend.ResolveResourceBundles(assets, languageCode: "zh_cn");
            Assert.Null(cnRes.ErrorMessage);
            Assert.Equal("Official_CN", cnRes.ResourceName);
            Assert.Equal(1, cnRes.BundlePaths.Count);
            Assert.Equal(Path.GetFullPath(baseBundle), cnRes.BundlePaths[0]);

            var enRes = MaaExecutionBackend.ResolveResourceBundles(assets, languageCode: "en_us");
            Assert.Null(enRes.ErrorMessage);
            Assert.Equal("Official_EN", enRes.ResourceName);
            Assert.Equal(2, enRes.BundlePaths.Count);
            Assert.Equal(Path.GetFullPath(enBundle), enRes.BundlePaths[1]);

            var missingRes = MaaExecutionBackend.ResolveResourceBundles(assets, resourceName: "NoSuchResource");
            Assert.NotNull(missingRes.ErrorMessage);

            // Agent script auto-discovery under <root>/src/agent/main.py
            var srcAgent = Path.Combine(ws.Root, "src", "agent", "main.py");
            Directory.CreateDirectory(Path.GetDirectoryName(srcAgent)!);
            File.WriteAllText(srcAgent, "# agent\n");
            Assert.Equal(Path.GetFullPath(srcAgent), MaaExecutionBackend.ResolveAgentScriptPath(ws.Root, assets));

            // MaaAgentBinary discovery adjacent to site-packages/maa/bin
            var sitePackages = Path.Combine(ws.Root, "venv", "Lib", "site-packages");
            var maaBin = Path.Combine(sitePackages, "maa", "bin");
            var agentBin = Path.Combine(sitePackages, "MaaAgentBinary");
            Directory.CreateDirectory(maaBin);
            Directory.CreateDirectory(agentBin);
            Assert.Equal(Path.GetFullPath(agentBin), MaaExecutionBackend.ResolveAgentBinaryDirectory(ws.Root, maaBin));
        });

        runner.AddAsync("Haa.Engine.Maa: MaaExecutionBackend explicit missing agent/python/tasker errors and clean teardown", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var commitment = previewSvc.Preview(CreateSampleDraft("127.0.0.1:16384")).Commitment!;
            var onlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: true, "1280x720")]);

            // 1. Explicit missing --agent-script -> AGENT_SCRIPT_NOT_FOUND
            var badAgentBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(
                    AssetsDirectory: assets,
                    AgentScriptPath: Path.Combine(ws.Root, "missing_agent.py")),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root])),
                adbPathResolver: () => @"C:\mock\adb.exe");
            var rAgent = await badAgentBackend.ExecuteAsync(new ExecutionContextInfo("run_bad_agent", commitment, ws.Root), CancellationToken.None);
            Assert.False(rAgent.Succeeded);
            Assert.Equal("AGENT_SCRIPT_NOT_FOUND", rAgent.ReasonCode);

            // 2. Tasker not initialized -> MAA_TASKER_NOT_INITED + session disposed cleanly
            var uninitSession = new FakeMaaSession { IsTaskerInited = false };
            var uninitBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, DisableAgent: true),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), uninitSession),
                adbPathResolver: () => @"C:\mock\adb.exe");
            var rUninit = await uninitBackend.ExecuteAsync(new ExecutionContextInfo("run_uninit", commitment, ws.Root), CancellationToken.None);
            Assert.False(rUninit.Succeeded);
            Assert.Equal("MAA_TASKER_NOT_INITED", rUninit.ReasonCode);
            Assert.Equal(1, uninitSession.DisposeCount);

            // 3. Full happy path with DisableAgent=true completes cleanly and disposes handles
            var okSession = new FakeMaaSession();
            okSession.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
            var events = new List<EngineEvent>();
            var okBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, DisableAgent: true),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), okSession),
                adbPathResolver: () => @"C:\mock\adb.exe");
            var rOk = await okBackend.ExecuteAsync(new ExecutionContextInfo("run_ok", commitment, ws.Root, e => events.Add(e)), CancellationToken.None);
            Assert.True(rOk.Succeeded, rOk.Message);
            Assert.Equal("COMPLETED", rOk.ReasonCode);
            Assert.Equal(1, okSession.ExecutedTasks.Count);
            Assert.Equal(1, okSession.DisposeCount);
            Assert.True(events.Any(e => e.EventType == "maa.teardown"));
        });

        runner.AddAsync("Haa.Engine.Maa: MaaLiveProbeService read-only probe, AUTH_SCREEN_BLOCKED guard, teardown, and AOT JSON roundtrip", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = Path.Combine(ws.Root, "assets");
            var baseBundle = Path.Combine(assets, "resource", "base");
            Directory.CreateDirectory(baseBundle);
            File.WriteAllText(Path.Combine(assets, "interface.json"), """
            { "interface_version": 2, "resource": [ { "name": "Official_CN", "path": ["resource/base"] } ] }
            """);

            var runnerMock = new FakeAdbCommandRunner();
            var focusWindow = "  mCurrentFocus=Window{111 u0 jp.co.lifewonders.housamo/com.unity3d.player.UnityPlayerActivity}";
            runnerMock.OnText = (_, args) =>
            {
                var cmd = string.Join(" ", args);
                if (cmd == "devices -l")
                    return new AdbTextCommandResult(0, "List of devices attached\nemulator-5554 device model:LDPlayer9\n", "", false);
                if (cmd.Contains("dumpsys window displays", StringComparison.Ordinal))
                    return new AdbTextCommandResult(0, focusWindow, "", false);
                return new AdbTextCommandResult(0, "", "", false);
            };

            var session = new FakeMaaSession();
            var factory = new FakeMaaSessionFactory(
                new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", "MaaAgentClient.dll", [ws.Root]),
                session);
            var probeSvc = new MaaLiveProbeService(factory, runnerMock, new FakeAdbEnvironment(@"C:\mock\adb.exe"));

            var res = await probeSvc.ProbeAsync(new MaaLiveProbeOptions(
                WorkspaceRoot: ws.Root,
                MaaRuntimeDirectory: ws.Root,
                AssetsDirectory: assets,
                DeviceId: "emulator-5554",
                ProbeAgentClient: true));

            Assert.True(res.Ok, res.Message);
            Assert.Equal(0, res.InputsSent);
            Assert.Equal(0, session.ExecutedTasks.Count);
            Assert.True(res.ResourceLoaded);
            Assert.Equal("Official_CN", res.ResourceName);
            Assert.True(res.ControllerConnected);
            Assert.Equal("1920x1080", res.ControllerResolution);
            Assert.Equal("fake-uuid-5554", res.DeviceUuid);
            Assert.True(res.TaskerInited);
            Assert.True(res.ScreencapSucceeded);
            Assert.Equal(1280, res.FrameWidth);
            Assert.Equal(720, res.FrameHeight);
            Assert.Equal(3, res.FrameChannels);
            Assert.True(res.AgentClientPrepared);
            Assert.True(res.HandlesDestroyedCleanly);
            Assert.Equal(1, session.DisposeCount);

            // NativeAOT source-generated JSON roundtrip for MaaLiveProbeResult
            var json = JsonSerializer.Serialize(res, MaaProbeJsonContext.Default.MaaLiveProbeResult);
            var roundtrip = JsonSerializer.Deserialize(json, MaaProbeJsonContext.Default.MaaLiveProbeResult);
            Assert.NotNull(roundtrip);
            Assert.Equal(res.DeviceId, roundtrip!.DeviceId);
            Assert.Equal(res.FrameByteCount, roundtrip.FrameByteCount);
            Assert.Equal(0, roundtrip.InputsSent);

            // Auth screen focused -> MUST abort with AUTH_SCREEN_BLOCKED before creating session
            focusWindow = "  mCurrentFocus=Window{999 u0 jp.co.lifewonders.housamo/.AccountTransferAuthActivity}";
            var blockedSession = new FakeMaaSession();
            var blockedProbe = new MaaLiveProbeService(
                new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), blockedSession),
                runnerMock,
                new FakeAdbEnvironment(@"C:\mock\adb.exe"));
            var blockedRes = await blockedProbe.ProbeAsync(new MaaLiveProbeOptions(
                WorkspaceRoot: ws.Root,
                MaaRuntimeDirectory: ws.Root,
                AssetsDirectory: assets));
            Assert.False(blockedRes.Ok);
            Assert.Equal("AUTH_SCREEN_BLOCKED", blockedRes.ErrorCode);
            Assert.Equal(0, blockedRes.InputsSent);
            Assert.False(blockedRes.ScreencapSucceeded);
        });
    }
}
