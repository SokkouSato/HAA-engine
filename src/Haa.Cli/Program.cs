using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;
using Haa.Engine.Maa;
using Haa.Engine.Planner;

namespace Haa.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].Trim().ToLowerInvariant();
        var rest = args.Skip(1).ToArray();

        try
        {
            return cmd switch
            {
                "version" => RunVersion(),
                "serve" => await RunServeAsync(rest),
                "mcp" => await RunMcpAsync(rest),
                "rpc-stdio" => await RunRpcStdioAsync(rest),
                "catalog" => await RunCatalogAsync(rest),
                "state" => await RunStateAsync(rest),
                "preview" => await RunPreviewAsync(rest),
                "submit" => await RunSubmitAsync(rest),
                "cancel" => await RunCancelAsync(rest),
                "events" => await RunEventsAsync(rest),
                "inventory" => await RunInventoryAsync(rest),
                "doctor" => await RunDoctorAsync(rest),
                "maa-probe" => await RunMaaProbeAsync(rest),
                "plan" => await RunPlanAsync(rest),
                _ => Fail($"Unknown command '{cmd}'. Run 'haa --help' for usage.")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[haa] Error: {ex.Message}");
            return 1;
        }
    }

    private static int RunVersion()
    {
        Console.WriteLine($"haa-engine {EngineBuildInfo.Version}");
        return 0;
    }

    public static string ResolveRootDirectory(string[] args, string? baseDirectoryOverride = null, string? currentDirectoryOverride = null)
    {
        var explicitRoot = GetOption(args, "--root");
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return Path.GetFullPath(explicitRoot);

        var baseDir = string.IsNullOrWhiteSpace(baseDirectoryOverride)
            ? AppContext.BaseDirectory
            : baseDirectoryOverride;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            if (File.Exists(Path.Combine(baseDir, "assets", "interface.json")) ||
                File.Exists(Path.Combine(baseDir, "game", "interface.json")) ||
                File.Exists(Path.Combine(baseDir, "data", "config.json")) ||
                Directory.Exists(Path.Combine(baseDir, "data", "execution")))
            {
                return Path.GetFullPath(baseDir);
            }
        }

        return Path.GetFullPath(string.IsNullOrWhiteSpace(currentDirectoryOverride)
            ? Environment.CurrentDirectory
            : currentDirectoryOverride);
    }

    private sealed class SignalCancellationScope : IDisposable
    {
        public CancellationTokenSource Cts { get; } = new();
        private readonly ConsoleCancelEventHandler _cancelHandler;
        private readonly PosixSignalRegistration? _sigTerm;
        private readonly PosixSignalRegistration? _sigInt;

        public SignalCancellationScope()
        {
            _cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                TryCancel();
            };
            Console.CancelKeyPress += _cancelHandler;

            try
            {
                _sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    TryCancel();
                });
            }
            catch
            {
                // Unsupported on this platform/host.
            }

            try
            {
                _sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
                {
                    ctx.Cancel = true;
                    TryCancel();
                });
            }
            catch
            {
                // Unsupported on this platform/host.
            }
        }

        private void TryCancel()
        {
            try { Cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= _cancelHandler;
            try { _sigTerm?.Dispose(); } catch { }
            try { _sigInt?.Dispose(); } catch { }
            Cts.Dispose();
        }
    }

    private static async Task<int> RunServeAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipeName = GetOption(args, "--pipe");
        var demoDevices = HasFlag(args, "--demo-devices");
        var backendMode = CliEngineClient.NormalizeBackendMode(GetOption(args, "--backend"));
        var maaOptions = ReadMaaOptions(args, assets);

        await using var runtime = CliEngineClient.CreateRuntime(
            rootDirectory: root,
            assetsDirectory: assets,
            includeDemoDevices: demoDevices,
            backendMode: backendMode,
            maaOptions: maaOptions);
        await using var server = new EnginePipeServer(runtime, pipeName);
        server.Start();

        Console.WriteLine($"READY {server.PipeName}");
        Console.Out.Flush();
        Console.Error.WriteLine(
            $"[haa-serve] Listening on pipe '{server.PipeName}' (root='{runtime.RootDirectory}', backend='{backendMode}').");

        using var signals = new SignalCancellationScope();

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, signals.Cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }

        Console.Error.WriteLine("[haa-serve] Shutting down.");
        return 0;
    }

    private static async Task<int> RunMcpAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipeName = GetOption(args, "--pipe");
        var standaloneOnly = HasFlag(args, "--standalone");
        var demoDevices = HasFlag(args, "--demo-devices");
        var compactSchemas = HasFlag(args, "--compact-schemas");
        var backendMode = CliEngineClient.NormalizeBackendMode(GetOption(args, "--backend"));
        var explicitBackend = HasOption(args, "--backend");
        var maaOptions = ReadMaaOptions(args, assets);

        // Explicit --read-only ALWAYS overrides --allow-run / --allow-config-write / --allow-screen.
        var policy = PermissionPolicy.FromCliArgs(args);

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(
            rootDirectory: root,
            assetsDirectory: assets,
            pipeName: pipeName,
            preferPipe: !standaloneOnly,
            includeDemoDevices: demoDevices,
            backendMode: backendMode,
            maaOptions: maaOptions,
            enableExecutionHost: policy.AllowRun,
            requireBackendMatch: explicitBackend);

        Console.Error.WriteLine(
            $"[haa-mcp] Ready (mode={client.TransportMode}, backend={client.BackendMode}, compact={compactSchemas}, allowRun={policy.AllowRun}, allowConfigWrite={policy.AllowConfigWrite}, allowScreen={policy.AllowScreen}).");

        using var signals = new SignalCancellationScope();
        var server = new McpServer(client, policy, Console.Error, compactSchemas: compactSchemas);
        await server.RunAsync(Console.In, Console.Out, signals.Cts.Token);
        return 0;
    }

    private static async Task<int> RunRpcStdioAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipeName = GetOption(args, "--pipe");
        var standaloneOnly = HasFlag(args, "--standalone");
        var demoDevices = HasFlag(args, "--demo-devices");
        var backendMode = CliEngineClient.NormalizeBackendMode(GetOption(args, "--backend"));
        var explicitBackend = HasOption(args, "--backend");
        var maaOptions = ReadMaaOptions(args, assets);
        var policy = PermissionPolicy.FromCliArgs(args);

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(
            rootDirectory: root,
            assetsDirectory: assets,
            pipeName: pipeName,
            preferPipe: !standaloneOnly,
            includeDemoDevices: demoDevices,
            backendMode: backendMode,
            maaOptions: maaOptions,
            enableExecutionHost: policy.AllowRun,
            requireBackendMatch: explicitBackend);

        Console.Error.WriteLine(
            $"[haa-rpc-stdio] Ready (mode={client.TransportMode}, backend={client.BackendMode}, allowRun={policy.AllowRun}, allowConfigWrite={policy.AllowConfigWrite}, allowScreen={policy.AllowScreen}).");

        using var signals = new SignalCancellationScope();
        var server = new StdioRpcServer(client, policy, Console.Error);
        await server.RunAsync(Console.In, Console.Out, signals.Cts.Token);
        return 0;
    }

    private static async Task<int> RunCatalogAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");
        var lang = GetOption(args, "--lang") ?? "zh_cn";
        var taskEntry = GetOption(args, "--task");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe, enableExecutionHost: false);
        var res = CatalogSubsetFilter.FilterByTask(await client.DescribeCatalogAsync(lang), taskEntry);
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.CatalogDescribeResult));
        return 0;
    }

    private static async Task<int> RunStateAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe, enableExecutionHost: false);
        var res = await client.GetStateSnapshotAsync();
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.EngineStateSnapshot));
        return 0;
    }

    private static async Task<int> RunPreviewAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");
        var draftFile = GetOption(args, "--draft");
        if (string.IsNullOrWhiteSpace(draftFile) || !File.Exists(draftFile))
            return Fail("--draft <path> pointing to a JSON RunDraft file is required.");

        var draft = JsonSerializer.Deserialize(File.ReadAllText(draftFile, Encoding.UTF8), EngineJsonContext.Default.RunDraft);
        if (draft is null)
            return Fail("Failed to parse RunDraft JSON.");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe, enableExecutionHost: false);
        var res = await client.PreviewAsync(draft);
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.RunPreviewResult));
        return res.Ok ? 0 : 2;
    }

    private static async Task<int> RunSubmitAsync(string[] args)
    {
        if (PermissionPolicy.HasExplicitReadOnly(args))
        {
            var denied = new RunSubmitResult(
                Ok: false,
                ErrorCode: "PERMISSION_DENIED",
                Message: "Command 'haa submit' is blocked by explicit --read-only flag (overrides --allow-run).",
                IntentId: null,
                State: null,
                IdempotentReplay: false,
                ContentDigest: null,
                CreatedAtUtc: null);
            Console.WriteLine(JsonSerializer.Serialize(denied, EngineJsonContext.Default.RunSubmitResult));
            return 2;
        }

        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");
        var digest = GetOption(args, "--digest");
        var key = GetOption(args, "--key");
        var waitFlag = HasFlag(args, "--wait");
        var standaloneOnly = HasFlag(args, "--standalone");
        var backendMode = CliEngineClient.NormalizeBackendMode(GetOption(args, "--backend"));
        var explicitBackend = HasOption(args, "--backend");
        var maaOptions = ReadMaaOptions(args, assets);
        if (string.IsNullOrWhiteSpace(digest) || string.IsNullOrWhiteSpace(key))
            return Fail("--digest <sha256> and --key <idempotencyKey> are required.");

        TimeSpan? waitTimeout = null;
        var timeoutRaw = GetOption(args, "--timeout");
        if (!string.IsNullOrWhiteSpace(timeoutRaw))
        {
            if (!double.TryParse(timeoutRaw, CultureInfo.InvariantCulture, out var timeoutSeconds) ||
                double.IsNaN(timeoutSeconds) ||
                double.IsInfinity(timeoutSeconds) ||
                timeoutSeconds <= 0)
            {
                return Fail($"Invalid --timeout value '{timeoutRaw}'. Expected a positive number of seconds.");
            }
            waitTimeout = TimeSpan.FromSeconds(timeoutSeconds);
        }

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(
            rootDirectory: root,
            assetsDirectory: assets,
            pipeName: pipe,
            preferPipe: !standaloneOnly,
            backendMode: backendMode,
            maaOptions: maaOptions,
            requireBackendMatch: explicitBackend);
        var res = await client.SubmitAsync(new RunSubmitRequest(digest, key, "cli"));
        if (!res.Ok || string.IsNullOrWhiteSpace(res.IntentId))
        {
            Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.RunSubmitResult));
            return 2;
        }

        var shouldWait = !client.IsAttachedToPipe || waitFlag;
        if (!shouldWait)
        {
            Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.RunSubmitResult));
            return 0;
        }

        if (res.State is { } initialState && initialState.IsTerminal())
        {
            var isFailureState = initialState is RunState.Failed or RunState.OutcomeUnknown;
            var replayOut = isFailureState
                ? res with
                {
                    Ok = false,
                    ErrorCode = initialState == RunState.OutcomeUnknown ? "OUTCOME_UNKNOWN" : "RUN_FAILED"
                }
                : res;
            Console.WriteLine(JsonSerializer.Serialize(replayOut, EngineJsonContext.Default.RunSubmitResult));
            return isFailureState ? 2 : 0;
        }

        using var interruptCts = new CancellationTokenSource();
        using var forceInterruptCts = new CancellationTokenSource();
        var interruptCount = 0;
        void OnInterrupt()
        {
            if (Interlocked.Increment(ref interruptCount) == 1)
            {
                Console.Error.WriteLine("[haa-submit] Interrupt received; requesting graceful cancellation...");
                try { interruptCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            else
            {
                Console.Error.WriteLine("[haa-submit] Second interrupt received; requesting force stop...");
                try { forceInterruptCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        ConsoleCancelEventHandler onCancelKeyPress = (_, e) =>
        {
            e.Cancel = true;
            OnInterrupt();
        };

        Console.CancelKeyPress += onCancelKeyPress;
        PosixSignalRegistration? sigTerm = null;
        try
        {
            sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                OnInterrupt();
            });
        }
        catch
        {
            // Unsupported on this platform/host.
        }

        SubmitWaitOutcome waitOutcome;
        try
        {
            waitOutcome = await client.WaitForTerminalWithGracefulCancelAsync(
                res.IntentId,
                timeout: waitTimeout,
                cancelOnInterrupt: !client.IsAttachedToPipe,
                cancelOnTimeout: !client.IsAttachedToPipe,
                interruptToken: interruptCts.Token,
                forceInterruptToken: forceInterruptCts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onCancelKeyPress;
            try { sigTerm?.Dispose(); } catch { }
        }

        var (finalResult, exitCode) = BuildSubmitWaitOutput(res, waitOutcome, waitTimeout);
        Console.WriteLine(JsonSerializer.Serialize(finalResult, EngineJsonContext.Default.RunSubmitResult));
        return exitCode;
    }

    public static (RunSubmitResult Result, int ExitCode) BuildSubmitWaitOutput(
        RunSubmitResult initialSubmit,
        SubmitWaitOutcome waitOutcome,
        TimeSpan? waitTimeout)
    {
        var finalState = waitOutcome.Intent?.State ?? initialSubmit.State;
        var receipt = waitOutcome.Intent?.Receipt;

        if (waitOutcome.TimedOut)
        {
            var timeoutSuffix = waitTimeout.HasValue
                ? $" after {waitTimeout.Value.TotalSeconds:0.###}s"
                : "";
            var timedOutResult = initialSubmit with
            {
                Ok = false,
                ErrorCode = "WAIT_TIMEOUT",
                Message = $"Timed out waiting for run intent '{initialSubmit.IntentId}'{timeoutSuffix} (state={finalState}).",
                State = finalState
            };
            return (timedOutResult, 2);
        }

        if (waitOutcome.Interrupted)
        {
            var interruptedResult = initialSubmit with
            {
                Ok = false,
                ErrorCode = "WAIT_INTERRUPTED",
                Message = receipt?.Message ?? $"Interrupted while waiting for run intent '{initialSubmit.IntentId}' (state={finalState}).",
                State = finalState
            };
            return (interruptedResult, 130);
        }

        if (finalState is RunState.Failed or RunState.OutcomeUnknown)
        {
            var failedResult = initialSubmit with
            {
                Ok = false,
                ErrorCode = receipt?.ReasonCode ?? (finalState == RunState.OutcomeUnknown ? "OUTCOME_UNKNOWN" : "RUN_FAILED"),
                Message = receipt?.Message ?? initialSubmit.Message,
                State = finalState
            };
            return (failedResult, 2);
        }

        var okResult = initialSubmit with
        {
            Ok = true,
            ErrorCode = null,
            Message = receipt?.Message ?? initialSubmit.Message,
            State = finalState
        };
        return (okResult, 0);
    }

    private static async Task<int> RunCancelAsync(string[] args)
    {
        if (PermissionPolicy.HasExplicitReadOnly(args))
        {
            var denied = new RunCancelResult(
                Ok: false,
                ErrorCode: "PERMISSION_DENIED",
                Message: "Command 'haa cancel' is blocked by explicit --read-only flag (overrides --allow-run).",
                IntentId: GetOption(args, "--intent"),
                State: null,
                ForceRequested: HasFlag(args, "--force"));
            Console.WriteLine(JsonSerializer.Serialize(denied, EngineJsonContext.Default.RunCancelResult));
            return 2;
        }

        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");
        var intentId = GetOption(args, "--intent");
        var force = HasFlag(args, "--force");
        if (string.IsNullOrWhiteSpace(intentId))
            return Fail("--intent <intentId> is required.");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe, enableExecutionHost: false);
        var res = await client.CancelAsync(new RunCancelRequest(intentId, force));
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.RunCancelResult));
        return res.Ok ? 0 : 2;
    }

    private static async Task<int> RunEventsAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");
        long.TryParse(GetOption(args, "--after"), out var afterSeq);
        var limit = int.TryParse(GetOption(args, "--limit"), out var parsedLimit) ? parsedLimit : 100;
        var waitMs = int.TryParse(GetOption(args, "--wait-ms"), out var parsedWaitMs) ? Math.Clamp(parsedWaitMs, 0, 30_000) : 0;
        var intentId = GetOption(args, "--intent");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe, enableExecutionHost: false);
        var res = await client.ReadEventsAsync(new EventsReadRequest(afterSeq, limit, intentId, waitMs));
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.EventsReadResult));
        return 0;
    }

    private static async Task<int> RunInventoryAsync(string[] args)
    {
        if (args.Length == 0)
            return Fail("Usage: haa inventory <import|query> [options]");

        var sub = args[0].Trim().ToLowerInvariant();
        var rest = args.Skip(1).ToArray();

        return sub switch
        {
            "import" => await RunInventoryImportAsync(rest),
            "query" => await RunInventoryQueryAsync(rest),
            _ => Fail("Usage: haa inventory <import|query> [options]")
        };
    }

    private static async Task<int> RunInventoryImportAsync(string[] args)
    {
        if (PermissionPolicy.HasExplicitReadOnly(args))
        {
            var denied = new InventoryImportResult(
                Ok: false,
                ErrorCode: "PERMISSION_DENIED",
                Message: "Command 'haa inventory import' is blocked by explicit --read-only flag (overrides --allow-config-write).",
                EventId: null,
                PlayerSpaceId: null,
                Scope: null,
                Duplicate: false,
                AppliedCount: 0,
                SkippedStaleCount: 0,
                PrunedCount: 0,
                TotalItems: 0,
                TotalCharacters: 0,
                TotalArCards: 0);
            Console.WriteLine(JsonSerializer.Serialize(denied, EngineJsonContext.Default.InventoryImportResult));
            return 2;
        }

        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");
        var file = GetOption(args, "--file");
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return Fail("--file <snapshot.json> is required.");

        var snap = JsonSerializer.Deserialize(File.ReadAllText(file, Encoding.UTF8), EngineJsonContext.Default.InventorySnapshotV1);
        if (snap is null)
            return Fail("Failed to parse haa.inventory.v1 JSON.");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe, enableExecutionHost: false);
        var res = await client.ImportInventoryAsync(snap);
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.InventoryImportResult));
        return res.Ok ? 0 : 2;
    }

    private static async Task<int> RunInventoryQueryAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");

        var playerSpaceId = GetOption(args, "--player-space") ?? GetOption(args, "--space");
        var itemId = GetOption(args, "--item-id");
        var nameContains = GetOption(args, "--name-contains");
        var category = GetOption(args, "--category");
        var cardId = GetOption(args, "--card-id");
        var arId = GetOption(args, "--ar-id");

        int? minQuantity = null;
        var minQtyRaw = GetOption(args, "--min-quantity");
        if (!string.IsNullOrWhiteSpace(minQtyRaw))
        {
            if (!int.TryParse(minQtyRaw, out var parsedMin))
                return Fail($"Invalid --min-quantity value '{minQtyRaw}'.");
            minQuantity = parsedMin;
        }

        var limit = 200;
        var limitRaw = GetOption(args, "--limit");
        if (!string.IsNullOrWhiteSpace(limitRaw))
        {
            if (!int.TryParse(limitRaw, out var parsedLimit))
                return Fail($"Invalid --limit value '{limitRaw}'.");
            limit = parsedLimit;
        }

        var includeResources = ResolveBoolOption(args, "--include-resources", "--no-resources", defaultValue: true);
        var includeItems = ResolveBoolOption(args, "--include-items", "--no-items", defaultValue: true);
        var includeCharacters = ResolveBoolOption(args, "--include-characters", "--no-characters", defaultValue: true);
        var includeArCards = ResolveBoolOption(args, "--include-ar-cards", "--no-ar-cards", defaultValue: true);

        var req = new InventoryQueryRequest(
            PlayerSpaceId: playerSpaceId,
            ItemId: itemId,
            NameContains: nameContains,
            Category: category,
            MinQuantity: minQuantity,
            CardId: cardId,
            ArId: arId,
            IncludeResources: includeResources,
            IncludeItems: includeItems,
            IncludeCharacters: includeCharacters,
            IncludeArCards: includeArCards,
            Limit: limit);

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe, enableExecutionHost: false);
        var res = await client.QueryInventoryAsync(req);
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.InventoryQueryResult));
        return res.Ok ? 0 : 2;
    }

    private static async Task<int> RunDoctorAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");
        var standaloneOnly = HasFlag(args, "--standalone");
        var demoDevices = HasFlag(args, "--demo-devices");
        var backendMode = CliEngineClient.NormalizeBackendMode(GetOption(args, "--backend"));
        var explicitBackend = HasOption(args, "--backend");
        var maaOptions = ReadMaaOptions(args, assets);

        var nativeHandlersSpecified = !string.IsNullOrWhiteSpace(GetOption(args, "--native-handlers"));

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(
            rootDirectory: root,
            assetsDirectory: assets,
            pipeName: pipe,
            preferPipe: !standaloneOnly && (!string.IsNullOrWhiteSpace(pipe) || (!nativeHandlersSpecified && string.Equals(backendMode, "dry-run", StringComparison.Ordinal))),
            includeDemoDevices: demoDevices,
            backendMode: backendMode,
            maaOptions: maaOptions,
            enableExecutionHost: false,
            requireBackendMatch: explicitBackend);

        var report = await client.InspectDiagnosticsAsync();
        Console.WriteLine(JsonSerializer.Serialize(report, EngineJsonContext.Default.DiagnosticReport));
        return report.Ok ? 0 : 2;
    }

    private static async Task<int> RunMaaProbeAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var maaDir = GetOption(args, "--maa-dir") ?? GetOption(args, "--maa-root");
        var adbPath = GetOption(args, "--adb-path") ?? GetOption(args, "--adb");
        var deviceId = GetOption(args, "--device");
        var lang = GetOption(args, "--lang");
        var resourceName = GetOption(args, "--resource");
        var probeAgent = HasFlag(args, "--probe-agent");
        var shortSide = TryGetIntOption(args, "--display-short-side", out var parsedShortSide)
            ? parsedShortSide
            : 720;
        var emulatorIndex = ReadOptionalNonNegativeIntOption(args, "--emulator-index");
        var bootTimeoutSeconds = ReadOptionalPositiveIntOption(args, "--boot-timeout-seconds");

        var probeService = new MaaLiveProbeService();
        var result = await probeService.ProbeAsync(new MaaLiveProbeOptions(
            WorkspaceRoot: root,
            MaaRuntimeDirectory: maaDir,
            AssetsDirectory: assets,
            AdbPath: adbPath,
            DeviceId: deviceId,
            LanguageCode: lang,
            ResourceName: resourceName,
            DisplayShortSide: shortSide,
            ProbeAgentClient: probeAgent,
            ScreencapMethods: GetOption(args, "--screencap-methods"),
            InputMethods: GetOption(args, "--input-methods"),
            EmulatorType: GetOption(args, "--emulator-type"),
            EmulatorPath: GetOption(args, "--emulator-path"),
            EmulatorIndex: emulatorIndex,
            ControllerConfig: GetOption(args, "--controller-config"),
            NoEmulatorExtras: HasFlag(args, "--no-emulator-extras"),
            AutoLaunchEmulator: HasFlag(args, "--auto-launch-emulator"),
            WaitForDevice: HasFlag(args, "--wait-for-device"),
            AdbConnectTarget: GetOption(args, "--adb-connect-target"),
            BootTimeout: bootTimeoutSeconds is { } s ? TimeSpan.FromSeconds(s) : null));

        Console.WriteLine(JsonSerializer.Serialize(result, MaaProbeJsonContext.Default.MaaLiveProbeResult));
        return result.Ok ? 0 : 2;
    }

    private static async Task<int> RunPlanAsync(string[] args)
    {
        if (args.Length == 0)
            return Fail("Usage: haa plan ap [options]");

        var sub = args[0].Trim().ToLowerInvariant();
        var rest = args.Skip(1).ToArray();
        return sub switch
        {
            "ap" => await RunPlanApAsync(rest),
            _ => Fail("Usage: haa plan ap [options]")
        };
    }

    private static async Task<int> RunPlanApAsync(string[] args)
    {
        var root = ResolveRootDirectory(args);
        var assets = GetOption(args, "--assets") ?? GetOption(args, "--assets-root");
        var pipe = GetOption(args, "--pipe");
        var standaloneOnly = HasFlag(args, "--standalone");
        var requestFile = GetOption(args, "--request");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(
            rootDirectory: root,
            assetsDirectory: assets,
            pipeName: pipe,
            preferPipe: !standaloneOnly,
            enableExecutionHost: false);

        ApPlanResult result;
        if (!string.IsNullOrWhiteSpace(requestFile))
        {
            if (!File.Exists(requestFile))
                return Fail($"Plan request file not found: '{requestFile}'.");
            var obj = JsonNode.Parse(File.ReadAllText(requestFile, Encoding.UTF8)) as JsonObject;
            if (obj is null)
                return Fail("Failed to parse ApPlanRequest JSON object.");
            result = await ApPlanFacade.PlanFromJsonAsync(client, obj);
        }
        else
        {
            var hasCurrentAp = TryGetIntOption(args, "--current-ap", out var currentAp);
            var hasMaxAp = TryGetIntOption(args, "--max-ap", out var maxAp);
            TryGetIntOption(args, "--target-remaining-ap", out var targetRemainingAp);
            TryGetIntOption(args, "--horizon-minutes", out var horizonMinutes);
            int? targetSpendAp = TryGetIntOption(args, "--target-spend-ap", out var parsedTargetSpend)
                ? parsedTargetSpend
                : null;
            var miniPotionAp = TryGetIntOption(args, "--mini-potion-ap", out var parsedMiniAp)
                ? parsedMiniAp
                : ApRegenCalculator.DefaultMiniPotionAp;

            DateTimeOffset? observedAtUtc = null;
            var obsRaw = GetOption(args, "--observed-at");
            var hasObservedAt = false;
            if (!string.IsNullOrWhiteSpace(obsRaw))
            {
                if (!DateTimeOffset.TryParse(obsRaw, out var parsedObs))
                    return Fail($"Invalid --observed-at timestamp '{obsRaw}'.");
                observedAtUtc = parsedObs.ToUniversalTime();
                hasObservedAt = true;
            }

            var allowPotions = HasFlag(args, "--allow-potions");
            PotionStock? stock = null;
            var hasMini = TryGetIntOption(args, "--mini-potions", out var mini);
            var hasHalf = TryGetIntOption(args, "--half-potions", out var half);
            var hasFull = TryGetIntOption(args, "--full-potions", out var full);
            if (hasMini || hasHalf || hasFull)
                stock = new PotionStock(mini, half, full);

            var stages = new List<ApStageOption>();
            foreach (var rawStage in GetMultiOptions(args, "--stage"))
            {
                var parts = rawStage.Split(':');
                if (parts.Length < 2 || !int.TryParse(parts[1], out var cost))
                    return Fail($"Invalid --stage '{rawStage}'. Expected '<stageId>:<apCost>[:<label>[:<taskEntry>]]'.");
                var stageId = parts[0].Trim();
                var label = parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : stageId;
                var taskEntry = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3].Trim() : null;
                stages.Add(new ApStageOption(stageId, label, cost, Utility: cost, TaskEntry: taskEntry));
            }

            Dictionary<string, int>? materialTargets = null;
            foreach (var rawTarget in GetMultiOptions(args, "--material-target"))
            {
                var parts = rawTarget.Split(':');
                if (parts.Length != 2 || !int.TryParse(parts[1], out var qty))
                    return Fail($"Invalid --material-target '{rawTarget}'. Expected '<itemId>:<targetQty>'.");
                materialTargets ??= new Dictionary<string, int>(StringComparer.Ordinal);
                materialTargets[parts[0].Trim()] = qty;
            }

            var req = new ApPlanRequest(
                CurrentAp: currentAp,
                MaxAp: maxAp,
                ObservedAtUtc: observedAtUtc,
                TargetRemainingAp: targetRemainingAp,
                HorizonMinutes: horizonMinutes,
                Stages: stages.Count > 0 ? stages : null,
                AllowPotions: allowPotions,
                PotionStock: stock,
                MaterialTargets: materialTargets,
                TargetSpendAp: targetSpendAp,
                MiniPotionAp: miniPotionAp,
                DeviceId: GetOption(args, "--device"),
                PlayerSpaceId: GetOption(args, "--player-space") ?? GetOption(args, "--space"),
                LanguageCode: GetOption(args, "--lang"));

            result = await ApPlanFacade.PlanHydratedAsync(
                client,
                req,
                hasExplicitCurrentAp: hasCurrentAp,
                hasExplicitMaxAp: hasMaxAp,
                hasExplicitObservedAt: hasObservedAt);
        }

        Console.WriteLine(JsonSerializer.Serialize(result, PlannerJsonContext.Default.ApPlanResult));
        return 0;
    }

    private static bool TryGetIntOption(string[] args, string name, out int value)
    {
        value = 0;
        var raw = GetOption(args, name);
        return !string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out value);
    }

    private static IReadOnlyList<string> GetMultiOptions(string[] args, string name)
    {
        var list = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                list.Add(args[i + 1]);
                i++;
            }
            else if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(args[i][(name.Length + 1)..]);
            }
        }
        return list;
    }

    private static MaaBackendOptions ReadMaaOptions(string[] args, string? assets)
    {
        var resolvedAssets = assets ?? GetOption(args, "--assets-root");
        var agentMode = HasFlag(args, "--no-agent")
            ? "disabled"
            : MaaBackendOptions.NormalizeAgentMode(GetOption(args, "--agent-mode"));
        var emulatorIndex = ReadOptionalNonNegativeIntOption(args, "--emulator-index");
        var bootTimeoutSeconds = ReadOptionalPositiveIntOption(args, "--boot-timeout-seconds");
        return new MaaBackendOptions(
            MaaRuntimeDirectory: GetOption(args, "--maa-dir") ?? GetOption(args, "--maa-root"),
            AssetsDirectory: resolvedAssets,
            AdbPath: GetOption(args, "--adb-path") ?? GetOption(args, "--adb"),
            PythonExecutable: GetOption(args, "--python") ?? GetOption(args, "--python-exe"),
            AgentScriptPath: GetOption(args, "--agent-script"),
            ResourceName: GetOption(args, "--resource"),
            AgentMode: agentMode,
            NativeHandlersMode: GetOption(args, "--native-handlers") ?? "auto",
            ScreencapMethods: GetOption(args, "--screencap-methods"),
            InputMethods: GetOption(args, "--input-methods"),
            EmulatorType: GetOption(args, "--emulator-type"),
            EmulatorPath: GetOption(args, "--emulator-path"),
            EmulatorIndex: emulatorIndex,
            ControllerConfig: GetOption(args, "--controller-config"),
            NoEmulatorExtras: HasFlag(args, "--no-emulator-extras"),
            AutoLaunchEmulator: HasFlag(args, "--auto-launch-emulator"),
            WaitForDevice: HasFlag(args, "--wait-for-device"),
            AdbConnectTarget: GetOption(args, "--adb-connect-target"),
            BootTimeout: bootTimeoutSeconds is { } s ? TimeSpan.FromSeconds(s) : null);
    }

    private static int? ReadOptionalNonNegativeIntOption(string[] args, string name)
    {
        var raw = GetOption(args, name);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            throw new ArgumentException($"Invalid {name} '{raw}'. Expected a non-negative integer.");
        return parsed;
    }

    private static int? ReadOptionalPositiveIntOption(string[] args, string name)
    {
        var raw = GetOption(args, name);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            throw new ArgumentException($"Invalid {name} '{raw}'. Expected a positive integer.");
        return parsed;
    }

    private static bool ResolveBoolOption(string[] args, string includeFlag, string noFlag, bool defaultValue)
    {
        if (HasFlag(args, noFlag))
            return false;
        var raw = GetOption(args, includeFlag);
        if (!string.IsNullOrWhiteSpace(raw) && bool.TryParse(raw, out var parsed))
            return parsed;
        return defaultValue;
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..];
        }
        return null;
    }

    private static bool HasFlag(string[] args, string name)
        => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    private static bool HasOption(string[] args, string name)
        => args.Any(a =>
            string.Equals(a, name, StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"[haa] {message}");
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            haa - HAA-engine CLI and stdio MCP server

            Commands:
              haa serve --root <dir> [--assets <dir>] [--pipe <name>] [--backend dry-run|sim|maa] [--native-handlers auto|none|<wave>|<csv>] [--agent-mode auto|required|disabled] [--no-agent] [--adb <path>] [--maa-dir <dir>] [--python <path>] [--agent-script <path>] [--demo-devices]
              haa mcp --root <dir> [--assets <dir>] [--pipe <name>] [--standalone] [--compact-schemas] [--backend dry-run|sim|maa] [--native-handlers auto|none|<wave>|<csv>] [--agent-mode auto|required|disabled] [--no-agent] [--adb <path>] [--maa-dir <dir>] [--read-only] [--allow-run] [--allow-config-write] [--allow-screen] [--demo-devices]
              haa rpc-stdio [--root <dir>] [--assets <dir>] [--pipe <name>] [--standalone] [--backend dry-run|sim|maa] [--native-handlers auto|none|<wave>|<csv>] [--agent-mode auto|required|disabled] [--no-agent] [--adb <path>] [--maa-dir <dir>] [--read-only] [--allow-run] [--allow-config-write] [--allow-screen] [--demo-devices]
              haa doctor [--root <dir>] [--assets <dir>] [--backend dry-run|sim|maa] [--native-handlers auto|none|<wave>|<csv>] [--agent-mode auto|required|disabled] [--no-agent] [--adb <path>] [--maa-dir <dir>] [--standalone]
              haa maa-probe [--root <dir>] [--assets <dir>] [--maa-dir <dir>] [--adb <path>] [--device <serial>] [--lang <lang>] [--resource <name>] [--probe-agent] [--screencap-methods <names|mask>] [--input-methods <names|mask>] [--emulator-type mumu12|ldplayer] [--emulator-path <dir>] [--emulator-index <n>] [--controller-config <json|@file>] [--no-emulator-extras] [--auto-launch-emulator] [--wait-for-device] [--adb-connect-target <host:port>] [--boot-timeout-seconds <n>]
              haa plan ap [--root <dir>] [--assets <dir>] [--request <plan.json>] [--current-ap <n>] [--max-ap <n>] [--stage <id:cost[:label[:entry]]>] [--allow-potions] [--mini-potions <n>] [--half-potions <n>] [--full-potions <n>] [--material-target <itemId:qty>]
              haa catalog [--root <dir>] [--assets <dir>] [--lang <lang>] [--task <entry>]
              haa state [--root <dir>] [--assets <dir>]
              haa preview --root <dir> [--assets <dir>] --draft <file.json>
              haa submit --root <dir> [--assets <dir>] --digest <sha256> --key <idempotencyKey> [--wait] [--timeout <seconds>] [--standalone] [--backend dry-run|sim|maa] [--native-handlers auto|none|<wave>|<csv>] [--agent-mode auto|required|disabled] [--no-agent] [--screencap-methods <names|mask>] [--input-methods <names|mask>] [--emulator-type mumu12|ldplayer] [--emulator-path <dir>] [--emulator-index <n>] [--controller-config <json|@file>] [--no-emulator-extras] [--auto-launch-emulator] [--wait-for-device] [--adb-connect-target <host:port>] [--boot-timeout-seconds <n>]
              haa cancel --root <dir> [--assets <dir>] --intent <intentId> [--force]
              haa events [--root <dir>] [--assets <dir>] [--after <seq>] [--limit <n>] [--wait-ms <ms>] [--intent <id>]
              haa inventory import --root <dir> --file <haa.inventory.v1.json>
              haa inventory query --root <dir> [--player-space <id>] [--item-id <id>] [--name-contains <text>] [--category <cat>] [--min-quantity <n>] [--card-id <id>] [--ar-id <id>] [--no-resources] [--no-items] [--no-characters] [--no-ar-cards] [--limit <n>]
              haa version
            """);
    }
}
