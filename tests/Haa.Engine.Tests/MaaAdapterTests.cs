using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Cli;
using Haa.Engine.Abstractions;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent;
using Haa.Engine.NativeAgent.Actions;
using Haa.Engine.NativeAgent.Recognizers;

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
        public List<string> LifecycleTrace { get; } = [];
        public string? LastRegisteredSessionKey { get; private set; }
        public string? LastAgentBinaryPath { get; private set; }
        public MaaConnectOptions? LastConnectOptions { get; private set; }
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

        public int RegisterCustomHandlers(MaaCustomHandlerRegistry registry)
            => RegisterCustomHandlers(registry, null);

        public int RegisterCustomHandlers(MaaCustomHandlerRegistry registry, string? sessionKey)
        {
            LastRegisteredSessionKey = sessionKey;
            LifecycleTrace.Add("RegisterCustomHandlers");
            return registry.Count;
        }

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
            => ConnectControllerAsync(adbPath, deviceAddress, displayShortSide, timeout, ct, agentBinaryPath, connectOptions: null);

        public Task<bool> ConnectControllerAsync(
            string adbPath,
            string deviceAddress,
            int displayShortSide,
            TimeSpan timeout,
            CancellationToken ct,
            string? agentBinaryPath,
            MaaConnectOptions? connectOptions)
        {
            LastAgentBinaryPath = agentBinaryPath;
            LastConnectOptions = connectOptions;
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
            LifecycleTrace.Add("PrepareAgentClient");
            LastUseTcpAgent = useTcp;
            LastPreferredAgentId = preferredIdentifier;
            return useTcp ? "127.0.0.1:45678" : (preferredIdentifier ?? "haa-ipc-id");
        }

        public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct)
        {
            LifecycleTrace.Add("ConnectAgentAsync");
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

    private sealed class FakeMaaSessionFactory(MaaRuntimeProbeResult probe, IMaaNativeSession? session = null) : IMaaNativeSessionFactory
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
                Assert.Skip("WindowsJobObject requires Windows.");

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
            WriteMinimalCombatPipeline(assets);
            var uninitSession = new FakeMaaSession { IsTaskerInited = false };
            var uninitBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), uninitSession),
                adbPathResolver: () => @"C:\mock\adb.exe");
            var rUninit = await uninitBackend.ExecuteAsync(new ExecutionContextInfo("run_uninit", commitment, ws.Root), CancellationToken.None);
            Assert.False(rUninit.Succeeded);
            Assert.Equal("MAA_TASKER_NOT_INITED", rUninit.ReasonCode);
            Assert.Equal(1, uninitSession.DisposeCount);

            // 3. Full happy path with AgentMode=disabled completes cleanly and disposes handles
            var okSession = new FakeMaaSession();
            okSession.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
            var events = new List<EngineEvent>();
            var okBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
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

        runner.Add("Haa.Engine.Maa: NativeMaaSessionAdapter ordered teardown, UnmanagedCallersOnly event sink, and two-phase binding", () =>
        {
            var registry = new MaaCustomHandlerRegistry();
            registry.RegisterAction(new StubAction("Act1"));
            registry.RegisterRecognition(new StubRecognizer("Reco1"));

            var trace = new List<string>();
            MaaNativeCustomHandlerBinding? binding = null;
            binding = registry.AttachToResource(
                resourceHandle: (nint)0x1001,
                registerAction: (_, _, _, _) => true,
                unregisterAction: (_, name) =>
                {
                    trace.Add($"UnregisterAction:{name}:pins={binding?.ActivePinCount}");
                    return true;
                },
                registerRecognition: (_, _, _, _) => true,
                unregisterRecognition: (_, name) =>
                {
                    trace.Add($"UnregisterRecognition:{name}:pins={binding?.ActivePinCount}");
                    return true;
                },
                sessionKey: "intent-teardown-1");

            Assert.Equal(2, binding.ActivePinCount);

            NativeMaaSessionAdapter? adapter = null;
            var ops = new NativeMaaSessionAdapter.NativeTeardownOps
            {
                TaskerPostStop = _ => trace.Add($"TaskerPostStop:pins={binding.ActivePinCount}:sinkPin={adapter!.HasAllocatedEventSinkPin}"),
                TaskerRemoveSink = (_, _) => trace.Add($"TaskerRemoveSink:pins={binding.ActivePinCount}:sinkPin={adapter!.HasAllocatedEventSinkPin}"),
                TaskerDestroy = _ => trace.Add($"TaskerDestroy:pins={binding.ActivePinCount}:sinkPin={adapter!.HasAllocatedEventSinkPin}"),
                AgentDisconnect = _ => trace.Add("AgentDisconnect"),
                AgentDestroy = _ => trace.Add("AgentDestroy"),
                ControllerDestroy = _ => trace.Add("ControllerDestroy"),
                ResourceDestroy = _ => trace.Add($"ResourceDestroy:pins={binding.ActivePinCount}")
            };

            adapter = new NativeMaaSessionAdapter(
                resourceHandle: (nint)0x1001,
                taskerHandle: (nint)0x2002,
                controllerHandle: (nint)0x3003,
                agentClientHandle: (nint)0x4004,
                sinkId: 77,
                customHandlerBinding: binding,
                teardownOps: ops);

            Assert.True(NativeMaaSessionAdapter.GetTaskerEventCallbackPointer() != nint.Zero);
            Assert.True(adapter.HasAllocatedEventSinkPin);

            // Dispatch event via static [UnmanagedCallersOnly] pointer and verify exception containment
            var received = new List<MaaNativeEvent>();
            adapter.TaskerEvent += e => received.Add(e);
            adapter.TaskerEvent += _ => throw new InvalidOperationException("Subscriber boom");

            var msgPtr = Marshal.StringToCoTaskMemUTF8("Task.Running");
            var detailPtr = Marshal.StringToCoTaskMemUTF8("{\"node\":\"A\"}");
            try
            {
                NativeMaaSessionAdapter.InvokeTaskerEventForTesting((nint)0x2002, msgPtr, detailPtr, adapter.EventSinkTransArg);
                Assert.Equal(1, received.Count);
                Assert.Equal("Task.Running", received[0].Message);
                Assert.Equal("{\"node\":\"A\"}", received[0].DetailsJson);
            }
            finally
            {
                Marshal.FreeCoTaskMem(msgPtr);
                Marshal.FreeCoTaskMem(detailPtr);
            }

            // Dispose and verify strict teardown order: Tasker -> Agent -> Controller -> Unregister -> Resource -> ReleasePins
            adapter.Dispose();
            // Idempotent second Dispose
            adapter.Dispose();
            binding.Dispose();

            Assert.Equal(0, binding.ActivePinCount);
            Assert.True(binding.IsDisposed);
            Assert.False(adapter.HasAllocatedEventSinkPin);

            var idxAgentDisconnect = trace.FindIndex(s => s == "AgentDisconnect");
            var idxPostStop = trace.FindIndex(s => s.StartsWith("TaskerPostStop:", StringComparison.Ordinal));
            var idxRemoveSink = trace.FindIndex(s => s.StartsWith("TaskerRemoveSink:", StringComparison.Ordinal));
            var idxTaskerDestroy = trace.FindIndex(s => s.StartsWith("TaskerDestroy:", StringComparison.Ordinal));
            var idxAgentDestroy = trace.FindIndex(s => s == "AgentDestroy");
            var idxCtrlDestroy = trace.FindIndex(s => s == "ControllerDestroy");
            var idxUnregAct = trace.FindIndex(s => s.StartsWith("UnregisterAction:Act1", StringComparison.Ordinal));
            var idxResDestroy = trace.FindIndex(s => s.StartsWith("ResourceDestroy:", StringComparison.Ordinal));

            Assert.True(idxAgentDisconnect >= 0 && idxAgentDisconnect < idxTaskerDestroy,
                $"Expected AgentDisconnect before TaskerDestroy, trace: {string.Join(" -> ", trace)}");
            Assert.True(idxPostStop >= 0 && idxRemoveSink > idxPostStop);
            Assert.True(idxTaskerDestroy > idxRemoveSink);
            Assert.True(idxAgentDestroy > idxTaskerDestroy);
            Assert.True(idxCtrlDestroy > idxAgentDestroy);
            Assert.True(idxUnregAct > idxCtrlDestroy);
            Assert.True(idxResDestroy > idxUnregAct);
            // Pins MUST still be alive through TaskerDestroy and ResourceDestroy (freed only after both complete)
            Assert.Contains("pins=2", trace[idxTaskerDestroy]);
            Assert.Contains("sinkPin=True", trace[idxTaskerDestroy]);
            Assert.Contains("pins=2", trace[idxResDestroy]);
        });

        runner.AddAsync("Haa.Engine.Maa: ForceStopAsync performs bounded drain before session.Dispose", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            WriteMinimalCombatPipeline(assets);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var commitment = previewSvc.Preview(CreateSampleDraft("127.0.0.1:16384")).Commitment!;
            var onlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: true, "1280x720")]);

            // 1. Stuck task that ignores cancellation still exits within bounded drain timeout
            var stuckSession = new FakeMaaSession { IgnoreGracefulStop = true };
            var backend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), stuckSession),
                adbPathResolver: () => @"C:\mock\adb.exe",
                forceStopDrainTimeout: TimeSpan.FromMilliseconds(200));

            var execTask = backend.ExecuteAsync(new ExecutionContextInfo("intent-drain-1", commitment, ws.Root), CancellationToken.None);
            await stuckSession.TaskStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var sw = Stopwatch.StartNew();
            await backend.ForceStopAsync("intent-drain-1");
            var res = await execTask.WaitAsync(TimeSpan.FromSeconds(5));
            sw.Stop();

            Assert.False(res.Succeeded);
            Assert.True(res.Stopped);
            Assert.Equal("FORCE_STOPPED", res.ReasonCode);
            Assert.Equal(1, stuckSession.DisposeCount);
            Assert.True(sw.ElapsedMilliseconds >= 150, $"Expected bounded drain wait >=150ms, got {sw.ElapsedMilliseconds}ms");
            Assert.True(sw.ElapsedMilliseconds < 2500, $"Expected bounded drain wait <2500ms, got {sw.ElapsedMilliseconds}ms");
        });

        runner.Add("Haa.Engine.Maa: Wave 2-4 stop-aware SleepMs, 1/3/4-channel pixel packing, and context sub-interfaces", () =>
        {
            // 1. Stop-aware SleepWithStopCheck exits early when stopping flips to true
            var stopping = false;
            _ = Task.Run(async () =>
            {
                await Task.Delay(50);
                Volatile.Write(ref stopping, true);
            });
            var sw = Stopwatch.StartNew();
            NativeMaaActionContext.SleepWithStopCheck(3000, () => Volatile.Read(ref stopping), pollIntervalMs: 15);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 500, $"Expected early stop exit <500ms, got {sw.ElapsedMilliseconds}ms");

            // 2. OpenCV mat type mapping for 1/3/4 channels and rejection of unsupported counts
            Assert.True(NativeMaaActionContext.TryGetOpenCvMatType(1, out var t1) && t1 == NativeMaaActionContext.Cv8UC1);
            Assert.True(NativeMaaActionContext.TryGetOpenCvMatType(3, out var t3) && t3 == NativeMaaActionContext.Cv8UC3);
            Assert.True(NativeMaaActionContext.TryGetOpenCvMatType(4, out var t4) && t4 == NativeMaaActionContext.Cv8UC4);
            Assert.False(NativeMaaActionContext.TryGetOpenCvMatType(0, out _));
            Assert.False(NativeMaaActionContext.TryGetOpenCvMatType(2, out _));
            Assert.False(NativeMaaActionContext.TryGetOpenCvMatType(5, out _));

            // 3. Contiguous pixel packing for padded 1-ch, 3-ch, and 4-ch frames
            foreach (var ch in new[] { 1, 3, 4 })
            {
                const int w = 2;
                const int h = 2;
                var rowBytes = w * ch;
                var stride = rowBytes + 3; // padded
                var raw = new byte[stride * h];
                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < rowBytes; x++)
                        raw[y * stride + x] = (byte)(y * 10 + x + 1);
                }
                var frame = new MaaBgrFrame(raw, w, h, ch, stride);
                var packed = NativeMaaActionContext.PackContiguousPixels(frame);
                Assert.Equal(rowBytes * h, packed.Length);
                Assert.Equal((byte)1, packed[0]);
                Assert.Equal((byte)11, packed[rowBytes]);
            }

            // 4. BGR24 normalization for 1-ch grayscale, 3-ch BGR, 4-ch BGRA, and Shell -1 infinite-wait sentinel
            var gray = new MaaBgrFrame([10, 20, 99, 30, 40, 88], width: 2, height: 2, channels: 1, stride: 3);
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24(gray, out var grayBgr));
            Assert.Equal(2 * 2 * 3, grayBgr.Length);
            Assert.Equal((byte)10, grayBgr[0]);
            Assert.Equal((byte)10, grayBgr[1]);
            Assert.Equal((byte)10, grayBgr[2]);
            Assert.Equal((byte)40, grayBgr[9]);
            Assert.Equal((byte)40, grayBgr[10]);
            Assert.Equal((byte)40, grayBgr[11]);

            var bgra = new MaaBgrFrame([1, 2, 3, 255, 4, 5, 6, 128], width: 2, height: 1, channels: 4, stride: 8);
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24(bgra, out var bgraBgr));
            Assert.Equal(2 * 1 * 3, bgraBgr.Length);
            Assert.Equal((byte)1, bgraBgr[0]);
            Assert.Equal((byte)2, bgraBgr[1]);
            Assert.Equal((byte)3, bgraBgr[2]);
            Assert.Equal((byte)4, bgraBgr[3]);
            Assert.Equal((byte)5, bgraBgr[4]);
            Assert.Equal((byte)6, bgraBgr[5]);

            var invalid2Ch = new MaaBgrFrame(new byte[8], width: 2, height: 2, channels: 2);
            Assert.False(NativeMaaActionContext.TryNormalizeToBgr24(invalid2Ch, out _));

            Assert.Equal(-1L, NativeMaaControllerContext.NormalizeShellTimeoutMs(-1));
            Assert.Equal(0L, NativeMaaControllerContext.NormalizeShellTimeoutMs(0));
            Assert.Equal(0L, NativeMaaControllerContext.NormalizeShellTimeoutMs(-50));
            Assert.Equal(20000L, NativeMaaControllerContext.NormalizeShellTimeoutMs(20000));

            // 5. IMaaActionContext default interface implementations forward Click/Touch to Controller
            IMaaActionContext fakeCtx = new MinimalWave1ActionContext();
            Assert.True(fakeCtx.Controller.Click(10, 20));
            Assert.True(fakeCtx.Controller.TouchDown(0, 10, 20));
            Assert.True(fakeCtx.Controller.TouchMove(0, 30, 40));
            Assert.True(fakeCtx.Controller.TouchUp(0));
            Assert.Equal(0, fakeCtx.Resource.GetNodeList().Count);
            Assert.Null(fakeCtx.Clone());
        });

        runner.AddAsync("Haa.Engine.Maa: zero-Python cutover, MISSING_NATIVE_HANDLERS, post-agent registration, and NativeAgentCatalog", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = Path.Combine(ws.Root, "assets");
            var baseBundle = Path.Combine(assets, "resource", "base");
            var pipelineDir = Path.Combine(baseBundle, "pipeline");
            Directory.CreateDirectory(pipelineDir);
            Directory.CreateDirectory(Path.Combine(assets, "data"));

            File.WriteAllText(Path.Combine(assets, "interface.json"), """
            {
              "interface_version": 2,
              "resource": [{ "name": "Official_CN", "path": ["resource/base"] }],
              "task": [
                { "name": "NativeOnly", "entry": "Flow.Start", "option": [] },
                { "name": "MixedFlow", "entry": "Flow.Mixed", "option": [] }
              ],
              "option": {}
            }
            """);
            File.WriteAllText(Path.Combine(assets, "data", "task_capabilities.json"), """{"schemaVersion":1,"tasks":{}}""");
            File.WriteAllText(Path.Combine(pipelineDir, "flow.json"), """
            {
              "Flow.Start": {
                "action": "Custom",
                "custom_action": "Counter",
                "next": ["[JumpBack]Flow.Step2"],
                "interrupt": ["Flow.Interrupt"],
                "on_error": ["Flow.Err"]
              },
              "Flow.Step2": {
                "recognition": { "type": "Custom", "param": { "custom_recognition": "MyReco" } },
                "next": ["Flow.Start"]
              },
              "Flow.Interrupt": {
                "action": { "type": "Custom", "param": { "custom_action": "InfoShareAction" } }
              },
              "Flow.Err": {
                "action": "DoNothing"
              },
              "Flow.Mixed": {
                "action": "Custom",
                "custom_action": "LegacyPythonAction",
                "next": ["Flow.Start"]
              }
            }
            """);

            // Create agent/main.py WITHOUT any Python executable to prove zero-Python cutover skips Python discovery
            var agentScript = Path.Combine(ws.Root, "agent", "main.py");
            Directory.CreateDirectory(Path.GetDirectoryName(agentScript)!);
            File.WriteAllText(agentScript, "# agent\n");

            // Build multi-module NativeAgentCatalog (Wave 1 + custom Wave 2 recognizer module)
            var catalog = new NativeAgentCatalog([new Wave1NativeHandlerModule(), new StubWave2Module()]);
            var (waveMode, waveSelected) = catalog.ParseNativeHandlersMode("wave1,wave2");
            Assert.True(waveSelected.Contains("Counter"));
            Assert.True(waveSelected.Contains("MyReco"));

            var fullRegistry = catalog.CreateRegistry(ws.Root, "auto");
            Assert.True(fullRegistry.TryGetAction("Counter", out _));
            Assert.True(fullRegistry.TryGetRecognition("MyReco", out _));

            var diag = catalog.BuildDiagnosticCheck(fullRegistry, "auto", ws.Root);
            Assert.Equal("ok", diag.Status);
            Assert.Contains("recognizers=1", diag.Message);
            Assert.Contains("modules=wave1,wave2", diag.Message);
            Assert.Contains("recognizers=MyReco", diag.Detail ?? "");

            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var nativeCommit = previewSvc.Preview(new RunDraft(
                Tasks: [new TaskDraft("Flow.Start")],
                Budget: new RunBudget(MaxSpentAp: 0, MaxRuns: 1, AllowPremium: false),
                DeviceId: "127.0.0.1:16384")).Commitment!;
            var mixedCommit = previewSvc.Preview(new RunDraft(
                Tasks: [new TaskDraft("Flow.Mixed")],
                Budget: new RunBudget(MaxSpentAp: 0, MaxRuns: 1, AllowPremium: false),
                DeviceId: "127.0.0.1:16384")).Commitment!;

            // 1. Auto mode with complete native coverage skips Python completely even though agent/main.py exists
            var onlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: true, "1280x720")]);
            var nativeSession = new FakeMaaSession();
            nativeSession.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
            var launcher = new FakeAgentLauncher(new FakeAgentProcess());
            var events = new List<EngineEvent>();
            var nativeBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(
                    AssetsDirectory: assets,
                    AgentScriptPath: agentScript,
                    PythonExecutable: Path.Combine(ws.Root, "nonexistent_python.exe"),
                    AgentMode: "auto"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), nativeSession),
                agentLauncher: launcher,
                adbPathResolver: () => @"C:\mock\adb.exe",
                customHandlers: fullRegistry);

            var rNative = await nativeBackend.ExecuteAsync(new ExecutionContextInfo("intent-zero-py", nativeCommit, ws.Root, e => events.Add(e)), CancellationToken.None);
            Assert.True(rNative.Succeeded, rNative.Message);
            Assert.Null(launcher.CapturedEnv);
            Assert.True(events.Any(e => e.ReasonCode == "ZERO_PYTHON_CUTOVER"));
            Assert.Equal("intent-zero-py", nativeSession.LastRegisteredSessionKey);

            // 2. Disabled (--no-agent) mode fails preflight with MISSING_NATIVE_HANDLERS when LegacyPythonAction is absent
            var disabledBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), new FakeMaaSession()),
                adbPathResolver: () => @"C:\mock\adb.exe",
                customHandlers: fullRegistry);
            var rMissing = await disabledBackend.ExecuteAsync(new ExecutionContextInfo("intent-missing", mixedCommit, ws.Root), CancellationToken.None);
            Assert.False(rMissing.Succeeded);
            Assert.Equal("MISSING_NATIVE_HANDLERS", rMissing.ReasonCode);
            Assert.Contains("LegacyPythonAction", rMissing.Message);

            // 2b. Auto mode fails closed with MISSING_NATIVE_HANDLERS when MissingHandlers > 0 and no agent/main.py exists
            using var noAgentWs = new TempWorkspace();
            var noAgentAssets = Path.Combine(noAgentWs.Root, "assets");
            var noAgentPipelineDir = Path.Combine(noAgentAssets, "resource", "base", "pipeline");
            Directory.CreateDirectory(noAgentPipelineDir);
            Directory.CreateDirectory(Path.Combine(noAgentAssets, "data"));
            File.Copy(Path.Combine(assets, "interface.json"), Path.Combine(noAgentAssets, "interface.json"));
            File.Copy(Path.Combine(assets, "data", "task_capabilities.json"), Path.Combine(noAgentAssets, "data", "task_capabilities.json"));
            File.Copy(Path.Combine(pipelineDir, "flow.json"), Path.Combine(noAgentPipelineDir, "flow.json"));
            var autoMissingBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: noAgentAssets, AgentMode: "auto"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, noAgentWs.Root, "MaaFramework.dll", null, [noAgentWs.Root]), new FakeMaaSession()),
                adbPathResolver: () => @"C:\mock\adb.exe",
                customHandlers: fullRegistry);
            var rAutoMissing = await autoMissingBackend.ExecuteAsync(new ExecutionContextInfo("intent-auto-missing", mixedCommit, noAgentWs.Root), CancellationToken.None);
            Assert.False(rAutoMissing.Succeeded);
            Assert.Equal("MISSING_NATIVE_HANDLERS", rAutoMissing.ReasonCode);
            Assert.Contains("LegacyPythonAction", rAutoMissing.Message);

            // 3. Coexistence mode: RegisterCustomHandlers executes AFTER ConnectAgentAsync
            var fakePy = Path.Combine(ws.Root, "python.exe");
            File.WriteAllText(fakePy, "");
            var coexSession = new FakeMaaSession();
            coexSession.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
            var coexLauncher = new FakeAgentLauncher(new FakeAgentProcess());
            var coexBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(
                    AssetsDirectory: assets,
                    AgentScriptPath: agentScript,
                    PythonExecutable: fakePy,
                    AgentMode: "auto"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), coexSession),
                agentLauncher: coexLauncher,
                adbPathResolver: () => @"C:\mock\adb.exe",
                customHandlers: fullRegistry);
            var rCoex = await coexBackend.ExecuteAsync(new ExecutionContextInfo("intent-coex-1", mixedCommit, ws.Root), CancellationToken.None);
            Assert.True(rCoex.Succeeded, rCoex.Message);
            var idxPrep = coexSession.LifecycleTrace.IndexOf("PrepareAgentClient");
            var idxConn = coexSession.LifecycleTrace.IndexOf("ConnectAgentAsync");
            var idxReg = coexSession.LifecycleTrace.IndexOf("RegisterCustomHandlers");
            Assert.True(idxPrep >= 0 && idxConn > idxPrep && idxReg > idxConn,
                $"Expected PrepareAgentClient -> ConnectAgentAsync -> RegisterCustomHandlers, got: {string.Join(" -> ", coexSession.LifecycleTrace)}");
            Assert.True(coexLauncher.CapturedEnv is not null && coexLauncher.CapturedEnv.ContainsKey("HAA_AGENT_SKIP_HANDLERS"));
            Assert.True(coexLauncher.CapturedEnv!.ContainsKey("HAA_SESSION_STATE_PATH"));

            // 4. Verify MaaPipelineHandlerAnalyzer resolves [Anchor] edges (matching real reward.json pattern)
            using var anchorWs = new TempWorkspace();
            var anchorPipelineDir = Path.Combine(anchorWs.Root, "bundle", "pipeline");
            Directory.CreateDirectory(anchorPipelineDir);
            File.WriteAllText(Path.Combine(anchorPipelineDir, "reward.json"), """
            {
              "Reward.Entry": {
                "next": ["Reward.SelectEvent"]
              },
              "Reward.SelectEvent": {
                "next": ["Reward.EventSelected"]
              },
              "Reward.EventSelected": {
                "anchor": { "Reward.AfterMissionClaim": "Reward.SelectWeekly" },
                "next": ["Reward.Get"]
              },
              "Reward.SelectWeekly": {
                "next": ["Reward.WeeklySelected"]
              },
              "Reward.WeeklySelected": {
                "anchor": { "Reward.AfterMissionClaim": "Reward.Back" },
                "next": ["Reward.Get"]
              },
              "Reward.Get": {
                "next": ["Reward.Get1", "[Anchor]Reward.AfterMissionClaim"]
              },
              "Reward.Get1": {
                "next": ["Reward.Get1", "[Anchor]Reward.AfterMissionClaim"]
              },
              "Reward.Back": {
                "action": { "type": "Custom", "param": { "custom_action": "Counter" } }
              },
              "Reward.Unresolved": {
                "next": ["[Anchor]Reward.MissingAnchor"]
              }
            }
            """);

            var anchorReport = MaaPipelineHandlerAnalyzer.Analyze(
                [Path.Combine(anchorWs.Root, "bundle")],
                [new CompiledTaskCommitment("Reward.Entry", null, "Reward", new Dictionary<string, string>(), "{}")],
                fullRegistry);
            Assert.False(anchorReport.HasUncertainCoverage, string.Join("; ", anchorReport.Diagnostics));
            Assert.True(anchorReport.IsComplete, string.Join("; ", anchorReport.Diagnostics));
            Assert.True(anchorReport.RequiredActions.Contains("Counter"),
                "Anchor expansion must reach Reward.Back and discover its custom action.");

            var missingAnchorReport = MaaPipelineHandlerAnalyzer.Analyze(
                [Path.Combine(anchorWs.Root, "bundle")],
                [new CompiledTaskCommitment("Reward.Unresolved", null, "RewardBad", new Dictionary<string, string>(), "{}")],
                fullRegistry);
            Assert.True(missingAnchorReport.HasUncertainCoverage,
                "Unresolved [Anchor] edge must remain fail-closed uncertain.");

            // When HAA_LEGACY_REPO_DIR is configured, also verify against real reward.json in assets/resource/base
            var legacyRepoDir = (Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR") ?? "").Trim();
            if (!string.IsNullOrEmpty(legacyRepoDir))
            {
                var realBaseBundle = Path.Combine(legacyRepoDir, "assets", "resource", "base");
                if (Directory.Exists(Path.Combine(realBaseBundle, "pipeline")))
                {
                    var realRewardReport = MaaPipelineHandlerAnalyzer.Analyze(
                        [realBaseBundle],
                        [new CompiledTaskCommitment("Reward.Entry", null, "Reward", new Dictionary<string, string>(), "{}")],
                        fullRegistry);
                    Assert.False(realRewardReport.HasUncertainCoverage,
                        $"Real reward.json Reward.Entry had uncertain coverage: {string.Join("; ", realRewardReport.Diagnostics)}");
                }
            }

            // 5. Verify `haa --help` documents --no-agent and --agent-mode
            var prevOut = Console.Out;
            try
            {
                using var sw = new StringWriter();
                Console.SetOut(sw);
                var code = await Haa.Cli.Program.Main(["--help"]);
                Assert.Equal(0, code);
                var helpText = sw.ToString();
                Assert.Contains("--no-agent", helpText);
                Assert.Contains("--agent-mode", helpText);
            }
            finally
            {
                Console.SetOut(prevOut);
            }
        });

        runner.AddAsync("Haa.Engine.Maa: run-scoped HAA_SESSION_STATE_PATH cross-process Python sync, isolation, and teardown cleanup", async () =>
        {
            using var ws = new TempWorkspace();
            var sessionStore = new NativeSessionStore();
            var run1Key = "intent-session-run-1";
            var run1Path = MaaExecutionBackend.BuildSessionStateFilePath(ws.Root, run1Key);
            sessionStore.BeginRun(run1Key, run1Path);
            Assert.True(File.Exists(run1Path));

            var infoAction = new InfoShareAction(sessionStore);
            var counterAction = new CounterAction(sessionStore);
            var ctx1 = new MinimalWave1ActionContext { SessionKey = run1Key };

            // Native InfoShareAction writes combat flags + consume_ap goal -> persisted atomically to run1Path
            Assert.True(infoAction.Run(ctx1, new MaaActionParam(
                1, "InfoNode", InfoShareAction.HandlerName,
                """{"combat_set":true,"current_lang":"en_us","challenge_goal_mode":"consume_ap","challenge_goal_value":40}""",
                0, default)));

            // Cross-process Python reader/writer via HAA_SESSION_STATE_PATH
            var pyExe = MaaExecutionBackend.ResolvePythonExecutable(ws.Root);
            if (!string.IsNullOrWhiteSpace(pyExe))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = pyExe,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.Environment["HAA_SESSION_STATE_PATH"] = run1Path;
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("""
import json, os, tempfile
p = os.environ["HAA_SESSION_STATE_PATH"]
with open(p, "r", encoding="utf-8") as f:
    data = json.load(f)
assert data["combat_set"] is True, data
assert data["current_lang"] == "en_us", data
data["consumed_ap"] = 40
data["completed_runs"] = 2
data["stage_ap_cost"] = 20
tmp = p + ".py.tmp"
with open(tmp, "w", encoding="utf-8") as f:
    json.dump(data, f)
os.replace(tmp, p)
""");
                using var proc = Process.Start(psi)!;
                var stderr = await proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();
                Assert.Equal(0, proc.ExitCode, $"Python session sync failed: {stderr}");
            }
            else
            {
                // Fallback if python is unavailable: simulate external atomic file update
                var obj = JsonNode.Parse(File.ReadAllText(run1Path, Encoding.UTF8))!.AsObject();
                Assert.True(obj["combat_set"]!.GetValue<bool>());
                obj["consumed_ap"] = 40;
                obj["completed_runs"] = 2;
                obj["stage_ap_cost"] = 20;
                File.WriteAllText(run1Path, obj.ToJsonString());
            }

            // CounterAction reads updated AP spend from shared session file and stops at consume_ap limit (40 >= 40)
            var shouldContinue = counterAction.Run(ctx1, new MaaActionParam(
                2, "CountNode", CounterAction.HandlerName,
                """{"challenge_goal_mode":"consume_ap","challenge_goal_value":40}""",
                0, default));
            Assert.False(shouldContinue);

            // Teardown clears in-memory session and removes ephemeral file
            sessionStore.EndRun(run1Key);
            Assert.Equal(0, sessionStore.ActiveSessionCount);
            Assert.False(File.Exists(run1Path));

            // Sequential run receives clean isolated state
            var run2Key = "intent-session-run-2";
            var run2Path = MaaExecutionBackend.BuildSessionStateFilePath(ws.Root, run2Key);
            sessionStore.BeginRun(run2Key, run2Path);
            var s2 = sessionStore.GetOrCreate(run2Key);
            Assert.False(s2.CombatSet);
            Assert.Equal(0, s2.ConsumedAp);
            sessionStore.EndRun(run2Key);
            Assert.False(File.Exists(run2Path));

            // Verify MaaExecutionBackend cleans up sessionStore and session file on both success and failure
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            WriteMinimalCombatPipeline(assets);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var commitment = previewSvc.Preview(CreateSampleDraft("127.0.0.1:16384")).Commitment!;
            var onlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: true, "1280x720")]);

            var okSession = new FakeMaaSession();
            okSession.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
            var backend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), okSession),
                adbPathResolver: () => @"C:\mock\adb.exe",
                sessionLifecycle: sessionStore);

            var rOk = await backend.ExecuteAsync(new ExecutionContextInfo("intent-clean-ok", commitment, ws.Root), CancellationToken.None);
            Assert.True(rOk.Succeeded, rOk.Message);
            Assert.Equal(0, sessionStore.ActiveSessionCount);
            Assert.False(File.Exists(MaaExecutionBackend.BuildSessionStateFilePath(ws.Root, "intent-clean-ok")));

            var failSession = new FakeMaaSession { FailResourceLoad = true };
            var failBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), failSession),
                adbPathResolver: () => @"C:\mock\adb.exe",
                sessionLifecycle: sessionStore);
            var rFail = await failBackend.ExecuteAsync(new ExecutionContextInfo("intent-clean-fail", commitment, ws.Root), CancellationToken.None);
            Assert.False(rFail.Succeeded);
            Assert.Equal(0, sessionStore.ActiveSessionCount);
            Assert.False(File.Exists(MaaExecutionBackend.BuildSessionStateFilePath(ws.Root, "intent-clean-fail")));
        });

        runner.AddAsync("Haa.Engine.Maa: Wave 3 run-scoped BudgetV1Document lifecycle, isolation, allow_premium guard, and backend handoff", async () =>
        {
            using var ws = new TempWorkspace();
            var sessionStore = new NativeSessionStore();
            var run1Path = MaaExecutionBackend.BuildSessionStateFilePath(ws.Root, "budget-run-1");
            var run2Path = MaaExecutionBackend.BuildSessionStateFilePath(ws.Root, "budget-run-2");

            var budget1 = new BudgetV1Document("budget.v1", "budget-run-1", "digest-1", false, 60, 2, 1, 0, 0, true, false, DateTimeOffset.UtcNow);
            var budget2 = new BudgetV1Document("budget.v1", "budget-run-2", "digest-2", false, 120, 4, 2, 1, 0, true, false, DateTimeOffset.UtcNow);

            var budget1Path = Path.Combine(ws.Root, "b1.json");
            var budget2Path = Path.Combine(ws.Root, "b2.json");

            sessionStore.BeginRun("budget-run-1", run1Path, budget1, budget1Path);
            sessionStore.BeginRun("budget-run-2", run2Path, budget2, budget2Path);

            Assert.Equal(60, sessionStore.GetBudget("budget-run-1")!.MaxSpentAp);
            Assert.Equal(Path.GetFullPath(budget1Path), sessionStore.GetBudgetFilePath("budget-run-1"));
            Assert.Equal(120, sessionStore.GetBudget("budget-run-2")!.MaxSpentAp);
            Assert.Equal(Path.GetFullPath(budget2Path), sessionStore.GetBudgetFilePath("budget-run-2"));

            // Reject allow_premium=true
            var premiumBudget = budget1 with { AllowPremium = true };
            var threwPremium = false;
            try
            {
                sessionStore.BeginRun("budget-premium", MaaExecutionBackend.BuildSessionStateFilePath(ws.Root, "budget-premium"), premiumBudget);
            }
            catch (InvalidOperationException)
            {
                threwPremium = true;
            }
            Assert.True(threwPremium, "Expected AllowPremium=true budget to be rejected.");

            // EndRun clears only the finished session's budget
            sessionStore.EndRun("budget-run-1");
            Assert.False(sessionStore.TryGetBudget("budget-run-1", out _));
            Assert.Equal((string?)null, sessionStore.GetBudgetFilePath("budget-run-1"));
            Assert.True(sessionStore.TryGetBudget("budget-run-2", out var stillPresent) && stillPresent!.MaxSpentAp == 120);
            sessionStore.EndRun("budget-run-2");

            // Verify MaaExecutionBackend hands BudgetV1Document + budgetFilePath into sessionLifecycle.BeginRun
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            WriteMinimalCombatPipeline(assets);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var commitment = previewSvc.Preview(CreateSampleDraft("127.0.0.1:16384")).Commitment!;
            var onlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: true, "1280x720")]);

            var captureLifecycle = new CapturingSessionLifecycle(sessionStore);
            var okSession = new FakeMaaSession();
            okSession.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
            var backend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), okSession),
                adbPathResolver: () => @"C:\mock\adb.exe",
                sessionLifecycle: captureLifecycle);

            var res = await backend.ExecuteAsync(new ExecutionContextInfo("intent-budget-handoff", commitment, ws.Root), CancellationToken.None);
            Assert.True(res.Succeeded, res.Message);
            Assert.NotNull(captureLifecycle.LastBudget);
            Assert.Equal(60, captureLifecycle.LastBudget!.MaxSpentAp);
            Assert.Equal(2, captureLifecycle.LastBudget.MaxRuns);
            Assert.False(captureLifecycle.LastBudget.AllowPremium);
            Assert.Equal((string?)null, captureLifecycle.LastBudgetFilePath);
            Assert.Equal((string?)null, captureLifecycle.LastSessionStateFilePath);
            Assert.False(sessionStore.TryGetBudget("intent-budget-handoff", out _));
        });

        runner.Add("Haa.Engine.Maa: MaaPipelineHandlerAnalyzer expands declared dynamic handler dependencies and marks unresolvable targets", () =>
        {
            using var ws = new TempWorkspace();
            var bundle = Path.Combine(ws.Root, "bundle");
            var pipeDir = Path.Combine(bundle, "pipeline");
            Directory.CreateDirectory(pipeDir);

            File.WriteAllText(Path.Combine(pipeDir, "dynamic.json"), """
            {
              "Entry.Avatar": {
                "recognition": { "type": "Custom", "param": { "custom_recognition": "GroupAvatarInfo" } },
                "action": { "type": "DoNothing" }
              },
              "Entry.Dungeon": {
                "recognition": { "type": "DirectHit" },
                "action": { "type": "Custom", "param": { "custom_action": "DungeonFail" } }
              },
              "Entry.Team": {
                "recognition": { "type": "DirectHit" },
                "action": { "type": "Custom", "param": { "custom_action": "TeamSelect" } }
              },
              "Global.GoBackToHomePage": {
                "recognition": { "type": "DirectHit" },
                "action": { "type": "Custom", "param": { "custom_action": "GoBack" } }
              },
              "Global.TeamSelectClose": {
                "recognition": { "type": "Custom", "param": { "custom_recognition": "CloseModalReco" } },
                "action": { "type": "DoNothing" }
              }
            }
            """);

            static CompiledTaskCommitment TaskFor(string entry) => new(entry, null, entry, new Dictionary<string, string>(), "{}");

            // 1. GroupAvatarInfo declares DirectRecognitionHandlers: ["TraverseMatch"]
            var regMissingTraverse = new MaaCustomHandlerRegistry();
            regMissingTraverse.RegisterRecognition(
                new StubRecognizer("GroupAvatarInfo"),
                Wave2BRecognizerModule.GroupAvatarInfoDependencies);
            var covAvatarMissing = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.Avatar")], regMissingTraverse);
            Assert.False(covAvatarMissing.IsComplete);
            Assert.True(covAvatarMissing.MissingRecognizers.Contains("TraverseMatch"));

            regMissingTraverse.RegisterRecognition(new StubRecognizer("TraverseMatch"));
            var covAvatarOk = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.Avatar")], regMissingTraverse);
            Assert.True(covAvatarOk.IsComplete);
            Assert.False(covAvatarOk.HasUncertainCoverage);

            // 2. DungeonFail dynamically runs Global.GoBackToHomePage -> requires GoBack
            var regDungeon = new MaaCustomHandlerRegistry();
            regDungeon.RegisterAction(new DungeonFailAction());
            var covDungeonMissing = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.Dungeon")], regDungeon);
            Assert.False(covDungeonMissing.IsComplete);
            Assert.True(covDungeonMissing.MissingActions.Contains("GoBack"));

            regDungeon.RegisterAction(new StubAction("GoBack"));
            var covDungeonOk = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.Dungeon")], regDungeon);
            Assert.True(covDungeonOk.IsComplete);

            // 3. TeamSelect dynamically runs Global.GoBackToHomePage and Global.TeamSelectClose
            var regTeam = new MaaCustomHandlerRegistry();
            regTeam.RegisterAction(new TeamSelectAction());
            var covTeamMissing = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.Team")], regTeam);
            Assert.False(covTeamMissing.IsComplete);
            Assert.True(covTeamMissing.MissingActions.Contains("GoBack"));
            Assert.True(covTeamMissing.MissingRecognizers.Contains("CloseModalReco"));

            regTeam.RegisterAction(new StubAction("GoBack"));
            regTeam.RegisterRecognition(new StubRecognizer("CloseModalReco"));
            var covTeamOk = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.Team")], regTeam);
            Assert.True(covTeamOk.IsComplete);

            // 4. Unresolvable dynamic target sets HasUncertainCoverage=true
            var regUnresolvable = new MaaCustomHandlerRegistry();
            regUnresolvable.RegisterAction(
                new StubAction("DynamicMystery"),
                new MaaHandlerDependencyMetadata(HasUnresolvableDynamicTargets: true));
            File.WriteAllText(Path.Combine(pipeDir, "mystery.json"), """
            {
              "Entry.Mystery": {
                "recognition": { "type": "DirectHit" },
                "action": { "type": "Custom", "param": { "custom_action": "DynamicMystery" } }
              }
            }
            """);
            var covMystery = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.Mystery")], regUnresolvable);
            Assert.True(covMystery.HasUncertainCoverage);
        });

        runner.AddAsync("Haa.Engine.Maa: MaaExecutionBackend fails closed with UNCERTAIN_PIPELINE_COVERAGE under disabled and script-less auto", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var commitment = previewSvc.Preview(CreateSampleDraft("127.0.0.1:16384")).Commitment!;
            var onlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: true, "1280x720")]);

            // Missing pipeline JSON -> HasUncertainCoverage=true -> fails closed under --agent-mode disabled
            var disabledSession = new FakeMaaSession();
            var disabledBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), disabledSession),
                adbPathResolver: () => @"C:\mock\adb.exe");
            var rDisabled = await disabledBackend.ExecuteAsync(new ExecutionContextInfo("intent-uncertain-disabled", commitment, ws.Root), CancellationToken.None);
            Assert.False(rDisabled.Succeeded);
            Assert.Equal("UNCERTAIN_PIPELINE_COVERAGE", rDisabled.ReasonCode);

            // Script-less --agent-mode auto (no src/agent/main.py) also fails closed with UNCERTAIN_PIPELINE_COVERAGE
            var autoSession = new FakeMaaSession();
            var autoBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "auto"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), autoSession),
                adbPathResolver: () => @"C:\mock\adb.exe");
            var rAuto = await autoBackend.ExecuteAsync(new ExecutionContextInfo("intent-uncertain-auto", commitment, ws.Root), CancellationToken.None);
            Assert.False(rAuto.Succeeded);
            Assert.Equal("UNCERTAIN_PIPELINE_COVERAGE", rAuto.ReasonCode);
        });

        runner.AddAsync("Haa.Engine.Maa: NativeSessionStore cross-process lock, transactional updates, fail-closed JSON validation, and EndRun cleanup", async () =>
        {
            using var ws = new TempWorkspace();
            var sessionPath = MaaExecutionBackend.BuildSessionStateFilePath(ws.Root, "sync-test");
            var storeA = new NativeSessionStore();
            var storeB = new NativeSessionStore();
            storeA.BeginRun("sync-test", sessionPath);
            storeB.BeginRun("sync-test", sessionPath);

            // 1. Concurrent transactional updates across two store instances preserve every increment
            var tasks = new List<Task>();
            for (var t = 0; t < 4; t++)
            {
                var store = (t % 2 == 0) ? storeA : storeB;
                tasks.Add(Task.Run(() =>
                {
                    for (var i = 0; i < 15; i++)
                        store.Update("sync-test", s => s.CompletedRuns++);
                }));
            }
            await Task.WhenAll(tasks);
            Assert.Equal(60, storeA.Read("sync-test", s => s.CompletedRuns));
            Assert.Equal(60, storeB.Read("sync-test", s => s.CompletedRuns));

            // 2. External cross-process lock file blocks Update until released
            var lockPath = sessionPath + ".lock";
            var lockAcquired = new ManualResetEventSlim(false);
            var releaseLock = new ManualResetEventSlim(false);
            var holderTask = Task.Run(() =>
            {
                using var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                lockAcquired.Set();
                releaseLock.Wait(TimeSpan.FromSeconds(5));
            });
            Assert.True(lockAcquired.Wait(TimeSpan.FromSeconds(5)));

            var writerTask = Task.Run(() => storeA.Update("sync-test", s => s.Counter = 42));
            await Task.Delay(80);
            Assert.False(writerTask.IsCompleted, "Expected Update to wait while external lock file is held.");
            releaseLock.Set();
            await Task.WhenAll(holderTask, writerTask);
            Assert.Equal(42, storeB.Read("sync-test", s => s.Counter));

            // 3. Fail-closed on empty, malformed, and non-object JSON
            foreach (var badJson in new[] { "", "   ", "{not-json", "[1,2,3]" })
            {
                File.WriteAllText(sessionPath, badJson);
                var threw = false;
                try
                {
                    _ = storeA.GetSnapshot("sync-test");
                }
                catch (InvalidDataException)
                {
                    threw = true;
                }
                Assert.True(threw, $"Expected InvalidDataException for corrupt session JSON: '{badJson}'");
            }

            // 4. EndRun cleans up session state file
            storeA.EndRun("sync-test");
            Assert.False(File.Exists(sessionPath));
        });

        runner.AddAsync("Haa.Engine.Maa: NativeMaaSessionAdapter serializes concurrent RegisterCustomHandlers against Dispose with zero leaked pins", async () =>
        {
            var trace = new List<string>();
            var traceLock = new object();
            void Record(string step) { lock (traceLock) trace.Add(step); }

            var enteredAttach = new ManualResetEventSlim(false);
            var allowAttachFinish = new ManualResetEventSlim(false);

            var registry = new MaaCustomHandlerRegistry();
            registry.RegisterAction(new StubAction("RaceAction"));
            registry.RegisterRecognition(new StubRecognizer("RaceReco"));

            MaaNativeCustomHandlerBinding? createdBinding = null;
            var ops = new NativeMaaSessionAdapter.NativeTeardownOps
            {
                TaskerPostStop = _ => Record("TaskerPostStop"),
                TaskerRemoveSink = (_, _) => Record("TaskerRemoveSink"),
                TaskerDestroy = _ => Record("TaskerDestroy"),
                AgentDisconnect = _ => Record("AgentDisconnect"),
                AgentDestroy = _ => Record("AgentDestroy"),
                ControllerDestroy = _ => Record("ControllerDestroy"),
                ResourceDestroy = _ => Record($"ResourceDestroy(pins={createdBinding?.ActivePinCount ?? 0})")
            };

            var adapter = new NativeMaaSessionAdapter(
                resourceHandle: (nint)0x3001,
                taskerHandle: (nint)0x1001,
                controllerHandle: (nint)0x2001,
                agentClientHandle: nint.Zero,
                sinkId: 1,
                customHandlerBinding: null,
                teardownOps: ops,
                attachCustomHandlers: (reg, resHandle, sessionKey) =>
                {
                    Record("AttachStart");
                    enteredAttach.Set();
                    allowAttachFinish.Wait(TimeSpan.FromSeconds(5));
                    createdBinding = reg.AttachToResource(
                        resHandle,
                        registerAction: (_, _, _, _) => true,
                        unregisterAction: (_, name) => { Record($"UnregisterAction:{name}"); return true; },
                        registerRecognition: (_, _, _, _) => true,
                        unregisterRecognition: (_, name) => { Record($"UnregisterReco:{name}"); return true; },
                        sessionKey: sessionKey);
                    Record("AttachDone");
                    return createdBinding;
                });

            var regTask = Task.Run(() => adapter.RegisterCustomHandlers(registry, "race-session"));
            Assert.True(enteredAttach.Wait(TimeSpan.FromSeconds(5)));

            var disposeTask = Task.Run(() => adapter.Dispose());
            await Task.Delay(50);
            Assert.False(disposeTask.IsCompleted, "Dispose must wait for in-flight RegisterCustomHandlers before destroying resource.");

            allowAttachFinish.Set();
            var regThrewDisposed = false;
            try
            {
                await regTask;
            }
            catch (ObjectDisposedException)
            {
                regThrewDisposed = true;
            }
            await disposeTask;
            Assert.True(regThrewDisposed, "Expected in-flight RegisterCustomHandlers racing with Dispose to throw ObjectDisposedException.");

            Assert.NotNull(createdBinding);
            Assert.Equal(0, createdBinding!.ActivePinCount);
            Assert.True(createdBinding.IsDisposed);
            var idxUnregAction = trace.FindIndex(t => t == "UnregisterAction:RaceAction");
            var idxUnregReco = trace.FindIndex(t => t == "UnregisterReco:RaceReco");
            var idxResDestroy = trace.FindIndex(t => t.StartsWith("ResourceDestroy(", StringComparison.Ordinal));
            Assert.True(idxUnregAction >= 0 && idxUnregReco >= 0 && idxResDestroy >= 0, $"Unexpected trace: {string.Join(" -> ", trace)}");
            Assert.True(idxUnregAction < idxResDestroy && idxUnregReco < idxResDestroy, $"Handlers must unregister before ResourceDestroy: {string.Join(" -> ", trace)}");
            Assert.Contains("pins=2", trace[idxResDestroy]);

            // Post-dispose registration fails closed with ObjectDisposedException and leaks zero pins
            var threwDisposed = false;
            try
            {
                adapter.RegisterCustomHandlers(registry, "race-session");
            }
            catch (ObjectDisposedException)
            {
                threwDisposed = true;
            }
            Assert.True(threwDisposed);
            Assert.Equal(0, createdBinding.ActivePinCount);
        });

        runner.AddAsync("Haa.Engine.Maa: zero-Python runs create zero disk files, failed preflight leaves zero budgets, and coexistence cleans up session/lock/budget files", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            WriteMinimalCombatPipeline(assets);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var commitment = previewSvc.Preview(CreateSampleDraft("127.0.0.1:16384")).Commitment!;
            var onlineDevices = new DeviceService([new DeviceInfo("127.0.0.1:16384", "MuMu", "adb", Online: true, "1280x720")]);

            var sessionsDir = Path.Combine(ws.Root, "data", "execution", "sessions");
            var budgetsDir = Path.Combine(ws.Root, "data", "execution", "budgets");

            // 1. Failed preflight (missing runtime) leaves zero .budget.v1.json files
            var missingRuntimeBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "required"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(false, null, null, null, [ws.Root])),
                adbPathResolver: () => Path.Combine(ws.Root, "mock-adb"));
            var preflightFail = await missingRuntimeBackend.ExecuteAsync(new ExecutionContextInfo("intent-preflight-fail", commitment, ws.Root), CancellationToken.None);
            Assert.False(preflightFail.Succeeded);
            Assert.Equal("MAA_RUNTIME_NOT_FOUND", preflightFail.ReasonCode);
            Assert.False(Directory.Exists(budgetsDir) && Directory.GetFiles(budgetsDir).Length > 0, "Failed preflight must not leave budget files on disk.");

            // 2. Zero-Python run under AgentMode="disabled" and AgentMode="auto" (complete coverage) creates 0 session/budget files
            var sessionStore = new NativeSessionStore();
            foreach (var mode in new[] { "disabled", "auto" })
            {
                var okSession = new FakeMaaSession();
                okSession.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
                var events = new List<EngineEvent>();
                var backend = new MaaExecutionBackend(
                    options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: mode),
                    deviceProvider: onlineDevices,
                    sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), okSession),
                    adbPathResolver: () => Path.Combine(ws.Root, "mock-adb"),
                    sessionLifecycle: sessionStore);

                var res = await backend.ExecuteAsync(
                    new ExecutionContextInfo($"intent-zero-py-{mode}", commitment, ws.Root, EmitEvent: e => events.Add(e)),
                    CancellationToken.None);
                Assert.True(res.Succeeded, res.Message);
                Assert.True(events.Any(e => e.EventType == "maa.budget_injected" && e.ReasonCode == "BUDGET_V1_READY"));
                Assert.False(Directory.Exists(sessionsDir) && Directory.GetFiles(sessionsDir).Length > 0, $"Zero-Python mode '{mode}' must not create session files.");
                Assert.False(Directory.Exists(budgetsDir) && Directory.GetFiles(budgetsDir).Length > 0, $"Zero-Python mode '{mode}' must not create budget files.");
            }

            // 3. Python coexistence run persists budget.v1.json and session.json during run and deletes session, .lock, and budget on teardown
            var fakePython = Path.Combine(ws.Root, "fake_python");
            var fakeAgentScript = Path.Combine(ws.Root, "fake_agent.py");
            File.WriteAllText(fakePython, "");
            File.WriteAllText(fakeAgentScript, "# fake");

            var coexSession = new FakeMaaSession();
            var coexAgentProc = new FakeAgentProcess();
            var coexLauncher = new FakeAgentLauncher(coexAgentProc);
            var coexBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(
                    AssetsDirectory: assets,
                    PythonExecutable: fakePython,
                    AgentScriptPath: fakeAgentScript,
                    AgentMode: "required"),
                deviceProvider: onlineDevices,
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", "MaaAgentClient.dll", [ws.Root]), coexSession),
                agentLauncher: coexLauncher,
                adbPathResolver: () => Path.Combine(ws.Root, "mock-adb"),
                sessionLifecycle: sessionStore);

            var execTask = coexBackend.ExecuteAsync(new ExecutionContextInfo("intent-coex-clean", commitment, ws.Root), CancellationToken.None);
            await coexSession.TaskStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(coexLauncher.CapturedEnv);
            var coexBudgetPath = coexLauncher.CapturedEnv!["HAA_BUDGET_V1_PATH"];
            var coexSessionPath = coexLauncher.CapturedEnv["HAA_SESSION_STATE_PATH"];
            var coexLockPath = coexSessionPath + ".lock";
            Assert.True(File.Exists(coexBudgetPath), "Budget file must exist during Python coexistence run.");
            Assert.True(File.Exists(coexSessionPath), "Session file must exist during Python coexistence run.");

            coexSession.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));
            var coexRes = await execTask;
            Assert.True(coexRes.Succeeded, coexRes.Message);
            Assert.False(File.Exists(coexBudgetPath), "Budget file must be deleted on teardown.");
            Assert.False(File.Exists(coexSessionPath), "Session file must be deleted on teardown.");
            Assert.False(File.Exists(coexLockPath), "Session lock file must be deleted on teardown.");

            // 4. ExecuteAsync on a disposed MaaExecutionBackend fails fast with ObjectDisposedException
            coexBackend.Dispose();
            var threwDisposedBackend = false;
            try
            {
                await coexBackend.ExecuteAsync(new ExecutionContextInfo("intent-after-dispose", commitment, ws.Root), CancellationToken.None);
            }
            catch (ObjectDisposedException)
            {
                threwDisposedBackend = true;
            }
            Assert.True(threwDisposedBackend, "ExecuteAsync on a disposed MaaExecutionBackend must throw ObjectDisposedException.");
        });

        runner.Add("Haa.Engine.Maa: [UnmanagedCallersOnly] C-ABI callbacks report structured exceptions, propagate ambient session scope, and contain throwing sinks", () =>
        {
            // 1. Action callback: ambient session scope propagates into Run, and throwing action reports structured exception + returns 0
            string? observedAmbientScope = null;
            var captured = new List<MaaNativeCallbackException>();
            var throwingAction = new DelegateCustomAction("BoomAction", (ctx, _) =>
            {
                observedAmbientScope = MaaActionContext.CurrentSessionKey;
                throw new InvalidOperationException("Action exploded");
            });

            var actionSlot = new MaaCustomHandlerRegistry.ActionSlot(
                throwingAction,
                sessionKey: "session-act-1",
                onException: ex => { captured.Add(ex); return true; },
                contextFactory: (_, sk) => new MinimalWave1ActionContext { SessionKey = sk ?? "fallback" });
            var actionPin = GCHandle.Alloc(actionSlot, GCHandleType.Normal);
            var nodePtr = Marshal.StringToCoTaskMemUTF8("Node.Combat");
            var namePtr = Marshal.StringToCoTaskMemUTF8("BoomAction");
            var paramPtr = Marshal.StringToCoTaskMemUTF8("{}");
            try
            {
                Assert.Equal((string?)null, MaaActionContext.CurrentSessionKey);
                var rc = MaaCustomHandlerRegistry.InvokeCustomActionForTesting(
                    contextHandle: (nint)0x1234,
                    taskId: 42,
                    nodeNameUtf8: nodePtr,
                    customActionNameUtf8: namePtr,
                    customActionParamUtf8: paramPtr,
                    recoId: 0,
                    boxRectHandle: nint.Zero,
                    transArg: GCHandle.ToIntPtr(actionPin));
                Assert.Equal((byte)0, rc);
                Assert.Equal("session-act-1", observedAmbientScope);
                Assert.Equal((string?)null, MaaActionContext.CurrentSessionKey);
                Assert.Equal(1, captured.Count);
                Assert.Equal("custom_action", captured[0].CallbackKind);
                Assert.Equal("BoomAction", captured[0].HandlerName);
                Assert.Equal("Node.Combat", captured[0].NodeName);
                Assert.Equal(42L, captured[0].TaskId);
                Assert.Equal("session-act-1", captured[0].SessionKey);
                Assert.Contains("Action exploded", captured[0].Message);
            }
            finally
            {
                actionPin.Free();
                Marshal.FreeCoTaskMem(nodePtr);
                Marshal.FreeCoTaskMem(namePtr);
                Marshal.FreeCoTaskMem(paramPtr);
            }

            // 2. Recognition callback: throwing recognizer reports structured exception + returns 0; throwing sink is contained
            var recoCaptured = new List<MaaNativeCallbackException>();
            var throwingReco = new DelegateCustomRecognizer("BoomReco", (_, _) => throw new ArgumentException("Reco exploded"));
            var recoSlot = new MaaCustomHandlerRegistry.RecognitionSlot(
                throwingReco,
                sessionKey: "session-reco-1",
                onException: ex =>
                {
                    recoCaptured.Add(ex);
                    throw new Exception("Sink also exploded");
                },
                contextFactory: (_, sk) => new MinimalWave1ActionContext { SessionKey = sk ?? "fallback" },
                imageCopyFunc: _ => new MaaBgrFrame(new byte[4 * 4 * 3], 4, 4, 3));
            var recoPin = GCHandle.Alloc(recoSlot, GCHandleType.Normal);
            var recoNodePtr = Marshal.StringToCoTaskMemUTF8("Node.FindSupport");
            var recoNamePtr = Marshal.StringToCoTaskMemUTF8("BoomReco");
            var recoParamPtr = Marshal.StringToCoTaskMemUTF8("{}");
            var origErr = Console.Error;
            using var errWriter = new StringWriter();
            try
            {
                Console.SetError(errWriter);
                var rc = MaaCustomHandlerRegistry.InvokeCustomRecognitionForTesting(
                    contextHandle: (nint)0x5678,
                    taskId: 99,
                    nodeNameUtf8: recoNodePtr,
                    customRecoNameUtf8: recoNamePtr,
                    customRecoParamUtf8: recoParamPtr,
                    imageBufferHandle: (nint)0x9999,
                    roiRectHandle: nint.Zero,
                    transArg: GCHandle.ToIntPtr(recoPin),
                    outBoxRectHandle: nint.Zero,
                    outDetailStringBuffer: nint.Zero);
                Assert.Equal((byte)0, rc);
                Assert.Equal(1, recoCaptured.Count);
                Assert.Equal("custom_recognition", recoCaptured[0].CallbackKind);
                Assert.Equal("BoomReco", recoCaptured[0].HandlerName);
                Assert.Equal("Node.FindSupport", recoCaptured[0].NodeName);
                Assert.Equal(99L, recoCaptured[0].TaskId);
                Assert.Contains("Reco exploded", errWriter.ToString());
            }
            finally
            {
                Console.SetError(origErr);
                recoPin.Free();
                Marshal.FreeCoTaskMem(recoNodePtr);
                Marshal.FreeCoTaskMem(recoNamePtr);
                Marshal.FreeCoTaskMem(recoParamPtr);
            }

            // 3. TaskerEvent callback: throwing subscriber reports structured exception via CallbackException event and contains throwing sink
            using var adapter = new NativeMaaSessionAdapter(
                resourceHandle: (nint)0x1001,
                taskerHandle: (nint)0x2002,
                controllerHandle: nint.Zero,
                agentClientHandle: nint.Zero,
                sinkId: 1,
                customHandlerBinding: null,
                teardownOps: new NativeMaaSessionAdapter.NativeTeardownOps
                {
                    TaskerPostStop = _ => { },
                    TaskerRemoveSink = (_, _) => { },
                    TaskerDestroy = _ => { },
                    AgentDisconnect = _ => { },
                    AgentDestroy = _ => { },
                    ControllerDestroy = _ => { },
                    ResourceDestroy = _ => { }
                });
            var taskerErrors = new List<MaaNativeCallbackException>();
            adapter.TaskerEvent += _ => throw new InvalidOperationException("Tasker subscriber boom");
            adapter.CallbackException += ex =>
            {
                taskerErrors.Add(ex);
                throw new Exception("Tasker error sink boom");
            };

            var msgPtr = Marshal.StringToCoTaskMemUTF8("Task.Failed");
            var detailsPtr = Marshal.StringToCoTaskMemUTF8("{}");
            using var taskerErrWriter = new StringWriter();
            try
            {
                Console.SetError(taskerErrWriter);
                NativeMaaSessionAdapter.InvokeTaskerEventForTesting((nint)0x2002, msgPtr, detailsPtr, adapter.EventSinkTransArg);
                Assert.Equal(1, taskerErrors.Count);
                Assert.Equal("tasker_event", taskerErrors[0].CallbackKind);
                Assert.Equal("Task.Failed", taskerErrors[0].HandlerName);
                Assert.Contains("Tasker subscriber boom", taskerErrors[0].Message);
                Assert.Contains("Tasker subscriber boom", taskerErrWriter.ToString());
            }
            finally
            {
                Console.SetError(origErr);
                Marshal.FreeCoTaskMem(msgPtr);
                Marshal.FreeCoTaskMem(detailsPtr);
            }
        });

        runner.Add("Haa.Engine.Maa: PooledBufferLease safety cap, idempotency, and 720p/1080p zero-LOH normalization and raw-image bridge", () =>
        {
            // 1. PooledBufferLease contract: Rent, Wrap, Span/Memory, clearOnReturn, idempotent Dispose, and maxPooledBytes cap
            var emptyLease = PooledBufferLease.Rent(0);
            Assert.True(emptyLease.IsEmpty);
            Assert.False(emptyLease.IsPooled);
            Assert.Equal(0, emptyLease.Length);
            emptyLease.Dispose();

            var rented = PooledBufferLease.Rent(1024, clearOnReturn: true);
            Assert.True(rented.IsPooled);
            Assert.Equal(1024, rented.Length);
            Assert.Equal(1024, rented.Span.Length);
            Assert.Equal(1024, rented.Memory.Length);
            rented.Span[0] = 0xAB;
            rented.Span[1023] = 0xCD;
            rented.Dispose();
            rented.Dispose(); // idempotent
            Assert.Equal(0, rented.Length);
            Assert.False(rented.IsPooled);
            Assert.True(rented.Span.IsEmpty);

            // Buffers exceeding maxPooledBytes are allocated non-pooled so pathological buffers are not pinned
            var oversized = PooledBufferLease.Rent(4096, maxPooledBytes: 2048);
            Assert.False(oversized.IsPooled);
            Assert.Equal(4096, oversized.Length);
            oversized.Dispose();

            var callerBuf = new byte[] { 7, 8, 9, 10 };
            var wrapped = PooledBufferLease.Wrap(callerBuf, 3);
            Assert.False(wrapped.IsPooled);
            Assert.Equal(3, wrapped.Length);
            Assert.Equal((byte)9, wrapped.ReadOnlySpan[2]);
            wrapped.Dispose();
            Assert.Equal((byte)9, callerBuf[2]);

            // 2. Exact pixel parity between pooled and legacy TryNormalizeToBgr24 across 1/3/4 channels and padded stride
            var gray = new MaaBgrFrame([10, 20, 99, 30, 40, 88], width: 2, height: 2, channels: 1, stride: 3);
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24(gray, out byte[] grayExpected));
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24Pooled(gray, out var grayLease));
            using (grayLease)
            {
                Assert.True(grayLease.IsPooled);
                Assert.True(grayLease.ReadOnlySpan.SequenceEqual(grayExpected));
            }

            var paddedBgr = new MaaBgrFrame([1, 2, 3, 4, 5, 6, 99, 99, 7, 8, 9, 10, 11, 12, 88, 88], width: 2, height: 2, channels: 3, stride: 8);
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24(paddedBgr, out byte[] paddedExpected));
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24Pooled(paddedBgr, out var paddedLease));
            using (paddedLease)
            {
                Assert.True(paddedLease.IsPooled);
                Assert.True(paddedLease.ReadOnlySpan.SequenceEqual(paddedExpected));
            }

            var bgraSmall = new MaaBgrFrame([1, 2, 3, 255, 4, 5, 6, 128], width: 2, height: 1, channels: 4, stride: 8);
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24(bgraSmall, out byte[] bgraExpected));
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24Pooled(bgraSmall, out var bgraLease));
            using (bgraLease)
            {
                Assert.True(bgraLease.IsPooled);
                Assert.True(bgraLease.ReadOnlySpan.SequenceEqual(bgraExpected));
            }

            Assert.False(NativeMaaActionContext.TryNormalizeToBgr24Pooled(new MaaBgrFrame(new byte[8], 2, 2, 2), out _));

            // 3. Deterministic GC allocation regression over repeated 720p (1280x720x4 -> BGR24 = 2.64 MiB/frame baseline)
            const int w720 = 1280;
            const int h720 = 720;
            const int expectedBgr720 = w720 * h720 * 3;
            var bgra720Data = new byte[w720 * h720 * 4];
            for (var i = 0; i < bgra720Data.Length; i += 4)
            {
                bgra720Data[i] = 17;
                bgra720Data[i + 1] = 34;
                bgra720Data[i + 2] = 51;
                bgra720Data[i + 3] = 255;
            }
            var bgra720Frame = new MaaBgrFrame(bgra720Data, w720, h720, channels: 4);
            var bgr720Frame = new MaaBgrFrame(new byte[expectedBgr720], w720, h720, channels: 3);

            // Baseline measurement (legacy byte[] overload allocates ~2.64 MiB per 720p BGRA frame)
            var baseStart = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(NativeMaaActionContext.TryNormalizeToBgr24(bgra720Frame, out byte[] legacy720));
            var baseAlloc = GC.GetAllocatedBytesForCurrentThread() - baseStart;
            Assert.Equal(expectedBgr720, legacy720.Length);
            Assert.True(baseAlloc >= expectedBgr720, $"Expected legacy baseline >= {expectedBgr720} B, got {baseAlloc} B.");

            // Warm up ArrayPool<byte>.Shared bucket for 720p BGR24
            for (var w = 0; w < 2; w++)
            {
                Assert.True(NativeMaaActionContext.TryNormalizeToBgr24Pooled(bgra720Frame, out var warm));
                warm.Dispose();
            }

            const int iterations = 20;
            var pooledBgraStart = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
            {
                Assert.True(NativeMaaActionContext.TryNormalizeToBgr24Pooled(bgra720Frame, out var lease));
                using (lease)
                {
                    Assert.Equal(expectedBgr720, lease.Length);
                    Assert.Equal((byte)17, lease.ReadOnlySpan[0]);
                    Assert.Equal((byte)51, lease.ReadOnlySpan[2]);
                }
            }
            var pooledBgraPerFrame = (GC.GetAllocatedBytesForCurrentThread() - pooledBgraStart) / (double)iterations;
            Assert.True(pooledBgraPerFrame < 1024, $"Expected pooled 720p BGRA->BGR24 < 1024 B/frame, got {pooledBgraPerFrame:F1} B/frame.");

            // Contiguous 720p BGR24 wraps zero-copy with 0 B allocated
            var wrapStart = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
            {
                Assert.True(NativeMaaActionContext.TryNormalizeToBgr24Pooled(bgr720Frame, out var lease));
                using (lease)
                {
                    Assert.False(lease.IsPooled);
                    Assert.Equal(expectedBgr720, lease.Length);
                }
            }
            var wrapPerFrame = (GC.GetAllocatedBytesForCurrentThread() - wrapStart) / (double)iterations;
            Assert.True(wrapPerFrame < 256, $"Expected contiguous 720p BGR24 wrap < 256 B/frame, got {wrapPerFrame:F1} B/frame.");

            // Native raw image bridge TryCopyRawImagePooled (720p BGR24) eliminates LOH byte[] copy
            var nativeRaw = Marshal.AllocHGlobal(expectedBgr720);
            try
            {
                Marshal.WriteByte(nativeRaw, 0, 123);
                Marshal.WriteByte(nativeRaw, expectedBgr720 - 1, 231);

                // Warm up
                Assert.True(NativeMaaActionContext.TryCopyRawImagePooled(nativeRaw, w720, h720, 3, out var warmFrame, out var warmLease));
                Assert.Equal(expectedBgr720, warmFrame!.ByteLength);
                warmLease.Dispose();

                var bridgeStart = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < iterations; i++)
                {
                    Assert.True(NativeMaaActionContext.TryCopyRawImagePooled(nativeRaw, w720, h720, 3, out var pooledFrame, out var lease));
                    using (lease)
                    {
                        var span = pooledFrame!.AsSpan();
                        Assert.Equal(expectedBgr720, span.Length);
                        Assert.Equal((byte)123, span[0]);
                        Assert.Equal((byte)231, span[^1]);
                    }
                }
                var bridgePerFrame = (GC.GetAllocatedBytesForCurrentThread() - bridgeStart) / (double)iterations;
                Assert.True(bridgePerFrame < 1024, $"Expected pooled 720p native bridge < 1024 B/frame, got {bridgePerFrame:F1} B/frame.");

                Console.WriteLine(
                    $"  [PERF] 720p frame pooling: legacy_bgra={baseAlloc} B/frame -> pooled_bgra={pooledBgraPerFrame:F1} B/frame, " +
                    $"contiguous_wrap={wrapPerFrame:F1} B/frame, native_bridge={bridgePerFrame:F1} B/frame");
            }
            finally
            {
                Marshal.FreeHGlobal(nativeRaw);
            }
        });

        runner.Add("Haa.Engine.Maa: NativeMaaActionContext pools action frames, returns leases on Dispose, skips pixel copy in RefreshScreen, and disposes in C-ABI finally", () =>
        {
            const int w720 = 1280;
            const int h720 = 720;
            const int expectedBgr720 = w720 * h720 * 3;
            var nativeRaw = Marshal.AllocHGlobal(expectedBgr720);
            try
            {
                Marshal.WriteByte(nativeRaw, 0, 42);
                Marshal.WriteByte(nativeRaw, expectedBgr720 - 1, 84);

                var refreshCount = 0;
                var cachedCopyCount = 0;
                NativeMaaActionContext CreateContext() => new(
                    sessionKey: "pooled-action-session",
                    refreshScreenOverride: () =>
                    {
                        refreshCount++;
                        return true;
                    },
                    tryGetCachedImagePooledOverride: (out PooledFrameLease lease) =>
                    {
                        cachedCopyCount++;
                        if (!NativeMaaActionContext.TryCopyRawImagePooled(nativeRaw, w720, h720, 3, out var f, out var bufLease))
                        {
                            lease = default;
                            return false;
                        }
                        lease = new PooledFrameLease(f, bufLease);
                        return true;
                    });

                // 1. RefreshScreen skips pixel copy entirely
                using (var ctx = CreateContext())
                {
                    Assert.True(ctx.RefreshScreen());
                    Assert.Equal(1, refreshCount);
                    Assert.Equal(0, cachedCopyCount);
                    Assert.Equal(0, ctx.TrackedLeaseCount);

                    // GetCachedImage and CaptureScreen rent pooled buffers and track them on the context
                    var f1 = ctx.GetCachedImage();
                    var f2 = ctx.CaptureScreen();
                    Assert.NotNull(f1);
                    Assert.NotNull(f2);
                    Assert.Equal((byte)42, f1!.AsSpan()[0]);
                    Assert.Equal((byte)84, f2!.AsSpan()[^1]);
                    Assert.Equal(2, refreshCount);
                    Assert.Equal(2, cachedCopyCount);
                    Assert.Equal(2, ctx.TrackedLeaseCount);

                    // Dispose returns all tracked leases and is idempotent
                    ctx.Dispose();
                    Assert.True(ctx.IsDisposed);
                    Assert.Equal(0, ctx.TrackedLeaseCount);
                    ctx.Dispose();
                    Assert.Equal(0, ctx.TrackedLeaseCount);

                    // Captures after Dispose do not leak leases
                    Assert.Null(ctx.CaptureScreen());
                    Assert.Equal(0, ctx.TrackedLeaseCount);
                }

                // 2. Repeated 720p CaptureScreen + Dispose cycles reuse ArrayPool<byte>.Shared with zero LOH churn
                for (var w = 0; w < 2; w++)
                {
                    using var warm = CreateContext();
                    Assert.NotNull(warm.CaptureScreen());
                }

                const int iterations = 15;
                var startAlloc = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < iterations; i++)
                {
                    using var iterCtx = CreateContext();
                    var captured = iterCtx.CaptureScreen();
                    Assert.NotNull(captured);
                    Assert.Equal((byte)42, captured!.AsSpan()[0]);
                }
                var perIterBytes = (GC.GetAllocatedBytesForCurrentThread() - startAlloc) / (double)iterations;
                Assert.True(perIterBytes < 4096, $"Expected pooled action CaptureScreen + Dispose < 4096 B/iter, got {perIterBytes:F1} B/iter.");

                // 3. Default IMaaActionContext interface methods fall back cleanly on stub contexts
                IMaaActionContext stubCtx = new MinimalWave1ActionContext();
                Assert.False(stubCtx.TryCaptureScreenPooled(out var emptyCapLease));
                Assert.False(emptyCapLease.HasFrame);
                Assert.False(stubCtx.TryGetCachedImagePooled(out var emptyCachedLease));
                Assert.False(emptyCachedLease.HasFrame);
                Assert.False(stubCtx.RefreshScreen());

                // 4. OnNativeCustomAction and OnNativeCustomRecognition dispose NativeMaaActionContext in finally (both normal & throwing)
                NativeMaaActionContext? actionCtx = null;
                var actionSlot = new MaaCustomHandlerRegistry.ActionSlot(
                    new DelegateCustomAction("PoolAction", (ctx, _) =>
                    {
                        Assert.NotNull(ctx.CaptureScreen());
                        throw new InvalidOperationException("Action failure after capture");
                    }),
                    sessionKey: "cab-act",
                    onException: _ => true,
                    contextFactory: (_, _) =>
                    {
                        actionCtx = CreateContext();
                        return actionCtx;
                    });
                var actionPin = GCHandle.Alloc(actionSlot, GCHandleType.Normal);
                try
                {
                    var rc = MaaCustomHandlerRegistry.InvokeCustomActionForTesting(
                        (nint)0x1234, 1, nint.Zero, nint.Zero, nint.Zero, 0, nint.Zero, GCHandle.ToIntPtr(actionPin));
                    Assert.Equal((byte)0, rc);
                    Assert.NotNull(actionCtx);
                    Assert.True(actionCtx!.IsDisposed);
                    Assert.Equal(0, actionCtx.TrackedLeaseCount);
                }
                finally
                {
                    actionPin.Free();
                }

                NativeMaaActionContext? recoCtx = null;
                var recoSlot = new MaaCustomHandlerRegistry.RecognitionSlot(
                    new DelegateCustomRecognizer("PoolReco", (ctx, _) =>
                    {
                        Assert.NotNull(ctx.GetCachedImage());
                        return new MaaRecognitionResult(true, new MaaRect(1, 2, 3, 4), "{}");
                    }),
                    sessionKey: "cab-reco",
                    onException: _ => true,
                    contextFactory: (_, _) =>
                    {
                        recoCtx = CreateContext();
                        return recoCtx;
                    },
                    imageCopyFunc: _ => new MaaBgrFrame(new byte[4 * 4 * 3], 4, 4, 3));
                var recoPin = GCHandle.Alloc(recoSlot, GCHandleType.Normal);
                try
                {
                    var rc = MaaCustomHandlerRegistry.InvokeCustomRecognitionForTesting(
                        (nint)0x5678, 2, nint.Zero, nint.Zero, nint.Zero, (nint)0x9999, nint.Zero, GCHandle.ToIntPtr(recoPin), nint.Zero, nint.Zero);
                    Assert.Equal((byte)1, rc);
                    Assert.NotNull(recoCtx);
                    Assert.True(recoCtx!.IsDisposed);
                    Assert.Equal(0, recoCtx.TrackedLeaseCount);
                }
                finally
                {
                    recoPin.Free();
                }

                // 5. Bounded lease cap: 20+ CaptureScreen/GetCachedImage calls cap _trackedLeases at MaxTrackedLeases (8)
                //    and fall back to GC-managed copies so long poll loops never pin gigabytes of pooled buffers.
                using (var cappedCtx = CreateContext())
                {
                    var capturedFrames = new List<MaaBgrFrame>();
                    for (var i = 0; i < 24; i++)
                    {
                        var frame = (i % 2 == 0) ? cappedCtx.CaptureScreen() : cappedCtx.GetCachedImage();
                        Assert.NotNull(frame);
                        Assert.Equal((byte)42, frame!.AsSpan()[0]);
                        Assert.Equal((byte)84, frame.AsSpan()[^1]);
                        capturedFrames.Add(frame);
                        Assert.True(
                            cappedCtx.TrackedLeaseCount <= NativeMaaActionContext.MaxTrackedLeases,
                            $"TrackedLeaseCount {cappedCtx.TrackedLeaseCount} exceeded cap {NativeMaaActionContext.MaxTrackedLeases} on call {i + 1}");
                    }
                    Assert.Equal(NativeMaaActionContext.MaxTrackedLeases, cappedCtx.TrackedLeaseCount);
                    Assert.Equal(24, capturedFrames.Count);
                    // Fallback frames beyond the cap have exact managed backing array length (not oversized pooled bucket).
                    Assert.Equal(expectedBgr720, capturedFrames[NativeMaaActionContext.MaxTrackedLeases].Data.Length);

                    cappedCtx.Dispose();
                    Assert.True(cappedCtx.IsDisposed);
                    Assert.Equal(0, cappedCtx.TrackedLeaseCount);
                }

                // 6. GetRecognitionDetail after Dispose returns null without invoking native P/Invoke even with non-zero handle.
                using (var disposedRecoCtx = new NativeMaaActionContext(
                    sessionKey: "disposed-reco-guard",
                    refreshScreenOverride: null,
                    tryGetCachedImagePooledOverride: null,
                    taskerHandleForTesting: (nint)0xBEEF))
                {
                    disposedRecoCtx.Dispose();
                    Assert.True(disposedRecoCtx.IsDisposed);
                    Assert.Null(disposedRecoCtx.GetRecognitionDetail(42));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(nativeRaw);
            }
        });

        runner.Add("Haa.Engine.Maa: MaaActionParam.RecognitionDetail is lazy and cached across OnNativeCustomAction callbacks", () =>
        {
            // 1. Direct MaaActionParam.CreateLazy: 0 calls when unread, 1 cached call when read repeatedly
            var directCalls = 0;
            var expectedDetail = new MaaRecognitionDetail(77, "Node.OCR", "OCR", true, new MaaRect(1, 2, 3, 4), "{\"ok\":true}", [], []);
            var unreadParam = MaaActionParam.CreateLazy(1, "Node.A", "ActA", "{}", 77, default, () =>
            {
                directCalls++;
                return expectedDetail;
            });
            Assert.Equal(0, directCalls);
            Assert.Equal(77L, unreadParam.RecoId);
            Assert.Equal(0, directCalls);

            var read1 = unreadParam.RecognitionDetail;
            var read2 = unreadParam.RecognitionDetail;
            Assert.Equal(1, directCalls);
            Assert.True(ReferenceEquals(expectedDetail, read1));
            Assert.True(ReferenceEquals(read1, read2));

            // 2. End-to-end OnNativeCustomAction: action ignoring RecognitionDetail makes 0 GetRecognitionDetail calls
            var spyCtxUnread = new RecoDetailSpyActionContext(expectedDetail);
            var ignoreSlot = new MaaCustomHandlerRegistry.ActionSlot(
                new DelegateCustomAction("IgnoreDetail", (_, p) => p.RecoId == 77),
                sessionKey: "lazy-unread",
                contextFactory: (_, _) => spyCtxUnread);
            var ignorePin = GCHandle.Alloc(ignoreSlot, GCHandleType.Normal);
            try
            {
                var rc = MaaCustomHandlerRegistry.InvokeCustomActionForTesting(
                    (nint)0x1234, 10, nint.Zero, nint.Zero, nint.Zero, recoId: 77, nint.Zero, GCHandle.ToIntPtr(ignorePin));
                Assert.Equal((byte)1, rc);
                Assert.Equal(0, spyCtxUnread.GetRecognitionDetailCallCount);
            }
            finally
            {
                ignorePin.Free();
            }

            // 3. End-to-end OnNativeCustomAction: action reading RecognitionDetail repeatedly invokes GetRecognitionDetail once
            var spyCtxRead = new RecoDetailSpyActionContext(expectedDetail);
            MaaRecognitionDetail? firstRead = null;
            MaaRecognitionDetail? secondRead = null;
            var readSlot = new MaaCustomHandlerRegistry.ActionSlot(
                new DelegateCustomAction("ReadDetail", (_, p) =>
                {
                    firstRead = p.RecognitionDetail;
                    secondRead = p.RecognitionDetail;
                    return firstRead is not null && ReferenceEquals(firstRead, secondRead);
                }),
                sessionKey: "lazy-read",
                contextFactory: (_, _) => spyCtxRead);
            var readPin = GCHandle.Alloc(readSlot, GCHandleType.Normal);
            try
            {
                var rc = MaaCustomHandlerRegistry.InvokeCustomActionForTesting(
                    (nint)0x1234, 11, nint.Zero, nint.Zero, nint.Zero, recoId: 77, nint.Zero, GCHandle.ToIntPtr(readPin));
                Assert.Equal((byte)1, rc);
                Assert.Equal(1, spyCtxRead.GetRecognitionDetailCallCount);
                Assert.True(ReferenceEquals(expectedDetail, firstRead));
                Assert.True(ReferenceEquals(firstRead, secondRead));
            }
            finally
            {
                readPin.Free();
            }
        });

        runner.Add("Haa.Engine.Maa: direct GroupAvatarInfoRecognizer registration requires TraverseMatch and OptionalRunTargets skips absent probes while traversing present ones", () =>
        {
            using var ws = new TempWorkspace();
            var bundle = Path.Combine(ws.Root, "bundle");
            var pipeDir = Path.Combine(bundle, "pipeline");
            Directory.CreateDirectory(pipeDir);

            File.WriteAllText(Path.Combine(pipeDir, "optional_probes.json"), """
            {
              "Entry.AvatarDirect": {
                "recognition": { "type": "Custom", "param": { "custom_recognition": "GroupAvatarInfo" } },
                "action": { "type": "DoNothing" }
              },
              "Entry.OptionalAbsent": {
                "recognition": { "type": "DirectHit" },
                "action": { "type": "Custom", "param": { "custom_action": "ProbeAbsentAction" } }
              },
              "Entry.OptionalAndMandatorySameMissing": {
                "recognition": { "type": "DirectHit" },
                "action": { "type": "Custom", "param": { "custom_action": "ProbeAbsentAction" } },
                "next": ["Missing.SharedNode"]
              },
              "Entry.OptionalPresent": {
                "recognition": { "type": "DirectHit" },
                "action": { "type": "Custom", "param": { "custom_action": "ProbePresentAction" } }
              },
              "Present.ProbeNode": {
                "recognition": { "type": "Custom", "param": { "custom_recognition": "PresentProbeReco" } },
                "action": { "type": "DoNothing" }
              }
            }
            """);

            static CompiledTaskCommitment TaskFor(string entry) => new(entry, null, entry, new Dictionary<string, string>(), "{}");

            // 1. Direct GroupAvatarInfoRecognizer registration (without explicit metadata argument) requires TraverseMatch
            var directReg = new MaaCustomHandlerRegistry();
            directReg.RegisterRecognition(new GroupAvatarInfoRecognizer(ws.Root, () => null));
            var covDirectMissing = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.AvatarDirect")], directReg);
            Assert.False(covDirectMissing.IsComplete);
            Assert.False(covDirectMissing.HasUncertainCoverage);
            Assert.True(covDirectMissing.MissingRecognizers.Contains(TraverseMatchRecognizer.HandlerName));

            directReg.RegisterRecognition(new StubRecognizer(TraverseMatchRecognizer.HandlerName));
            var covDirectOk = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.AvatarDirect")], directReg);
            Assert.True(covDirectOk.IsComplete);
            Assert.False(covDirectOk.HasUncertainCoverage);

            // 2. Absent OptionalRunTargets do NOT set HasUncertainCoverage
            var optReg = new MaaCustomHandlerRegistry();
            optReg.RegisterAction(
                new StubAction("ProbeAbsentAction"),
                new MaaHandlerDependencyMetadata(OptionalRunTargets: ["Missing.SharedNode", "Missing.OtherProbe"]));
            var covAbsent = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.OptionalAbsent")], optReg);
            Assert.True(covAbsent.IsComplete);
            Assert.False(covAbsent.HasUncertainCoverage);

            // 3. Absent OptionalRunTargets do NOT pollute visited: a mandatory edge to the same missing node still sets HasUncertainCoverage
            var covMandatoryMissing = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.OptionalAndMandatorySameMissing")], optReg);
            Assert.False(covMandatoryMissing.IsComplete);
            Assert.True(covMandatoryMissing.HasUncertainCoverage);

            // 4. Present OptionalRunTargets ARE traversed and report missing downstream handlers
            optReg.RegisterAction(
                new StubAction("ProbePresentAction"),
                new MaaHandlerDependencyMetadata(OptionalRunTargets: ["Present.ProbeNode", "Missing.OptionalOnly"]));
            var covPresentMissing = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.OptionalPresent")], optReg);
            Assert.False(covPresentMissing.IsComplete);
            Assert.False(covPresentMissing.HasUncertainCoverage);
            Assert.True(covPresentMissing.MissingRecognizers.Contains("PresentProbeReco"));

            optReg.RegisterRecognition(new StubRecognizer("PresentProbeReco"));
            var covPresentOk = MaaPipelineHandlerAnalyzer.Analyze([bundle], [TaskFor("Entry.OptionalPresent")], optReg);
            Assert.True(covPresentOk.IsComplete);
            Assert.False(covPresentOk.HasUncertainCoverage);
        });

        runner.Add("Haa.Engine.Maa: MaaConnectOptionsBuilder MuMu12/LDPlayer auto-detection, bitmasks, raw JSON, and opt-out", () =>
        {
            using var ws = new TempWorkspace();

            // 1. DefaultAdbEnvironment metadata inference for LDPlayer and MuMu 12 layouts
            var ldRoot = Path.Combine(ws.Root, "LDPlayer9");
            Directory.CreateDirectory(ldRoot);
            var ldAdb = Path.Combine(ldRoot, "adb.exe");
            var ldConsole = Path.Combine(ldRoot, "dnconsole.exe");
            File.WriteAllText(ldAdb, "stub");
            File.WriteAllText(ldConsole, "stub");

            var inferredLd = DefaultAdbEnvironment.TryInferEmulatorFromAdbPath(ldAdb);
            Assert.NotNull(inferredLd);
            Assert.Equal(EmulatorKind.LDPlayer, inferredLd!.Kind);
            Assert.Equal(Path.GetFullPath(ldRoot), inferredLd.RootDirectory);
            Assert.Equal(Path.GetFullPath(ldConsole), inferredLd.LauncherPath);

            var mumuRoot = Path.Combine(ws.Root, "MuMuPlayer-12.0");
            var mumuShell = Path.Combine(mumuRoot, "shell");
            Directory.CreateDirectory(mumuShell);
            var mumuAdb = Path.Combine(mumuShell, "adb.exe");
            var mumuMgr = Path.Combine(mumuShell, "MuMuManager.exe");
            File.WriteAllText(mumuAdb, "stub");
            File.WriteAllText(mumuMgr, "stub");

            var inferredMuMu = DefaultAdbEnvironment.TryInferEmulatorFromAdbPath(mumuAdb);
            Assert.NotNull(inferredMuMu);
            Assert.Equal(EmulatorKind.MuMu12, inferredMuMu!.Kind);
            Assert.Equal(Path.GetFullPath(mumuRoot), inferredMuMu.RootDirectory);
            Assert.Equal(Path.GetFullPath(mumuMgr), inferredMuMu.LauncherPath);

            // 2. MuMu 12 auto-detection from discovered metadata + port-to-index inference
            var mumuOpts = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                DeviceAddress: "127.0.0.1:16416",
                AdbPath: mumuAdb,
                DiscoveredEmulators: [inferredMuMu]));
            Assert.True(mumuOpts.EmulatorExtrasActive);
            Assert.Equal(EmulatorKind.MuMu12, mumuOpts.EmulatorKind);
            Assert.Equal(1, mumuOpts.EmulatorIndex);
            Assert.Equal(MaaAdbScreencapMethods.Default, mumuOpts.ScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Default, mumuOpts.InputMethods);
            Assert.Equal(0UL, mumuOpts.InputMethods & MaaAdbInputMethods.EmulatorExtras);
            using (var doc = JsonDocument.Parse(mumuOpts.ControllerConfigJson))
            {
                var mumuNode = doc.RootElement.GetProperty("extras").GetProperty("mumu");
                Assert.True(mumuNode.GetProperty("enable").GetBoolean());
                Assert.Equal(1, mumuNode.GetProperty("index").GetInt32());
                Assert.Equal(Path.GetFullPath(mumuRoot), mumuNode.GetProperty("path").GetString());
            }

            // 3. LDPlayer auto-detection with resolved dnplayer PID emits extras.ld including pid;
            //    missing PID omits extras.ld cleanly (never emits broken extras.ld without pid).
            var ldOpts = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                DeviceAddress: "emulator-5556",
                AdbPath: ldAdb,
                DiscoveredEmulators: [inferredLd],
                LdPlayerPidResolver: (root, idx) =>
                    string.Equals(root, Path.GetFullPath(ldRoot), StringComparison.OrdinalIgnoreCase) && idx == 1
                        ? 4242
                        : null));
            Assert.True(ldOpts.EmulatorExtrasActive);
            Assert.Equal(EmulatorKind.LDPlayer, ldOpts.EmulatorKind);
            Assert.Equal(1, ldOpts.EmulatorIndex);
            Assert.Equal(4242, ldOpts.EmulatorPid);
            using (var doc = JsonDocument.Parse(ldOpts.ControllerConfigJson))
            {
                var ldNode = doc.RootElement.GetProperty("extras").GetProperty("ld");
                Assert.True(ldNode.GetProperty("enable").GetBoolean());
                Assert.Equal(1, ldNode.GetProperty("index").GetInt32());
                Assert.Equal(Path.GetFullPath(ldRoot), ldNode.GetProperty("path").GetString());
                Assert.Equal(4242, ldNode.GetProperty("pid").GetInt32());
            }

            var ldWithoutPid = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                DeviceAddress: "emulator-5556",
                AdbPath: ldAdb,
                DiscoveredEmulators: [inferredLd],
                LdPlayerPidResolver: (_, _) => null));
            Assert.False(ldWithoutPid.EmulatorExtrasActive);
            Assert.Equal("{}", ldWithoutPid.ControllerConfigJson);
            Assert.Equal(EmulatorKind.LDPlayer, ldWithoutPid.EmulatorKind);
            Assert.Equal(1, ldWithoutPid.EmulatorIndex);
            Assert.Null(ldWithoutPid.EmulatorPid);

            Assert.Equal("{}", MaaConnectOptionsBuilder.BuildEmulatorExtrasJson(EmulatorKind.LDPlayer, ldRoot, 1));
            Assert.Equal("{}", MaaConnectOptionsBuilder.BuildEmulatorExtrasJson(EmulatorKind.LDPlayer, ldRoot, 1, pid: 0));

            const string list2Sample = """
            0,LDPlayer,100,200,1,3333,4444
            1,LDPlayer-1,101,201,1,5555,6666
            2,LDPlayer-2,0,0,0,7777,8888
            """;
            Assert.Equal(3333, MaaConnectOptionsBuilder.ParseLdConsoleList2Pid(list2Sample, 0));
            Assert.Equal(5555, MaaConnectOptionsBuilder.ParseLdConsoleList2Pid(list2Sample, 1));
            Assert.Null(MaaConnectOptionsBuilder.ParseLdConsoleList2Pid(list2Sample, 2));
            Assert.Null(MaaConnectOptionsBuilder.ParseLdConsoleList2Pid(list2Sample, 3));

            // 4. Explicit named and numeric bitmasks + EmulatorExtras input opt-in + unknown name fail-fast
            var customMasks = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ScreencapMethods: "EmulatorExtras,Encode",
                InputMethods: "Maatouch,EmulatorExtras",
                EmulatorType: "mumu12",
                EmulatorPath: mumuRoot,
                EmulatorIndex: 2));
            Assert.Equal(MaaAdbScreencapMethods.EmulatorExtras | MaaAdbScreencapMethods.Encode, customMasks.ScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Maatouch | MaaAdbInputMethods.EmulatorExtras, customMasks.InputMethods);
            Assert.Equal(2, customMasks.EmulatorIndex);

            var numericMasks = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ScreencapMethods: "0x42",
                InputMethods: "12"));
            Assert.Equal(0x42UL, numericMasks.ScreencapMethods);
            Assert.Equal(12UL, numericMasks.InputMethods);

            AssertThrows<ArgumentException>(() => MaaConnectOptionsBuilder.ParseScreencapMethods("Encode,NoSuchMethod"));
            AssertThrows<ArgumentException>(() => MaaConnectOptionsBuilder.ParseInputMethods("BadInputMethod"));
            AssertThrows<ArgumentException>(() => MaaConnectOptionsBuilder.ParseEmulatorKind("bluestacks"));

            // 5. --no-emulator-extras opt-out disables extras JSON and strips EmulatorExtras from default screencap
            var optedOut = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                NoEmulatorExtras: true,
                DeviceAddress: "127.0.0.1:16384",
                AdbPath: mumuAdb,
                DiscoveredEmulators: [inferredMuMu]));
            Assert.False(optedOut.EmulatorExtrasActive);
            Assert.Equal("{}", optedOut.ControllerConfigJson);
            Assert.Equal(0UL, optedOut.ScreencapMethods & MaaAdbScreencapMethods.EmulatorExtras);

            // 6. Explicit raw --controller-config (inline and @file) + invalid JSON rejection
            var inlineOpts = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ControllerConfig: """{"extras":{"mumu":{"enable":true,"index":3,"path":"D:\\MuMu"}}}"""));
            Assert.True(inlineOpts.EmulatorExtrasActive);
            Assert.Contains("\"index\":3", inlineOpts.ControllerConfigJson);

            var cfgFile = Path.Combine(ws.Root, "ctrl.json");
            File.WriteAllText(cfgFile, """{"custom":"value"}""");
            var fileOpts = MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ControllerConfig: "@" + cfgFile));
            Assert.False(fileOpts.EmulatorExtrasActive);
            Assert.Contains("\"custom\":\"value\"", fileOpts.ControllerConfigJson);

            AssertThrows<ArgumentException>(() => MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ControllerConfig: "{not-valid-json")));
            AssertThrows<ArgumentException>(() => MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ControllerConfig: "[1, 2, 3]")));
            AssertThrows<FileNotFoundException>(() => MaaConnectOptionsBuilder.Build(new MaaConnectOptionsRequest(
                ControllerConfig: "@" + Path.Combine(ws.Root, "missing.json"))));
        });

        runner.AddAsync("Haa.Engine.Maa: DefaultEmulatorLauncher enforces allowlisted binaries, fixed args, and UseShellExecute=false", async () =>
        {
            using var ws = new TempWorkspace();
            var ldRoot = Path.Combine(ws.Root, "LDPlayer9");
            Directory.CreateDirectory(ldRoot);
            var ldConsole = Path.Combine(ldRoot, "dnconsole.exe");
            File.WriteAllText(ldConsole, "stub");

            var mumuRoot = Path.Combine(ws.Root, "MuMuPlayer-12.0");
            Directory.CreateDirectory(Path.Combine(mumuRoot, "shell"));
            var mumuMgr = Path.Combine(mumuRoot, "shell", "MuMuManager.exe");
            File.WriteAllText(mumuMgr, "stub");

            ProcessStartInfo? capturedPsi = null;
            var env = new FakeEmulatorAdbEnvironment(
                [Path.Combine(ldRoot, "adb.exe"), Path.Combine(mumuRoot, "shell", "adb.exe")],
                [
                    new DiscoveredEmulatorInfo(EmulatorKind.LDPlayer, ldRoot, Path.Combine(ldRoot, "adb.exe"), ldConsole),
                    new DiscoveredEmulatorInfo(EmulatorKind.MuMu12, mumuRoot, Path.Combine(mumuRoot, "shell", "adb.exe"), mumuMgr)
                ],
                File.Exists);

            var launcher = new DefaultEmulatorLauncher(env, (psi, _, _) =>
            {
                capturedPsi = psi;
                return Task.FromResult<(bool, int?, string)>((true, 0, ""));
            });

            // LDPlayer launch template
            var ldRes = await launcher.LaunchAsync(EmulatorKind.LDPlayer, 2);
            Assert.True(ldRes.Started, ldRes.Message);
            Assert.NotNull(capturedPsi);
            Assert.False(capturedPsi!.UseShellExecute);
            Assert.Equal("dnconsole.exe", Path.GetFileName(capturedPsi.FileName));
            Assert.Equal("launch --index 2", string.Join(" ", capturedPsi.ArgumentList));

            // MuMu 12 launch template
            var mumuRes = await launcher.LaunchAsync(EmulatorKind.MuMu12, 1);
            Assert.True(mumuRes.Started, mumuRes.Message);
            Assert.False(capturedPsi!.UseShellExecute);
            Assert.Equal("MuMuManager.exe", Path.GetFileName(capturedPsi.FileName));
            Assert.Equal("api -v 1 launch_player", string.Join(" ", capturedPsi.ArgumentList));

            // Reject Unknown kind, negative index, and arbitrary non-allowlisted paths
            var unknownRes = await launcher.LaunchAsync(EmulatorKind.Unknown, 0);
            Assert.False(unknownRes.Started);

            var negRes = await launcher.LaunchAsync(EmulatorKind.LDPlayer, -1);
            Assert.False(negRes.Started);

            var fakeShell = Path.Combine(ws.Root, "cmd.exe");
            File.WriteAllText(fakeShell, "stub");
            var arbitraryRes = await launcher.LaunchAsync(EmulatorKind.LDPlayer, 0, fakeShell);
            Assert.False(arbitraryRes.Started);
        });

        runner.AddAsync("Haa.Engine.Maa: AndroidBootReadinessProbe retries adb connect, polls partial boot states, handles timeout and cancellation", async () =>
        {
            // 1. Reconnect retry + partial boot transitions -> ready
            var runnerMock = new FakeAdbCommandRunner();
            var devicesCalls = 0;
            var bootPropCalls = 0;
            var animCalls = 0;
            var pmCalls = 0;
            var milestones = new List<string>();

            runnerMock.OnText = (_, args) =>
            {
                var cmd = string.Join(" ", args);
                if (cmd.StartsWith("connect ", StringComparison.Ordinal))
                    return new AdbTextCommandResult(0, "connected to 127.0.0.1:16384", "", false);
                if (cmd == "devices -l")
                {
                    devicesCalls++;
                    return devicesCalls < 2
                        ? new AdbTextCommandResult(0, "List of devices attached\n127.0.0.1:16384 offline\n", "", false)
                        : new AdbTextCommandResult(0, "List of devices attached\n127.0.0.1:16384 device model:MuMu12\n", "", false);
                }
                if (cmd.Contains("getprop sys.boot_completed", StringComparison.Ordinal))
                {
                    bootPropCalls++;
                    return new AdbTextCommandResult(0, bootPropCalls < 2 ? "\n" : "1\n", "", false);
                }
                if (cmd.Contains("getprop init.svc.bootanim", StringComparison.Ordinal))
                {
                    animCalls++;
                    return new AdbTextCommandResult(0, animCalls < 2 ? "running\n" : "stopped\n", "", false);
                }
                if (cmd.Contains("pm path android", StringComparison.Ordinal))
                {
                    pmCalls++;
                    return new AdbTextCommandResult(0, pmCalls < 2 ? "" : "package:/system/framework/framework-res.apk\n", "", false);
                }
                return new AdbTextCommandResult(0, "", "", false);
            };

            var probe = new AndroidBootReadinessProbe(runnerMock);
            var readyRes = await probe.WaitUntilReadyAsync(new AndroidBootReadinessOptions(
                AdbPath: "adb.exe",
                EmulatorKind: EmulatorKind.MuMu12,
                EmulatorIndex: 0,
                Timeout: TimeSpan.FromSeconds(5),
                PollInterval: TimeSpan.FromMilliseconds(5),
                OnProgress: (_, reason, _) => milestones.Add(reason)));

            Assert.True(readyRes.Ready, readyRes.Message);
            Assert.Equal("127.0.0.1:16384", readyRes.DeviceId);
            Assert.True(readyRes.ConnectAttempts >= 2);
            Assert.True(readyRes.PollAttempts >= 4);
            Assert.True(milestones.Contains("ADB_CONNECT_RETRY"));
            Assert.True(milestones.Contains("ANDROID_BOOT_POLLING"));
            Assert.True(milestones.Contains("ANDROID_BOOT_READY"));

            // 2. Timeout path -> ANDROID_BOOT_TIMEOUT
            var stuckRunner = new FakeAdbCommandRunner
            {
                OnText = (_, args) =>
                {
                    var cmd = string.Join(" ", args);
                    if (cmd == "devices -l")
                        return new AdbTextCommandResult(0, "List of devices attached\nemulator-5554 device\n", "", false);
                    if (cmd.Contains("getprop sys.boot_completed", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "0\n", "", false);
                    return new AdbTextCommandResult(0, "", "", false);
                }
            };
            var timeoutRes = await new AndroidBootReadinessProbe(stuckRunner).WaitUntilReadyAsync(
                new AndroidBootReadinessOptions(
                    AdbPath: "adb.exe",
                    RequestedDeviceId: "emulator-5554",
                    Timeout: TimeSpan.FromMilliseconds(60),
                    PollInterval: TimeSpan.FromMilliseconds(10)));
            Assert.False(timeoutRes.Ready);
            Assert.Equal("ANDROID_BOOT_TIMEOUT", timeoutRes.FailureReasonCode);

            // 3. Cancellation path honors CancellationToken
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var cancelled = false;
            try
            {
                await new AndroidBootReadinessProbe(stuckRunner).WaitUntilReadyAsync(
                    new AndroidBootReadinessOptions(
                        AdbPath: "adb.exe",
                        Timeout: TimeSpan.FromSeconds(5),
                        PollInterval: TimeSpan.FromMilliseconds(10)),
                    cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            Assert.True(cancelled, "AndroidBootReadinessProbe must honor CancellationToken.");
        });

        runner.AddAsync("Haa.Engine.Maa: MaaExecutionBackend auto-launch + boot readiness preflight, failure codes, and connect options forwarding", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            WriteMinimalCombatPipeline(assets);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var commitment = previewSvc.Preview(CreateSampleDraft("")).Commitment!;

            var mumuRoot = Path.Combine(ws.Root, "MuMuPlayer-12.0");
            Directory.CreateDirectory(Path.Combine(mumuRoot, "shell"));
            var mumuAdb = Path.Combine(mumuRoot, "shell", "adb.exe");
            var mumuMgr = Path.Combine(mumuRoot, "shell", "MuMuManager.exe");
            File.WriteAllText(mumuAdb, "stub");
            File.WriteAllText(mumuMgr, "stub");

            var mumuInfo = new DiscoveredEmulatorInfo(EmulatorKind.MuMu12, mumuRoot, mumuAdb, mumuMgr);
            var env = new FakeEmulatorAdbEnvironment([mumuAdb], [mumuInfo], File.Exists);

            var adbRunner = new FakeAdbCommandRunner
            {
                OnText = (_, args) =>
                {
                    var cmd = string.Join(" ", args);
                    if (cmd.StartsWith("connect ", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "connected to 127.0.0.1:16384", "", false);
                    if (cmd == "devices -l")
                        return new AdbTextCommandResult(0, "List of devices attached\n127.0.0.1:16384 device model:MuMu12\n", "", false);
                    if (cmd.Contains("getprop sys.boot_completed", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "1\n", "", false);
                    if (cmd.Contains("getprop init.svc.bootanim", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "stopped\n", "", false);
                    if (cmd.Contains("pm path android", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "package:/system/framework/framework-res.apk\n", "", false);
                    return new AdbTextCommandResult(0, "", "", false);
                }
            };

            var launcher = new FakeEmulatorLauncher();
            var session = new FakeMaaSession();
            session.TaskFinish.TrySetResult(new MaaNativeTaskResult(true, MaaStatus.Succeeded, "ok"));

            var events = new List<EngineEvent>();
            var backend = new MaaExecutionBackend(
                options: new MaaBackendOptions(
                    MaaRuntimeDirectory: ws.Root,
                    AssetsDirectory: assets,
                    AdbPath: mumuAdb,
                    AgentMode: "disabled",
                    AutoLaunchEmulator: true,
                    WaitForDevice: true,
                    BootTimeout: TimeSpan.FromSeconds(5)),
                deviceProvider: new StaticDeviceProvider([]),
                sessionFactory: new FakeMaaSessionFactory(
                    new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]),
                    session),
                adbPathResolver: () => mumuAdb,
                adbCommandRunner: adbRunner,
                adbEnvironment: env,
                emulatorLauncher: launcher,
                bootPollInterval: TimeSpan.FromMilliseconds(5));

            var ctx = new ExecutionContextInfo(
                "intent-autolaunch-1",
                commitment,
                ws.Root,
                EmitEvent: e => events.Add(e));

            var res = await backend.ExecuteAsync(ctx, CancellationToken.None);
            Assert.True(res.Succeeded, res.Message);
            Assert.Equal(1, launcher.Calls.Count);
            Assert.Equal(EmulatorKind.MuMu12, launcher.Calls[0].Kind);
            Assert.NotNull(session.LastConnectOptions);
            Assert.True(session.LastConnectOptions!.EmulatorExtrasActive);
            Assert.Equal(EmulatorKind.MuMu12, session.LastConnectOptions.EmulatorKind);
            Assert.Contains("\"mumu\"", session.LastConnectOptions.ControllerConfigJson);
            Assert.True(events.Any(e => e.ReasonCode == "EMULATOR_LAUNCH_START"));
            Assert.True(events.Any(e => e.ReasonCode == "EMULATOR_LAUNCHED"));
            Assert.True(events.Any(e => e.ReasonCode == "ANDROID_BOOT_READY"));
            Assert.True(events.Any(e => e.ReasonCode == "CONTROLLER_CONNECTED"));

            // Launch failure -> EMULATOR_LAUNCH_FAILED
            var failingLauncher = new FakeEmulatorLauncher { Succeed = false };
            var failLaunchBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(
                    MaaRuntimeDirectory: ws.Root,
                    AssetsDirectory: assets,
                    AdbPath: mumuAdb,
                    AgentMode: "disabled",
                    AutoLaunchEmulator: true,
                    BootTimeout: TimeSpan.FromSeconds(2)),
                deviceProvider: new StaticDeviceProvider([]),
                sessionFactory: new FakeMaaSessionFactory(
                    new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]),
                    new FakeMaaSession()),
                adbPathResolver: () => mumuAdb,
                adbCommandRunner: adbRunner,
                adbEnvironment: env,
                emulatorLauncher: failingLauncher,
                bootPollInterval: TimeSpan.FromMilliseconds(5));

            var launchFailRes = await failLaunchBackend.ExecuteAsync(ctx, CancellationToken.None);
            Assert.False(launchFailRes.Succeeded);
            Assert.Equal("EMULATOR_LAUNCH_FAILED", launchFailRes.ReasonCode);

            // Boot timeout -> ANDROID_BOOT_TIMEOUT
            var neverReadyRunner = new FakeAdbCommandRunner
            {
                OnText = (_, args) =>
                {
                    var cmd = string.Join(" ", args);
                    if (cmd == "devices -l")
                        return new AdbTextCommandResult(0, "List of devices attached\n127.0.0.1:16384 device\n", "", false);
                    return new AdbTextCommandResult(0, "0\n", "", false);
                }
            };
            var timeoutBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(
                    MaaRuntimeDirectory: ws.Root,
                    AssetsDirectory: assets,
                    AdbPath: mumuAdb,
                    AgentMode: "disabled",
                    WaitForDevice: true,
                    BootTimeout: TimeSpan.FromMilliseconds(50)),
                deviceProvider: new StaticDeviceProvider([]),
                sessionFactory: new FakeMaaSessionFactory(
                    new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]),
                    new FakeMaaSession()),
                adbPathResolver: () => mumuAdb,
                adbCommandRunner: neverReadyRunner,
                adbEnvironment: env,
                emulatorLauncher: launcher,
                bootPollInterval: TimeSpan.FromMilliseconds(10));

            var bootTimeoutRes = await timeoutBackend.ExecuteAsync(ctx, CancellationToken.None);
            Assert.False(bootTimeoutRes.Succeeded);
            Assert.Equal("ANDROID_BOOT_TIMEOUT", bootTimeoutRes.ReasonCode);
        });

        runner.AddAsync("Haa.Engine.Maa: MaaLiveProbeService forwards MaaConnectOptions, supports boot wait, and preserves InputsSent == 0", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = Path.Combine(ws.Root, "assets");
            Directory.CreateDirectory(Path.Combine(assets, "resource", "base"));
            File.WriteAllText(Path.Combine(assets, "interface.json"), """
            { "interface_version": 2, "resource": [ { "name": "Official_CN", "path": ["resource/base"] } ] }
            """);

            var ldRoot = Path.Combine(ws.Root, "LDPlayer9");
            Directory.CreateDirectory(ldRoot);
            var ldAdb = Path.Combine(ldRoot, "adb.exe");
            var ldConsole = Path.Combine(ldRoot, "dnconsole.exe");
            File.WriteAllText(ldAdb, "stub");
            File.WriteAllText(ldConsole, "stub");
            var ldInfo = new DiscoveredEmulatorInfo(EmulatorKind.LDPlayer, ldRoot, ldAdb, ldConsole);
            var env = new FakeEmulatorAdbEnvironment([ldAdb], [ldInfo], File.Exists);

            var devicesCalls = 0;
            var runnerMock = new FakeAdbCommandRunner
            {
                OnText = (_, args) =>
                {
                    var cmd = string.Join(" ", args);
                    if (cmd == "devices -l")
                    {
                        devicesCalls++;
                        // First call (ProbeRuntimeAsync) sees no device; second call (boot probe) sees emulator-5554 online
                        return devicesCalls == 1
                            ? new AdbTextCommandResult(0, "List of devices attached\n", "", false)
                            : new AdbTextCommandResult(0, "List of devices attached\nemulator-5554 device model:LDPlayer9\n", "", false);
                    }
                    if (cmd.Contains("getprop sys.boot_completed", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "1\n", "", false);
                    if (cmd.Contains("getprop init.svc.bootanim", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "stopped\n", "", false);
                    if (cmd.Contains("pm path android", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "package:/system/framework/framework-res.apk\n", "", false);
                    if (cmd.Contains("dumpsys window displays", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "  mCurrentFocus=Window{111 u0 jp.co.lifewonders.housamo/com.unity3d.player.UnityPlayerActivity}", "", false);
                    return new AdbTextCommandResult(0, "", "", false);
                }
            };

            var session = new FakeMaaSession();
            var probeSvc = new MaaLiveProbeService(
                new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), session),
                runnerMock,
                env,
                new FakeEmulatorLauncher(),
                bootPollInterval: TimeSpan.FromMilliseconds(5),
                ldPlayerPidResolver: (_, _) => 4242);

            var probeRes = await probeSvc.ProbeAsync(new MaaLiveProbeOptions(
                WorkspaceRoot: ws.Root,
                MaaRuntimeDirectory: ws.Root,
                AssetsDirectory: assets,
                AdbPath: ldAdb,
                ScreencapMethods: "EmulatorExtras,Encode",
                InputMethods: "Maatouch",
                WaitForDevice: true,
                BootTimeout: TimeSpan.FromSeconds(5)));

            Assert.True(probeRes.Ok, probeRes.Message);
            Assert.Equal(0, probeRes.InputsSent);
            Assert.Equal(0, session.ExecutedTasks.Count);
            Assert.True(probeRes.EmulatorExtrasActive);
            Assert.Equal("LDPlayer", probeRes.EmulatorKind);
            Assert.Equal(MaaAdbScreencapMethods.EmulatorExtras | MaaAdbScreencapMethods.Encode, probeRes.EffectiveScreencapMethods);
            Assert.Equal(MaaAdbInputMethods.Maatouch, probeRes.EffectiveInputMethods);
            Assert.NotNull(session.LastConnectOptions);
            Assert.Contains("\"ld\"", session.LastConnectOptions!.ControllerConfigJson);
            Assert.Contains("\"pid\":4242", session.LastConnectOptions.ControllerConfigJson);

            // Without a resolvable dnplayer.exe PID, MaaLiveProbeService omits extras.ld cleanly.
            var noPidSession = new FakeMaaSession();
            var noPidProbeSvc = new MaaLiveProbeService(
                new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), noPidSession),
                runnerMock,
                env,
                new FakeEmulatorLauncher(),
                bootPollInterval: TimeSpan.FromMilliseconds(5),
                ldPlayerPidResolver: (_, _) => null);
            var noPidProbeRes = await noPidProbeSvc.ProbeAsync(new MaaLiveProbeOptions(
                WorkspaceRoot: ws.Root,
                MaaRuntimeDirectory: ws.Root,
                AssetsDirectory: assets,
                AdbPath: ldAdb,
                DeviceId: "emulator-5554"));
            Assert.True(noPidProbeRes.Ok, noPidProbeRes.Message);
            Assert.False(noPidProbeRes.EmulatorExtrasActive);
            Assert.Equal("LDPlayer", noPidProbeRes.EmulatorKind);
            Assert.Equal("{}", noPidSession.LastConnectOptions!.ControllerConfigJson);

            // Verify NativeAOT source-gen roundtrip retains new fields
            var json = JsonSerializer.Serialize(probeRes, MaaProbeJsonContext.Default.MaaLiveProbeResult);
            var roundtrip = JsonSerializer.Deserialize(json, MaaProbeJsonContext.Default.MaaLiveProbeResult);
            Assert.NotNull(roundtrip);
            Assert.Equal(0, roundtrip!.InputsSent);
            Assert.True(roundtrip.EmulatorExtrasActive);
            Assert.Equal("LDPlayer", roundtrip.EmulatorKind);
            Assert.Equal(probeRes.EffectiveScreencapMethods, roundtrip.EffectiveScreencapMethods);
            Assert.Equal(probeRes.EffectiveInputMethods, roundtrip.EffectiveInputMethods);
        });

        runner.AddAsync("Haa.Engine.Maa: DefaultEmulatorLauncher drains large stdout without deadlock and kills launcher CLI on external cancellation", async () =>
        {
            // 1. High-volume stdout (> 16 KB) must drain cleanly without pipe deadlock.
            var noisyPsi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (OperatingSystem.IsWindows())
            {
                noisyPsi.ArgumentList.Add("/c");
                noisyPsi.ArgumentList.Add("for /L %i in (1,1,200) do @echo 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
            }
            else
            {
                noisyPsi.ArgumentList.Add("-c");
                noisyPsi.ArgumentList.Add("i=0; while [ $i -lt 200 ]; do echo 0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef; i=$((i+1)); done");
            }

            var (noisyStarted, noisyExit, _) = await DefaultEmulatorLauncher.StartAllowlistedProcessAsync(
                noisyPsi,
                TimeSpan.FromSeconds(5),
                CancellationToken.None,
                onProcessStarted: null);
            Assert.True(noisyStarted);
            Assert.Equal(0, noisyExit);

            // 2. External CancellationToken kills the launcher CLI process and propagates OperationCanceledException.
            var sleepPsi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "ping.exe" : "sleep",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (OperatingSystem.IsWindows())
            {
                sleepPsi.ArgumentList.Add("-n");
                sleepPsi.ArgumentList.Add("30");
                sleepPsi.ArgumentList.Add("127.0.0.1");
            }
            else
            {
                sleepPsi.ArgumentList.Add("30");
            }

            using var cts = new CancellationTokenSource();
            var startedPidTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var launchTask = DefaultEmulatorLauncher.StartAllowlistedProcessAsync(
                sleepPsi,
                TimeSpan.FromSeconds(15),
                cts.Token,
                onProcessStarted: pid => startedPidTcs.TrySetResult(pid));

            var startedPid = await startedPidTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(startedPid > 0);
            cts.Cancel();

            var cancelled = false;
            try
            {
                await launchTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            Assert.True(cancelled, "Expected OperationCanceledException on external cancellation.");

            var processExited = false;
            try
            {
                using var proc = Process.GetProcessById(startedPid);
                processExited = proc.WaitForExit(3000);
            }
            catch (ArgumentException)
            {
                processExited = true;
            }
            Assert.True(processExited, $"Expected cancelled launcher process pid={startedPid} to be terminated.");
        });

        runner.AddAsync("Haa.Engine.Maa: AndroidBootReadinessProbe recomputes remaining timeout before each sequential adb shell check", async () =>
        {
            // 1. Each sequential CheckBootPropertiesAsync adb shell call receives strictly shrinking remaining timeout.
            var recordedShellTimeouts = new List<(string Command, TimeSpan Timeout)>();
            var slowPassingRunner = new DelayedTimeoutRecordingAdbRunner(async (args, timeout, ct) =>
            {
                var cmd = string.Join(" ", args);
                if (cmd == "devices -l")
                    return new AdbTextCommandResult(0, "List of devices attached\nemulator-5554 device\n", "", false);

                recordedShellTimeouts.Add((cmd, timeout));
                await Task.Delay(35, ct);

                if (cmd.Contains("sys.boot_completed", StringComparison.Ordinal))
                    return new AdbTextCommandResult(0, "1\n", "", false);
                if (cmd.Contains("init.svc.bootanim", StringComparison.Ordinal))
                    return new AdbTextCommandResult(0, "stopped\n", "", false);
                if (cmd.Contains("pm path android", StringComparison.Ordinal))
                    return new AdbTextCommandResult(0, "package:/system/framework/framework-res.apk\n", "", false);
                return new AdbTextCommandResult(0, "", "", false);
            });

            var resOk = await new AndroidBootReadinessProbe(slowPassingRunner).WaitUntilReadyAsync(
                new AndroidBootReadinessOptions(
                    AdbPath: "adb.exe",
                    RequestedDeviceId: "emulator-5554",
                    Timeout: TimeSpan.FromMilliseconds(500),
                    PollInterval: TimeSpan.FromMilliseconds(10),
                    CommandTimeout: TimeSpan.FromSeconds(5)));

            Assert.True(resOk.Ready, resOk.Message);
            Assert.Equal(3, recordedShellTimeouts.Count);
            Assert.True(recordedShellTimeouts[0].Timeout <= TimeSpan.FromMilliseconds(500));
            Assert.True(recordedShellTimeouts[1].Timeout < recordedShellTimeouts[0].Timeout,
                $"Expected second boot check timeout ({recordedShellTimeouts[1].Timeout.TotalMilliseconds:F1}ms) < first ({recordedShellTimeouts[0].Timeout.TotalMilliseconds:F1}ms).");
            Assert.True(recordedShellTimeouts[2].Timeout < recordedShellTimeouts[1].Timeout,
                $"Expected third boot check timeout ({recordedShellTimeouts[2].Timeout.TotalMilliseconds:F1}ms) < second ({recordedShellTimeouts[1].Timeout.TotalMilliseconds:F1}ms).");

            // 2. When the first adb shell check consumes the entire total timeout budget, subsequent checks are NOT invoked.
            var exhaustedCalls = new List<string>();
            var exhaustingRunner = new DelayedTimeoutRecordingAdbRunner(async (args, _, ct) =>
            {
                var cmd = string.Join(" ", args);
                if (cmd == "devices -l")
                    return new AdbTextCommandResult(0, "List of devices attached\nemulator-5554 device\n", "", false);

                exhaustedCalls.Add(cmd);
                if (cmd.Contains("sys.boot_completed", StringComparison.Ordinal))
                {
                    await Task.Delay(120, ct);
                    return new AdbTextCommandResult(0, "1\n", "", false);
                }

                return new AdbTextCommandResult(0, "stopped\n", "", false);
            });

            var resTimeout = await new AndroidBootReadinessProbe(exhaustingRunner).WaitUntilReadyAsync(
                new AndroidBootReadinessOptions(
                    AdbPath: "adb.exe",
                    RequestedDeviceId: "emulator-5554",
                    Timeout: TimeSpan.FromMilliseconds(80),
                    PollInterval: TimeSpan.FromMilliseconds(10),
                    CommandTimeout: TimeSpan.FromSeconds(5)));

            Assert.False(resTimeout.Ready);
            Assert.Equal("ANDROID_BOOT_TIMEOUT", resTimeout.FailureReasonCode);
            Assert.Equal(1, exhaustedCalls.Count);
            Assert.Contains("sys.boot_completed", exhaustedCalls[0]);
        });

        runner.AddAsync("Haa.Engine.Maa: MaaExecutionBackend multi-task failure triggers recovery and continues remaining tasks", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var previewSvc = new RunPreviewService(new CatalogLoader(), assets);
            var draft = new RunDraft(
                Tasks:
                [
                    new TaskDraft("Startup.Entry"),
                    new TaskDraft("Combat.Entry"),
                    new TaskDraft("Reward.Entry")
                ],
                Budget: new RunBudget(MaxSpentAp: 60, MaxRuns: 2, AllowPremium: false),
                DeviceId: "127.0.0.1:16384");
            // Create minimal pipeline nodes matching Startup.Entry, Combat.Entry, Reward.Entry
            var pipeDir = Path.Combine(assets, "resource", "base", "pipeline");
            Directory.CreateDirectory(pipeDir);
            File.WriteAllText(Path.Combine(pipeDir, "multi.json"), """
            {
              "Startup.Entry": { "action": "DoNothing" },
              "Combat.Entry": { "action": "DoNothing" },
              "Reward.Entry": { "action": "DoNothing" },
              "Global.GoBackToHomePage": { "action": "DoNothing" }
            }
            """);
            File.WriteAllText(Path.Combine(assets, "interface.json"), """
            {
              "interface_version": 2,
              "resource": [ { "name": "Official_CN", "path": ["resource/base"] } ],
              "task": [
                { "name": "Startup", "entry": "Startup.Entry" },
                { "name": "Combat", "entry": "Combat.Entry" },
                { "name": "Reward", "entry": "Reward.Entry" }
              ]
            }
            """);
            var commitment = previewSvc.Preview(draft).Commitment!;

            var multiSession = new ScriptedMultiTaskMaaSession(entry => entry switch
            {
                "Startup.Entry" => new MaaNativeTaskResult(false, MaaStatus.Failed, "Startup failed"),
                "Global.GoBackToHomePage" => new MaaNativeTaskResult(false, MaaStatus.Failed, "Recovery best-effort failed"),
                "Combat.Entry" => new MaaNativeTaskResult(true, MaaStatus.Succeeded, "OK"),
                "Reward.Entry" => new MaaNativeTaskResult(false, MaaStatus.Failed, "Reward failed"),
                _ => new MaaNativeTaskResult(true, MaaStatus.Succeeded, "OK")
            });

            var adbRunner = new FakeAdbCommandRunner
            {
                OnText = (_, args) =>
                {
                    var cmd = string.Join(" ", args);
                    if (cmd == "devices -l")
                        return new AdbTextCommandResult(0, "List of devices attached\n127.0.0.1:16384 device model:MuMu_12\n", "", false);
                    if (cmd.EndsWith("shell wm size", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "Physical size: 1280x720\n", "", false);
                    return new AdbTextCommandResult(0, "", "", false);
                }
            };

            var events = new List<EngineEvent>();
            var sessionStore = new NativeSessionStore();
            var lifecycle = new CapturingSessionLifecycle(sessionStore);
            const string recoveryOverrideJson = "{\"Global.GoBackToHomePage\":{\"on_error\":[]},\"Global.RecoverToHomePage\":{\"on_error\":[]}}";
            var backend = new MaaExecutionBackend(
                options: new MaaBackendOptions(
                    AssetsDirectory: assets,
                    AgentMode: "disabled",
                    TaskFailureRecoveryEntry: "Global.GoBackToHomePage",
                    TaskFailureRecoveryPipelineOverride: recoveryOverrideJson),
                deviceProvider: new AdbDeviceProvider(env: new FakeAdbEnvironment(@"C:\mock\adb.exe"), runner: adbRunner),
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), multiSession),
                adbPathResolver: () => @"C:\mock\adb.exe",
                sessionLifecycle: lifecycle);

            var res = await backend.ExecuteAsync(
                new ExecutionContextInfo("run_multi_fail", commitment, ws.Root, evt => events.Add(evt)),
                CancellationToken.None);

            Assert.False(res.Succeeded);
            Assert.False(res.Stopped);
            Assert.Equal("MAA_TASK_FAILED", res.ReasonCode);
            Assert.Equal("Completed 1/3 task(s); failed: Startup.Entry, Reward.Entry.", res.Message);
            Assert.Equal(4, multiSession.ExecutedEntries.Count);
            Assert.Equal("Startup.Entry", multiSession.ExecutedEntries[0]);
            Assert.Equal("Global.GoBackToHomePage", multiSession.ExecutedEntries[1]);
            Assert.Equal(recoveryOverrideJson, multiSession.ExecutedTaskCalls[1].OverrideJson);
            Assert.Equal("Combat.Entry", multiSession.ExecutedEntries[2]);
            Assert.Equal("Reward.Entry", multiSession.ExecutedEntries[3]);
            Assert.Equal(2, lifecycle.TaskBoundaryCalls.Count);
            Assert.True(events.Any(e => e.EventType == "maa.task_recovery" && e.ReasonCode == "TASK_RECOVERY"));
            Assert.True(events.Any(e => e.EventType == "maa.task_completed" && e.TaskIndex == 1));

            // Default MaaBackendOptions (TaskFailureRecoveryEntry == null) is game-agnostic and does NOT hardcode Global.GoBackToHomePage
            var noRecoverySession = new ScriptedMultiTaskMaaSession(entry => entry switch
            {
                "Startup.Entry" => new MaaNativeTaskResult(false, MaaStatus.Failed, "Startup failed"),
                "Combat.Entry" => new MaaNativeTaskResult(true, MaaStatus.Succeeded, "OK"),
                "Reward.Entry" => new MaaNativeTaskResult(true, MaaStatus.Succeeded, "OK"),
                _ => new MaaNativeTaskResult(true, MaaStatus.Succeeded, "OK")
            });
            var noRecLifecycle = new CapturingSessionLifecycle(sessionStore);
            var noRecBackend = new MaaExecutionBackend(
                options: new MaaBackendOptions(AssetsDirectory: assets, AgentMode: "disabled"),
                deviceProvider: new AdbDeviceProvider(env: new FakeAdbEnvironment(@"C:\mock\adb.exe"), runner: adbRunner),
                sessionFactory: new FakeMaaSessionFactory(new MaaRuntimeProbeResult(true, ws.Root, "MaaFramework.dll", null, [ws.Root]), noRecoverySession),
                adbPathResolver: () => @"C:\mock\adb.exe",
                sessionLifecycle: noRecLifecycle);
            var resNoRec = await noRecBackend.ExecuteAsync(
                new ExecutionContextInfo("run_multi_norec", commitment, ws.Root),
                CancellationToken.None);
            Assert.False(resNoRec.Succeeded);
            Assert.Equal(3, noRecoverySession.ExecutedEntries.Count);
            Assert.False(noRecoverySession.ExecutedEntries.Contains("Global.GoBackToHomePage"));
            Assert.Equal(2, noRecLifecycle.TaskBoundaryCalls.Count);
        });

        runner.Add("Haa.Engine.Maa: MaaPipelineHandlerAnalyzer includes TaskFailureRecoveryEntry only when Tasks.Count > 1", () =>
        {
            using var ws = new TempWorkspace();
            var bundle = Path.Combine(ws.Root, "bundle");
            var pipeDir = Path.Combine(bundle, "pipeline");
            Directory.CreateDirectory(pipeDir);
            File.WriteAllText(Path.Combine(pipeDir, "recovery_cov.json"), """
            {
              "Task.One": { "action": "DoNothing" },
              "Task.Two": { "action": "DoNothing" },
              "Global.GoBackToHomePage": {
                "action": { "type": "Custom", "param": { "custom_action": "GoBack" } },
                "on_error": ["Startup.BadEscalation"]
              },
              "Startup.BadEscalation": {
                "action": { "type": "Custom", "param": { "custom_action": "EscalatedAction" } }
              }
            }
            """);

            var reg = new MaaCustomHandlerRegistry();
            reg.RegisterAction(new StubAction("GoBack"));

            static CompiledTaskCommitment MakeTask(string entry) =>
                new(entry, null, entry, new Dictionary<string, string>(), "{}");

            // Single-task run: TaskFailureRecoveryEntry is NOT included
            var singleCov = MaaPipelineHandlerAnalyzer.Analyze(
                [bundle],
                [MakeTask("Task.One")],
                reg,
                taskFailureRecoveryEntry: "Global.GoBackToHomePage",
                taskFailureRecoveryPipelineOverride: "{\"Global.GoBackToHomePage\":{\"on_error\":[]}}");
            Assert.True(singleCov.IsComplete);
            Assert.False(singleCov.RequiredActions.Contains("GoBack"));

            // Multi-task run: TaskFailureRecoveryEntry IS included, and its pipeline override disables on_error escalation
            var multiCovOverride = MaaPipelineHandlerAnalyzer.Analyze(
                [bundle],
                [MakeTask("Task.One"), MakeTask("Task.Two")],
                reg,
                taskFailureRecoveryEntry: "Global.GoBackToHomePage",
                taskFailureRecoveryPipelineOverride: "{\"Global.GoBackToHomePage\":{\"on_error\":[]}}");
            Assert.True(multiCovOverride.IsComplete);
            Assert.True(multiCovOverride.RequiredActions.Contains("GoBack"));
            Assert.False(multiCovOverride.RequiredActions.Contains("EscalatedAction"));

            // Multi-task run without GoBack registered -> reports GoBack missing
            var emptyReg = new MaaCustomHandlerRegistry();
            var multiCovMissing = MaaPipelineHandlerAnalyzer.Analyze(
                [bundle],
                [MakeTask("Task.One"), MakeTask("Task.Two")],
                emptyReg,
                taskFailureRecoveryEntry: "Global.GoBackToHomePage",
                taskFailureRecoveryPipelineOverride: "{\"Global.GoBackToHomePage\":{\"on_error\":[]}}");
            Assert.False(multiCovMissing.IsComplete);
            Assert.True(multiCovMissing.MissingActions.Contains("GoBack"));
        });

        runner.AddAsync("Haa.Engine.Maa: AdbDeviceProvider retries once on empty/timeout and breaks on first online ADB path", async () =>
        {
            var env = new FakeAdbEnvironment(@"C:\adb1\adb.exe", @"C:\adb2\adb.exe");
            var callsByExe = new List<(string Exe, string Cmd)>();
            var pass = 0;
            var runnerMock = new FakeAdbCommandRunner
            {
                OnText = (exe, args) =>
                {
                    var cmd = string.Join(" ", args);
                    callsByExe.Add((exe, cmd));
                    if (cmd == "devices -l")
                    {
                        if (exe.Contains("adb1", StringComparison.OrdinalIgnoreCase))
                        {
                            pass++;
                            return pass == 1
                                ? new AdbTextCommandResult(-1, "", "timeout", true)
                                : new AdbTextCommandResult(0, "List of devices attached\n127.0.0.1:16384 device model:MuMu\n", "", false);
                        }
                        return new AdbTextCommandResult(0, "List of devices attached\n", "", false);
                    }
                    if (cmd.EndsWith("shell wm size", StringComparison.Ordinal))
                        return new AdbTextCommandResult(0, "Physical size: 1280x720\n", "", false);
                    return new AdbTextCommandResult(0, "", "", false);
                }
            };

            var provider = new AdbDeviceProvider(env: env, runner: runnerMock);
            var disc = await provider.DiscoverAsync();
            Assert.Equal(1, disc.Devices.Count);
            Assert.True(disc.Devices[0].Online);
            Assert.Equal("127.0.0.1:16384", disc.Devices[0].DeviceId);
            // Pass 1: adb1 (timeout) + adb2 (empty). Pass 2: adb1 (online) -> breaks before adb2!
            Assert.Equal(2, callsByExe.Count(c => c.Exe.Contains("adb1", StringComparison.OrdinalIgnoreCase) && c.Cmd == "devices -l"));
            Assert.Equal(1, callsByExe.Count(c => c.Exe.Contains("adb2", StringComparison.OrdinalIgnoreCase) && c.Cmd == "devices -l"));
        });

        runner.Add("Haa.Cli: ResolveRootDirectory and ResolveDefaultAssetsDirectory support game/interface.json", () =>
        {
            using var tmp = new TempWorkspace("haa_game_dir");
            var gameAssets = Path.Combine(tmp.Root, "game");
            Directory.CreateDirectory(gameAssets);
            File.WriteAllText(Path.Combine(gameAssets, "interface.json"), """{"interface_version":2,"task":[]}""");

            Assert.Equal(Path.GetFullPath(tmp.Root), global::Haa.Cli.Program.ResolveRootDirectory([], baseDirectoryOverride: tmp.Root, currentDirectoryOverride: Path.GetTempPath()));
            Assert.Equal(Path.GetFullPath(gameAssets), EngineRuntime.ResolveDefaultAssetsDirectory(tmp.Root));
            Assert.Equal(Path.GetFullPath(gameAssets), CliEngineClient.ResolveDefaultAssetsDirectory(tmp.Root));

            // When assets/interface.json is also present, assets/ takes precedence over game/
            var stdAssets = Path.Combine(tmp.Root, "assets");
            Directory.CreateDirectory(stdAssets);
            File.WriteAllText(Path.Combine(stdAssets, "interface.json"), """{"interface_version":2,"task":[]}""");
            Assert.Equal(Path.GetFullPath(stdAssets), EngineRuntime.ResolveDefaultAssetsDirectory(tmp.Root));
        });
    }

    private sealed class ScriptedMultiTaskMaaSession(Func<string, MaaNativeTaskResult> onTask) : IMaaNativeSession
    {
        public string FrameworkVersion => "v6.0.0-test";
        public bool IsConnected { get; private set; }
        public bool IsResourceLoaded { get; private set; }
        public bool IsTaskerInited => true;
        public bool IsAgentConnected => false;
        public event Action<MaaNativeEvent>? TaskerEvent;
        public List<string> ExecutedEntries { get; } = [];
        public List<(string Entry, string OverrideJson)> ExecutedTaskCalls { get; } = [];
        public void ConfigureGlobal(string logDir) { }
        public int RegisterCustomHandlers(MaaCustomHandlerRegistry registry) => registry.Count;
        public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct)
        {
            IsResourceLoaded = true;
            return Task.FromResult(true);
        }
        public Task<bool> ConnectControllerAsync(string adbPath, string deviceAddress, int displayShortSide, TimeSpan timeout, CancellationToken ct, string? agentBinaryPath = null)
        {
            IsConnected = true;
            return Task.FromResult(true);
        }
        public Task<MaaCapturedFrameInfo?> CaptureScreenAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult<MaaCapturedFrameInfo?>(null);
        public (int Width, int Height)? GetResolution() => (1280, 720);
        public string? GetDeviceUuid() => "fake-uuid";
        public string PrepareAgentClient(int timeoutMs, bool useTcp = true, string? preferredIdentifier = null) => "";
        public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(false);
        public void DisconnectAgent() { }
        public Task<MaaNativeTaskResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct)
        {
            ExecutedEntries.Add(entry);
            ExecutedTaskCalls.Add((entry, pipelineOverrideJson));
            TaskerEvent?.Invoke(new MaaNativeEvent("Task.Starting", "{}"));
            return Task.FromResult(onTask(entry));
        }
        public void PostStop() { }
        public void Dispose() { }
    }

    private sealed class DelayedTimeoutRecordingAdbRunner(
        Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<AdbTextCommandResult>> onText) : IAdbCommandRunner
    {
        public Task<AdbTextCommandResult> RunTextAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => onText(arguments, timeout, cancellationToken);

        public Task<AdbBinaryCommandResult> RunBinaryAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AdbBinaryCommandResult(0, [], "", false));
    }

    private static void AssertThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new Exception($"Expected exception of type {typeof(TException).Name} was not thrown.");
    }

    private sealed class FakeEmulatorAdbEnvironment(
        IReadOnlyList<string> adbPaths,
        IReadOnlyList<DiscoveredEmulatorInfo> emulators,
        Func<string, bool>? fileExists = null) : IAdbEnvironment
    {
        public bool FileExists(string path) => fileExists?.Invoke(path) ?? adbPaths.Contains(path, StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath) => adbPaths;
        public IReadOnlyList<DiscoveredEmulatorInfo> DiscoverEmulators(string? configuredAdbPath = null) => emulators;
    }

    private sealed class FakeEmulatorLauncher : IEmulatorLauncher
    {
        public bool Succeed { get; set; } = true;
        public List<(EmulatorKind Kind, int Index, string? Path)> Calls { get; } = [];

        public Task<EmulatorLaunchResult> LaunchAsync(
            EmulatorKind kind,
            int instanceIndex,
            string? emulatorPath = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add((kind, instanceIndex, emulatorPath));
            return Task.FromResult(new EmulatorLaunchResult(
                Started: Succeed,
                Kind: kind,
                InstanceIndex: instanceIndex,
                LauncherPath: emulatorPath,
                Message: Succeed ? $"Launched {kind} #{instanceIndex}." : $"Failed to launch {kind} #{instanceIndex}."));
        }
    }

    private sealed class StaticDeviceProvider(IReadOnlyList<DeviceInfo> devices) : IDeviceProvider
    {
        public Task<DeviceDiscoverResult> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DeviceDiscoverResult(devices, DateTimeOffset.UtcNow));

        public Task<ScreenCaptureResult> CaptureScreenAsync(string deviceId, string? reason = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScreenCaptureResult(false, "UNSUPPORTED", "Not used", deviceId, null, 0, 0, null, null, DateTimeOffset.UtcNow));
    }

    private static void WriteMinimalCombatPipeline(string assetsDir)
    {
        var pipeDir = Path.Combine(assetsDir, "resource", "base", "pipeline");
        Directory.CreateDirectory(pipeDir);
        File.WriteAllText(Path.Combine(pipeDir, "combat.json"), """
        {
          "Combat.Entry": {
            "recognition": { "type": "DirectHit" },
            "action": { "type": "DoNothing" }
          }
        }
        """);
    }

    private sealed class CapturingSessionLifecycle(NativeSessionStore inner) : IMaaRunSessionLifecycle
    {
        public BudgetV1Document? LastBudget { get; private set; }
        public string? LastBudgetFilePath { get; private set; }
        public string? LastSessionStateFilePath { get; private set; }
        public List<string> TaskBoundaryCalls { get; } = [];

        public void BeginRun(string sessionKey, string? sessionStateFilePath)
        {
            LastSessionStateFilePath = sessionStateFilePath;
            inner.BeginRun(sessionKey, sessionStateFilePath);
        }

        public void BeginRun(string sessionKey, string? sessionStateFilePath, BudgetV1Document? budget, string? budgetFilePath = null)
        {
            LastSessionStateFilePath = sessionStateFilePath;
            LastBudget = budget;
            LastBudgetFilePath = budgetFilePath;
            inner.BeginRun(sessionKey, sessionStateFilePath, budget, budgetFilePath);
        }

        public void OnTaskBoundary(string sessionKey)
        {
            TaskBoundaryCalls.Add(sessionKey);
            inner.OnTaskBoundary(sessionKey);
        }

        public void EndRun(string sessionKey) => inner.EndRun(sessionKey);
    }

    private sealed class DelegateCustomAction(string name, Func<IMaaActionContext, MaaActionParam, bool> run) : IMaaCustomAction
    {
        public string Name { get; } = name;
        public bool Run(IMaaActionContext context, MaaActionParam param) => run(context, param);
    }

    private sealed class DelegateCustomRecognizer(string name, Func<IMaaActionContext, MaaRecognitionParam, MaaRecognitionResult> analyze) : IMaaCustomRecognizer
    {
        public string Name { get; } = name;
        public MaaRecognitionResult Analyze(IMaaActionContext context, MaaRecognitionParam param) => analyze(context, param);
    }

    private sealed class StubAction(string name) : IMaaCustomAction
    {
        public string Name { get; } = name;
        public bool Run(IMaaActionContext context, MaaActionParam param) => true;
    }

    private sealed class StubRecognizer(string name) : IMaaCustomRecognizer
    {
        public string Name { get; } = name;
        public MaaRecognitionResult Analyze(IMaaActionContext context, MaaRecognitionParam param)
            => new(true, new MaaRect(0, 0, 10, 10), "{}");
    }

    private sealed class StubWave2Module : INativeHandlerModule
    {
        public string ModuleId => "wave2";
        public string Wave => "wave2";
        public IReadOnlyList<NativeHandlerDescriptor> Handlers { get; } =
        [
            new("MyReco", NativeHandlerKind.Recognizer, "wave2")
        ];

        public bool TryRegister(string handlerName, MaaCustomHandlerRegistry registry, NativeHandlerRegistrationContext context)
        {
            if (string.Equals(handlerName, "MyReco", StringComparison.Ordinal))
            {
                registry.RegisterRecognition(new StubRecognizer("MyReco"));
                return true;
            }
            return false;
        }
    }

    private sealed class MinimalWave1ActionContext : IMaaActionContext
    {
        public string SessionKey { get; set; } = "minimal-session";
        public bool IsStopping { get; set; }
        public bool RunTask(string entry, string pipelineOverrideJson = "{}") => true;
        public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}") => null;
        public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}") => true;
        public string? GetNodeDataJson(string nodeName) => null;
        public MaaBgrFrame? GetCachedImage() => null;
        public MaaBgrFrame? CaptureScreen() => null;
        public bool Click(int x, int y, int contact = 0, int pressure = 1) => true;
        public bool TouchDown(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchMove(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchUp(int contact) => true;
        public MaaRecognitionDetail? GetRecognitionDetail(long recoId) => null;
        public void SleepMs(int milliseconds) { }
    }

    private sealed class RecoDetailSpyActionContext(MaaRecognitionDetail? detail) : IMaaActionContext
    {
        public int GetRecognitionDetailCallCount { get; private set; }
        public string SessionKey { get; set; } = "reco-spy-session";
        public bool IsStopping { get; set; }
        public bool RunTask(string entry, string pipelineOverrideJson = "{}") => true;
        public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}") => null;
        public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}") => true;
        public string? GetNodeDataJson(string nodeName) => null;
        public MaaBgrFrame? GetCachedImage() => null;
        public MaaBgrFrame? CaptureScreen() => null;
        public bool Click(int x, int y, int contact = 0, int pressure = 1) => true;
        public bool TouchDown(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchMove(int contact, int x, int y, int pressure = 1) => true;
        public bool TouchUp(int contact) => true;
        public MaaRecognitionDetail? GetRecognitionDetail(long recoId)
        {
            GetRecognitionDetailCallCount++;
            return detail;
        }
        public void SleepMs(int milliseconds) { }
    }
}
