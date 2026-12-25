using System.Text;
using System.Text.Json;
using Haa.Engine;
using Haa.Engine.Abstractions;
using Haa.Engine.Ipc;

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
                "catalog" => await RunCatalogAsync(rest),
                "state" => await RunStateAsync(rest),
                "preview" => await RunPreviewAsync(rest),
                "submit" => await RunSubmitAsync(rest),
                "cancel" => await RunCancelAsync(rest),
                "events" => await RunEventsAsync(rest),
                "inventory" => await RunInventoryAsync(rest),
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
        Console.WriteLine("haa-engine 0.1.0");
        return 0;
    }

    private static async Task<int> RunServeAsync(string[] args)
    {
        var root = GetOption(args, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(args, "--assets");
        var pipeName = GetOption(args, "--pipe");
        var demoDevices = HasFlag(args, "--demo-devices");

        DeviceService? devices = demoDevices
            ? new DeviceService(
            [
                new DeviceInfo("emu-1", "MuMu-1", "adb", true, "1280x720", "home_screen"),
                new DeviceInfo("emu-auth", "MuMu-Auth", "adb", true, "1280x720", "account_transfer_authkey")
            ])
            : null;

        await using var runtime = new EngineRuntime(root, assets, deviceProvider: devices);
        await using var server = new EnginePipeServer(runtime, pipeName);
        server.Start();

        Console.WriteLine($"READY {server.PipeName}");
        Console.Out.Flush();
        Console.Error.WriteLine($"[haa-serve] Listening on pipe '{server.PipeName}' (root='{runtime.RootDirectory}').");

        using var stopCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopCts.Cancel();
        };

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stopCts.Token);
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
        var root = GetOption(args, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(args, "--assets");
        var pipeName = GetOption(args, "--pipe");
        var standaloneOnly = HasFlag(args, "--standalone");
        var demoDevices = HasFlag(args, "--demo-devices");

        var policy = new PermissionPolicy(
            AllowRun: HasFlag(args, "--allow-run"),
            AllowConfigWrite: HasFlag(args, "--allow-config-write"),
            AllowScreen: HasFlag(args, "--allow-screen"));

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(
            rootDirectory: root,
            assetsDirectory: assets,
            pipeName: pipeName,
            preferPipe: !standaloneOnly,
            includeDemoDevices: demoDevices);

        Console.Error.WriteLine(
            $"[haa-mcp] Ready (mode={client.TransportMode}, allowRun={policy.AllowRun}, allowConfigWrite={policy.AllowConfigWrite}, allowScreen={policy.AllowScreen}).");

        var server = new McpServer(client, policy, Console.Error);
        await server.RunAsync(Console.In, Console.Out);
        return 0;
    }

    private static async Task<int> RunCatalogAsync(string[] args)
    {
        var root = GetOption(args, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(args, "--assets");
        var pipe = GetOption(args, "--pipe");
        var lang = GetOption(args, "--lang") ?? "zh_cn";

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe);
        var res = await client.DescribeCatalogAsync(lang);
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.CatalogDescribeResult));
        return 0;
    }

    private static async Task<int> RunStateAsync(string[] args)
    {
        var root = GetOption(args, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(args, "--assets");
        var pipe = GetOption(args, "--pipe");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe);
        var res = await client.GetStateSnapshotAsync();
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.EngineStateSnapshot));
        return 0;
    }

    private static async Task<int> RunPreviewAsync(string[] args)
    {
        var root = GetOption(args, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(args, "--assets");
        var pipe = GetOption(args, "--pipe");
        var draftFile = GetOption(args, "--draft");
        if (string.IsNullOrWhiteSpace(draftFile) || !File.Exists(draftFile))
            return Fail("--draft <path> pointing to a JSON RunDraft file is required.");

        var draft = JsonSerializer.Deserialize(File.ReadAllText(draftFile, Encoding.UTF8), EngineJsonContext.Default.RunDraft);
        if (draft is null)
            return Fail("Failed to parse RunDraft JSON.");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe);
        var res = await client.PreviewAsync(draft);
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.RunPreviewResult));
        return res.Ok ? 0 : 2;
    }

    private static async Task<int> RunSubmitAsync(string[] args)
    {
        var root = GetOption(args, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(args, "--assets");
        var pipe = GetOption(args, "--pipe");
        var digest = GetOption(args, "--digest");
        var key = GetOption(args, "--key");
        if (string.IsNullOrWhiteSpace(digest) || string.IsNullOrWhiteSpace(key))
            return Fail("--digest <sha256> and --key <idempotencyKey> are required.");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe);
        var res = await client.SubmitAsync(new RunSubmitRequest(digest, key, "cli"));
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.RunSubmitResult));
        return res.Ok ? 0 : 2;
    }

    private static async Task<int> RunCancelAsync(string[] args)
    {
        var root = GetOption(args, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(args, "--assets");
        var pipe = GetOption(args, "--pipe");
        var intentId = GetOption(args, "--intent");
        var force = HasFlag(args, "--force");
        if (string.IsNullOrWhiteSpace(intentId))
            return Fail("--intent <intentId> is required.");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe);
        var res = await client.CancelAsync(new RunCancelRequest(intentId, force));
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.RunCancelResult));
        return res.Ok ? 0 : 2;
    }

    private static async Task<int> RunEventsAsync(string[] args)
    {
        var root = GetOption(args, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(args, "--assets");
        var pipe = GetOption(args, "--pipe");
        long.TryParse(GetOption(args, "--after"), out var afterSeq);
        var limit = int.TryParse(GetOption(args, "--limit"), out var parsedLimit) ? parsedLimit : 100;
        var intentId = GetOption(args, "--intent");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe);
        var res = await client.ReadEventsAsync(new EventsReadRequest(afterSeq, limit, intentId));
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.EventsReadResult));
        return 0;
    }

    private static async Task<int> RunInventoryAsync(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "import", StringComparison.OrdinalIgnoreCase))
            return Fail("Usage: haa inventory import --root <dir> --file <snapshot.json>");

        var rest = args.Skip(1).ToArray();
        var root = GetOption(rest, "--root") ?? Environment.CurrentDirectory;
        var assets = GetOption(rest, "--assets");
        var pipe = GetOption(rest, "--pipe");
        var file = GetOption(rest, "--file");
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            return Fail("--file <snapshot.json> is required.");

        var snap = JsonSerializer.Deserialize(File.ReadAllText(file, Encoding.UTF8), EngineJsonContext.Default.InventorySnapshotV1);
        if (snap is null)
            return Fail("Failed to parse haa.inventory.v1 JSON.");

        await using var client = await CliEngineClient.ConnectOrCreateStandaloneAsync(root, assets, pipe);
        var res = await client.ImportInventoryAsync(snap);
        Console.WriteLine(JsonSerializer.Serialize(res, EngineJsonContext.Default.InventoryImportResult));
        return res.Ok ? 0 : 2;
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
              haa serve --root <dir> [--assets <dir>] [--pipe <name>] [--demo-devices]
              haa mcp --root <dir> [--assets <dir>] [--pipe <name>] [--standalone] [--read-only] [--allow-run] [--allow-config-write] [--allow-screen] [--demo-devices]
              haa catalog [--root <dir>] [--assets <dir>] [--lang <lang>]
              haa state [--root <dir>] [--assets <dir>]
              haa preview --root <dir> [--assets <dir>] --draft <file.json>
              haa submit --root <dir> [--assets <dir>] --digest <sha256> --key <idempotencyKey>
              haa cancel --root <dir> [--assets <dir>] --intent <intentId> [--force]
              haa events --root <dir> [--assets <dir>] [--after <seq>] [--limit <n>] [--intent <id>]
              haa inventory import --root <dir> --file <haa.inventory.v1.json>
              haa version
            """);
    }
}
