using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;
using Haa.Engine.Planner;

namespace Haa.Cli;

/// <summary>
/// Zero-port duplex line-delimited JSON-RPC 2.0 server over stdin/stdout for desktop/TUI
/// frontends such as HAA-shell (longbridge/nsh process.spawn). Attaches transparently to an
/// active Named Pipe daemon via CliEngineClient or runs standalone in-process.
/// Enforces the exact same PermissionPolicy gates as McpServer and logs strictly to stderr.
/// </summary>
public sealed class StdioRpcServer
{
    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly CliEngineClient _engine;
    private readonly PermissionPolicy _permissions;
    private readonly TextWriter _log;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public StdioRpcServer(CliEngineClient engine, PermissionPolicy permissions, TextWriter? logWriter = null)
    {
        _engine = engine;
        _permissions = permissions;
        _log = logWriter ?? Console.Error;
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        var pending = new ConcurrentDictionary<Task, byte>();

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var task = Task.Run(() => ProcessLineAsync(line, output, cancellationToken));
            pending[task] = 0;
            _ = task.ContinueWith(t => pending.TryRemove(t, out _), TaskScheduler.Default);
        }

        if (!pending.IsEmpty)
        {
            try
            {
                await Task.WhenAll(pending.Keys).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort drain on EOF/shutdown.
            }
        }
    }

    private async Task ProcessLineAsync(string line, TextWriter output, CancellationToken ct)
    {
        JsonObject? req;
        try
        {
            req = JsonNode.Parse(line) as JsonObject;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(output, BuildError(null, -32700, "PARSE_ERROR", $"Parse error: {ex.Message}"), ct).ConfigureAwait(false);
            return;
        }

        if (req is null)
        {
            await WriteJsonAsync(output, BuildError(null, -32600, "INVALID_REQUEST", "Expected JSON object."), ct).ConfigureAwait(false);
            return;
        }

        var hasId = req.ContainsKey("id");
        JsonNode? idNode = hasId ? req["id"]?.DeepClone() : null;
        var jsonrpc = req["jsonrpc"]?.GetValueKind() == JsonValueKind.String ? req["jsonrpc"]!.GetValue<string>() : null;
        var method = req["method"]?.GetValueKind() == JsonValueKind.String ? req["method"]!.GetValue<string>() : null;

        if (!string.Equals(jsonrpc, "2.0", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(method))
        {
            if (hasId)
                await WriteJsonAsync(output, BuildError(idNode, -32600, "INVALID_REQUEST", "Invalid JSON-RPC 2.0 request."), ct).ConfigureAwait(false);
            return;
        }

        if (!hasId)
            return;

        var paramsObj = req["params"] as JsonObject ?? new JsonObject();

        // Map RPC method names to PermissionPolicy tool gates (permanent blacklist enforced).
        var mappedTool = method switch
        {
            "host.ping" => "haa_diagnose_inspect",
            "diagnose.inspect" => "haa_diagnose_inspect",
            "catalog.describe" => "haa_catalog_describe",
            "state.snapshot" => "haa_state_snapshot",
            "device.discover" => "haa_device_discover",
            "device.capture_screen" => "haa_device_capture_screen",
            "inventory.query" => "haa_inventory_query",
            "inventory.import" => "haa_inventory_import",
            "plan.ap" => "haa_plan_ap",
            "run.preview" => "haa_run_preview",
            "run.submit" => "haa_run_submit",
            "run.cancel" => "haa_run_cancel",
            "events.read" => "haa_events_read",
            _ => null
        };
        if (mappedTool is not null)
        {
            var perm = _permissions.CheckToolCall(mappedTool, paramsObj);
            if (!perm.Allowed)
            {
                await WriteJsonAsync(output, BuildError(idNode, -32003, perm.ErrorCode ?? "PERMISSION_DENIED", perm.Message ?? "Permission denied."), ct).ConfigureAwait(false);
                return;
            }
        }

        try
        {
            JsonNode? result = method switch
            {
                "host.ping" => new JsonObject
                {
                    ["ok"] = true,
                    ["version"] = EngineBuildInfo.Version,
                    ["transportMode"] = _engine.TransportMode,
                    ["allowRun"] = _permissions.AllowRun,
                    ["allowConfigWrite"] = _permissions.AllowConfigWrite,
                    ["allowScreen"] = _permissions.AllowScreen,
                    ["serverTimeUtc"] = DateTimeOffset.UtcNow.ToString("O")
                },
                "diagnose.inspect" => JsonSerializer.SerializeToNode(
                    await _engine.InspectDiagnosticsAsync(ct).ConfigureAwait(false),
                    EngineJsonContext.Default.DiagnosticReport),
                "catalog.describe" => JsonSerializer.SerializeToNode(
                    CatalogSubsetFilter.FilterByTask(
                        await _engine.DescribeCatalogAsync(GetString(paramsObj, "languageCode") ?? "zh_cn", ct).ConfigureAwait(false),
                        GetString(paramsObj, "taskEntry")),
                    EngineJsonContext.Default.CatalogDescribeResult),
                "state.snapshot" => JsonSerializer.SerializeToNode(
                    await _engine.GetStateSnapshotAsync(ct).ConfigureAwait(false),
                    EngineJsonContext.Default.EngineStateSnapshot),
                "device.discover" => JsonSerializer.SerializeToNode(
                    await _engine.DiscoverDevicesAsync(ct).ConfigureAwait(false),
                    EngineJsonContext.Default.DeviceDiscoverResult),
                "device.capture_screen" => JsonSerializer.SerializeToNode(
                    await _engine.CaptureScreenAsync(
                        new ScreenCaptureRequest(GetString(paramsObj, "deviceId") ?? "", GetString(paramsObj, "reason")),
                        ct).ConfigureAwait(false),
                    EngineJsonContext.Default.ScreenCaptureResult),
                "inventory.query" => JsonSerializer.SerializeToNode(
                    await _engine.QueryInventoryAsync(
                        JsonSerializer.Deserialize(paramsObj.ToJsonString(WireJsonOptions), EngineJsonContext.Default.InventoryQueryRequest)
                        ?? new InventoryQueryRequest(),
                        ct).ConfigureAwait(false),
                    EngineJsonContext.Default.InventoryQueryResult),
                "inventory.import" => await HandleInventoryImportAsync(paramsObj, ct).ConfigureAwait(false),
                "plan.ap" => JsonSerializer.SerializeToNode(
                    await ApPlanFacade.PlanFromJsonAsync(_engine, paramsObj, ct).ConfigureAwait(false),
                    PlannerJsonContext.Default.ApPlanResult),
                "run.preview" => await HandlePreviewAsync(paramsObj, ct).ConfigureAwait(false),
                "run.submit" => JsonSerializer.SerializeToNode(
                    await _engine.SubmitAsync(
                        new RunSubmitRequest(
                            GetString(paramsObj, "previewDigest") ?? "",
                            GetString(paramsObj, "idempotencyKey") ?? "",
                            GetString(paramsObj, "caller") ?? "rpc-stdio"),
                        ct).ConfigureAwait(false),
                    EngineJsonContext.Default.RunSubmitResult),
                "run.cancel" => JsonSerializer.SerializeToNode(
                    await _engine.CancelAsync(
                        new RunCancelRequest(
                            GetString(paramsObj, "intentId") ?? "",
                            paramsObj["force"]?.GetValueKind() is JsonValueKind.True),
                        ct).ConfigureAwait(false),
                    EngineJsonContext.Default.RunCancelResult),
                "events.read" => await HandleEventsReadAsync(paramsObj, ct).ConfigureAwait(false),
                _ => null
            };

            if (result is null)
            {
                await WriteJsonAsync(output, BuildError(idNode, -32601, "METHOD_NOT_FOUND", $"Method not found: '{method}'."), ct).ConfigureAwait(false);
                return;
            }

            if (result is JsonObject resultObj && resultObj["ok"]?.GetValueKind() == JsonValueKind.False)
            {
                AgentErrorAdvisor.EnrichToolErrorPayload(resultObj);
            }

            var ok = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode,
                ["result"] = result
            };
            await WriteJsonAsync(output, ok, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Server shutting down.
        }
        catch (Exception ex)
        {
            await _log.WriteLineAsync($"[haa-rpc-stdio] Error in '{method}': {ex.Message}").ConfigureAwait(false);
            await WriteJsonAsync(output, BuildError(idNode, -32000, "INTERNAL_ERROR", ex.Message), ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonNode> HandlePreviewAsync(JsonObject paramsObj, CancellationToken ct)
    {
        var draftNode = paramsObj["draft"] as JsonObject ?? paramsObj;
        var draft = JsonSerializer.Deserialize(draftNode.ToJsonString(WireJsonOptions), EngineJsonContext.Default.RunDraft)
            ?? throw new InvalidDataException("Could not deserialize RunDraft.");
        var res = await _engine.PreviewAsync(draft, ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.RunPreviewResult)!;
    }

    private async Task<JsonNode> HandleInventoryImportAsync(JsonObject paramsObj, CancellationToken ct)
    {
        var snapNode = paramsObj["snapshot"] as JsonObject ?? paramsObj;
        var snap = JsonSerializer.Deserialize(snapNode.ToJsonString(WireJsonOptions), EngineJsonContext.Default.InventorySnapshotV1)
            ?? throw new InvalidDataException("Could not deserialize haa.inventory.v1 snapshot.");
        var res = await _engine.ImportInventoryAsync(snap, ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.InventoryImportResult)!;
    }

    private async Task<JsonNode> HandleEventsReadAsync(JsonObject paramsObj, CancellationToken ct)
    {
        long afterSeq = 0;
        if (paramsObj["afterSeq"] is JsonValue av && av.TryGetValue<long>(out var parsedSeq))
            afterSeq = parsedSeq;
        int limit = 100;
        if (paramsObj["limit"] is JsonValue lv && lv.TryGetValue<int>(out var parsedLimit))
            limit = parsedLimit;
        int waitTimeoutMs = 0;
        if (paramsObj["waitTimeoutMs"] is JsonValue wv && wv.TryGetValue<int>(out var parsedWait))
            waitTimeoutMs = Math.Clamp(parsedWait, 0, 30_000);
        var intentId = GetString(paramsObj, "intentId");
        var res = await _engine.ReadEventsAsync(new EventsReadRequest(afterSeq, limit, intentId, waitTimeoutMs), ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.EventsReadResult)!;
    }

    private static string? GetString(JsonObject obj, string key)
        => obj[key]?.GetValueKind() == JsonValueKind.String ? obj[key]!.GetValue<string>() : null;

    private static JsonObject BuildError(JsonNode? idNode, int code, string errorCode, string message)
    {
        var errorObj = new JsonObject
        {
            ["code"] = code,
            ["errorCode"] = errorCode,
            ["message"] = message
        };
        AgentErrorAdvisor.Attach(errorObj, errorCode);

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode,
            ["error"] = errorObj
        };
    }

    private async Task WriteJsonAsync(TextWriter output, JsonObject payload, CancellationToken ct)
    {
        var line = payload.ToJsonString(WireJsonOptions);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
