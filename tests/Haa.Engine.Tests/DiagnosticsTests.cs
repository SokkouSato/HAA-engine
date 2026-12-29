using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Cli;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;
using Haa.Engine.Maa;

namespace Haa.Engine.Tests;

public static class DiagnosticsTests
{
    private sealed class FakeAdbEnv(params string[] paths) : IAdbEnvironment
    {
        public bool FileExists(string path) => paths.Contains(path, StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> DiscoverCandidateAdbPaths(string? configuredAdbPath) => paths;
    }

    private sealed class FakeAdbRunner(Func<string, IReadOnlyList<string>, AdbTextCommandResult> onText) : IAdbCommandRunner
    {
        public Task<AdbTextCommandResult> RunTextAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(onText(executablePath, arguments));

        public Task<AdbBinaryCommandResult> RunBinaryAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AdbBinaryCommandResult(0, [], "", false));
    }

    public static void Register(TestRunner runner)
    {
        runner.AddAsync("Diagnostics: healthy report, degraded OUTCOME_UNKNOWN ledger, and custom backend probe callback", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

            // Write fresh HAA state.json
            var dataDir = Path.Combine(ws.Root, "data");
            Directory.CreateDirectory(dataDir);
            var stateJson = $$"""
            {
              "HAA": {
                "resources": {
                  "AP": { "value": 95, "upper_limit": 120, "last_updated": "{{now.AddMinutes(-2):O}}" }
                }
              }
            }
            """;
            File.WriteAllText(Path.Combine(dataDir, "state.json"), stateJson);

            await using var runtime = new EngineRuntime(
                ws.Root,
                assets,
                diagnosticProbeAsync: _ => Task.FromResult<IReadOnlyList<DiagnosticCheck>>(
                [
                    new DiagnosticCheck("backend.custom", "backend", "ok", "Custom probe ready.", "v6.0.0-mock")
                ]));

            runtime.Inventory.Import(new InventorySnapshotV1(
                SchemaVersion: 1,
                EventId: "diag-inv-1",
                CapturedAtUtc: now.AddMinutes(-1),
                Source: "diag-test",
                PlayerSpaceId: "p1",
                Scope: "full",
                Items: new Dictionary<string, InventoryItemEntry>
                {
                    ["101"] = new(5, "Coin", "mat", now.AddMinutes(-1))
                }), now);

            var healthy = await runtime.InspectDiagnosticsAsync(now);
            Assert.True(healthy.Ok);
            Assert.Equal("healthy", healthy.OverallStatus);
            Assert.Equal(runtime.InstallHash, healthy.InstallHash);
            Assert.Equal(PathHashing.BuildEnginePipeName(ws.Root), healthy.PipeName);
            Assert.True(healthy.CatalogLoaded);
            Assert.True(healthy.CatalogTaskCount >= 1);
            Assert.True(healthy.AppState.Exists);
            Assert.Equal(95, healthy.AppState.Ap!.Value);
            Assert.True(healthy.AppState.Ap.IsFresh);
            Assert.Equal(1, healthy.Inventory.TotalEventsApplied);
            Assert.True(healthy.Checks.Any(c => c.Id == "backend.custom" && c.Status == "ok"));

            // Simulate an interrupted DispatchMarked run -> restart -> OUTCOME_UNKNOWN -> degraded report
            var draft = new RunDraft(
                Tasks: [new TaskDraft("Combat.Entry", new Dictionary<string, OptionValue>
                {
                    ["choose_stage_AP"] = new() { Value = "stage.coin.n3" }
                })],
                Budget: new RunBudget(MaxSpentAp: 30, MaxRuns: 1));
            var preview = runtime.Coordinator.Preview(draft);
            Assert.True(preview.Ok);

            var created = runtime.Ledger.TryCreateIdempotent("diag-crash-1", preview.Commitment!, now);
            Assert.True(created.Created);
            Assert.NotNull(runtime.Ledger.TryMarkDispatched(created.Record!.IntentId, now));
            await runtime.DisposeAsync();

            await using var restarted = new EngineRuntime(ws.Root, assets);
            var degraded = await restarted.InspectDiagnosticsAsync(now.AddSeconds(5));
            Assert.True(degraded.Ok);
            Assert.Equal("degraded", degraded.OverallStatus);
            Assert.Equal(1, degraded.Ledger.OutcomeUnknownCount);
            Assert.Equal(1, degraded.Ledger.RecentTerminalReceipts.Count);
            Assert.Equal(RunState.OutcomeUnknown, degraded.Ledger.RecentTerminalReceipts[0].TerminalState);
            Assert.True(degraded.Ledger.RecentErrorEvents.Any(e => e.ReasonCode == "OUTCOME_UNKNOWN"));
        });

        runner.AddAsync("Diagnostics: MaaRuntimeLocator.ProbeRuntime safe missing-DLL probe, MaaDiagnosticsProvider, and Android 9 dumpsys fallback", async () =>
        {
            using var ws = new TempWorkspace();
            var runnerMock = new FakeAdbRunner((_, args) =>
            {
                var cmd = string.Join(" ", args);
                if (cmd == "devices -l")
                    return new AdbTextCommandResult(0, "List of devices attached\nemulator-5554 device model:LDPlayer9\n", "", false);
                if (cmd.Contains("dumpsys window displays", StringComparison.Ordinal))
                    return new AdbTextCommandResult(0, "WINDOW MANAGER DISPLAY CONTENTS (empty focus on Android 9)\n", "", false);
                if (cmd.Contains("dumpsys window windows", StringComparison.Ordinal))
                    return new AdbTextCommandResult(0, "  mCurrentFocus=Window{999 u0 jp.co.lifewonders.housamo/.AccountTransferAuthActivity}\n", "", false);
                return new AdbTextCommandResult(0, "", "", false);
            });

            // 1. ProbeRuntimeAsync against nonexistent Maa dir does NOT throw and still detects ADB device
            var probe = await MaaRuntimeLocator.ProbeRuntimeAsync(
                maaRoot: Path.Combine(ws.Root, "missing-maa"),
                adbPath: @"C:\mock\adb.exe",
                workspaceRoot: ws.Root,
                adbRunner: runnerMock,
                adbEnv: new FakeAdbEnv(@"C:\mock\adb.exe"));

            Assert.False(probe.Found);
            Assert.False(probe.NativeLibraryLoaded);
            Assert.True(probe.AdbFound);
            Assert.Equal(1, probe.OnlineDeviceCount);
            Assert.Equal("emulator-5554", probe.OnlineDeviceIds![0]);

            var checks = MaaDiagnosticsProvider.BuildChecksFromProbe(probe);
            Assert.Equal("warn", checks.Single(c => c.Id == "maa.runtime").Status);
            Assert.Equal("ok", checks.Single(c => c.Id == "maa.adb").Status);
            Assert.Equal("ok", checks.Single(c => c.Id == "maa.devices").Status);

            // 2. Loaded probe builds ok check with MaaVersion
            var loadedChecks = MaaDiagnosticsProvider.BuildChecksFromProbe(new MaaRuntimeProbeResult(
                Found: true,
                RuntimeDirectory: ws.Root,
                FrameworkLibraryPath: Path.Combine(ws.Root, "MaaFramework.dll"),
                AgentClientLibraryPath: Path.Combine(ws.Root, "MaaAgentClient.dll"),
                SearchedDirectories: [ws.Root],
                NativeLibraryLoaded: true,
                MaaVersion: "v6.0.0",
                AdbPath: @"C:\mock\adb.exe",
                AdbFound: true,
                OnlineDeviceCount: 1,
                OnlineDeviceIds: ["emulator-5554"]));
            var runtimeChk = loadedChecks.Single(c => c.Id == "maa.runtime");
            Assert.Equal("ok", runtimeChk.Status);
            Assert.Contains("MaaVersion=v6.0.0", runtimeChk.Message);

            // 3. Android 9 dumpsys window windows fallback enforces AUTH_SCREEN_BLOCKED
            var adbProvider = new AdbDeviceProvider(
                env: new FakeAdbEnv(@"C:\mock\adb.exe"),
                runner: runnerMock);
            var cap = await adbProvider.CaptureScreenAsync("emulator-5554", "inspect");
            Assert.False(cap.Ok);
            Assert.Equal("AUTH_SCREEN_BLOCKED", cap.ErrorCode);
        });

        runner.AddAsync("Diagnostics: IPC diagnose.inspect, CLI haa doctor, and MCP haa_diagnose_inspect in --read-only mode", async () =>
        {
            using var ws = new TempWorkspace();
            var assets = CatalogAndCompilerTests.CreateSyntheticAssets(ws.Root);
            await using var runtime = new EngineRuntime(ws.Root, assets);
            var pipeName = PathHashing.BuildEnginePipeName(ws.Root);
            await using var server = new EnginePipeServer(runtime, pipeName);
            server.Start();

            // 1. IPC diagnose.inspect
            var ipcClient = new EnginePipeClient(pipeName, TimeSpan.FromSeconds(5));
            var ipcReport = await ipcClient.InspectDiagnosticsAsync();
            Assert.True(ipcReport.Ok);
            Assert.Equal(runtime.InstallHash, ipcReport.InstallHash);
            Assert.True(ipcReport.CatalogLoaded);

            // 2. MCP haa_diagnose_inspect under --read-only
            await using var cliClient = CliEngineClient.FromLocalRuntime(runtime);
            using var log = new StringWriter();
            var mcp = new McpServer(cliClient, PermissionPolicy.ReadOnly, log);
            using var input = new StringReader(
                """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"haa_diagnose_inspect","arguments":{}}}""" + "\n");
            using var output = new StringWriter();
            await mcp.RunAsync(input, output);
            var resp = JsonNode.Parse(output.ToString().Trim())!.AsObject();
            var result = resp["result"]!.AsObject();
            Assert.False(result["isError"]!.GetValue<bool>());
            Assert.True(result["structuredContent"]!["ok"]!.GetValue<bool>());
            Assert.Equal(runtime.InstallHash, result["structuredContent"]!["installHash"]!.GetValue<string>());

            // 3. CLI `haa doctor` (both dry-run and --backend maa emit native_agent.handlers + native_agent.tiny_ocr)
            var prevOut = Console.Out;
            try
            {
                using var sw = new StringWriter();
                Console.SetOut(sw);
                var exitCode = await Haa.Cli.Program.Main(["doctor", "--root", ws.Root, "--assets", assets, "--standalone"]);
                Assert.Equal(0, exitCode);
                var parsed = JsonSerializer.Deserialize(sw.ToString(), EngineJsonContext.Default.DiagnosticReport);
                Assert.NotNull(parsed);
                Assert.True(parsed!.Ok);
                Assert.True(parsed.CatalogLoaded);
                Assert.True(parsed.Checks.Any(c => c.Id == "native_agent.handlers"), "dry-run doctor must emit native_agent.handlers.");
                Assert.True(parsed.Checks.Any(c => c.Id == "native_agent.tiny_ocr"), "dry-run doctor must emit native_agent.tiny_ocr.");

                using var swMaa = new StringWriter();
                Console.SetOut(swMaa);
                var maaExitCode = await Haa.Cli.Program.Main(["doctor", "--root", ws.Root, "--assets", assets, "--standalone", "--backend", "maa"]);
                Assert.Equal(0, maaExitCode);
                var parsedMaa = JsonSerializer.Deserialize(swMaa.ToString(), EngineJsonContext.Default.DiagnosticReport);
                Assert.NotNull(parsedMaa);
                Assert.True(parsedMaa!.Ok);
                Assert.True(parsedMaa.Checks.Any(c => c.Id == "maa.runtime"), "maa doctor must emit maa.runtime.");
                Assert.True(parsedMaa.Checks.Any(c => c.Id == "native_agent.handlers"), "maa doctor must emit native_agent.handlers.");
                Assert.True(parsedMaa.Checks.Any(c => c.Id == "native_agent.tiny_ocr"), "maa doctor must emit native_agent.tiny_ocr.");
            }
            finally
            {
                Console.SetOut(prevOut);
            }
        });
    }
}
