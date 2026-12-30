using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;
using Haa.Engine.Planner;

namespace Haa.Cli;

/// <summary>
/// Standards-compliant stdio MCP server:
/// - Protocol version negotiation (2025-11-25, 2025-06-18, 2025-03-26, 2024-11-05)
/// - Full JSON-RPC 2.0 semantics (jsonrpc=="2.0", notification vs id:null, notifications/cancelled)
/// - Non-blocking async request dispatch with synchronized stdout framing
/// - Strict stderr-only logging
/// - Tool annotations, outputSchema, and dual content[0].text + structuredContent + isError
/// </summary>
public sealed class McpServer
{
    public static readonly IReadOnlyList<string> SupportedProtocolVersions =
    [
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        "2024-11-05"
    ];

    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly CliEngineClient _engine;
    private readonly PermissionPolicy _permissions;
    private readonly TextWriter _log;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inflight = new(StringComparer.Ordinal);
    private readonly Func<string, CancellationToken, Task>? _beforeToolHook;
    private readonly bool _compactSchemas;

    public McpServer(
        CliEngineClient engine,
        PermissionPolicy permissions,
        TextWriter? logWriter = null,
        Func<string, CancellationToken, Task>? beforeToolHook = null,
        bool compactSchemas = false)
    {
        _engine = engine;
        _permissions = permissions;
        _log = logWriter ?? Console.Error;
        _beforeToolHook = beforeToolHook;
        _compactSchemas = compactSchemas;
    }

    public static string NegotiateProtocolVersion(string? requestedVersion)
    {
        if (!string.IsNullOrWhiteSpace(requestedVersion))
        {
            var trimmed = requestedVersion.Trim();
            foreach (var supported in SupportedProtocolVersions)
            {
                if (string.Equals(supported, trimmed, StringComparison.Ordinal))
                    return supported;
            }
        }
        return SupportedProtocolVersions[0];
    }

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        var pendingTasks = new ConcurrentDictionary<Task, byte>();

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
            pendingTasks[task] = 0;
            _ = task.ContinueWith(t => pendingTasks.TryRemove(t, out _), TaskScheduler.Default);
        }

        if (!pendingTasks.IsEmpty)
        {
            try
            {
                await Task.WhenAll(pendingTasks.Keys).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort drain on EOF/shutdown.
            }
        }
    }

    private async Task ProcessLineAsync(string line, TextWriter output, CancellationToken serverCt)
    {
        JsonObject? req;
        try
        {
            req = JsonNode.Parse(line) as JsonObject;
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(output, BuildErrorResponse(null, -32700, $"Parse error: {ex.Message}"), serverCt).ConfigureAwait(false);
            return;
        }

        if (req is null)
        {
            await WriteJsonAsync(output, BuildErrorResponse(null, -32600, "Invalid Request: expected JSON object."), serverCt).ConfigureAwait(false);
            return;
        }

        var hasId = req.ContainsKey("id");
        JsonNode? idNode = hasId ? req["id"]?.DeepClone() : null;

        var jsonrpc = req["jsonrpc"]?.GetValueKind() == JsonValueKind.String
            ? req["jsonrpc"]!.GetValue<string>()
            : null;
        var method = req["method"]?.GetValueKind() == JsonValueKind.String
            ? req["method"]!.GetValue<string>()
            : null;

        if (!string.Equals(jsonrpc, "2.0", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(method))
        {
            if (hasId)
            {
                await WriteJsonAsync(
                    output,
                    BuildErrorResponse(idNode, -32600, "Invalid Request: jsonrpc must be '2.0' and method must be a non-empty string."),
                    serverCt).ConfigureAwait(false);
            }
            return;
        }

        var paramsObj = req["params"] as JsonObject;

        // Handle notifications (no `id` member at all -> never send a JSON-RPC response).
        if (!hasId)
        {
            HandleNotification(method, paramsObj);
            return;
        }

        // Track request for cancellation via `notifications/cancelled`.
        var reqKey = CanonicalIdKey(idNode);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        if (reqKey is not null)
            _inflight[reqKey] = reqCts;

        try
        {
            JsonObject response = method switch
            {
                "initialize" => HandleInitialize(idNode, paramsObj),
                "ping" => BuildResultResponse(idNode, new JsonObject()),
                "tools/list" => BuildResultResponse(idNode, BuildToolsListResult(_compactSchemas)),
                "tools/call" => await HandleToolsCallAsync(idNode, paramsObj, reqCts.Token).ConfigureAwait(false),
                _ => BuildErrorResponse(idNode, -32601, $"Method not found: '{method}'.")
            };

            if (!reqCts.IsCancellationRequested)
            {
                await WriteJsonAsync(output, response, serverCt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (reqCts.IsCancellationRequested && !serverCt.IsCancellationRequested)
        {
            await _log.WriteLineAsync($"[haa-mcp] Request '{reqKey}' cancelled by client.").ConfigureAwait(false);
            await WriteJsonAsync(output, BuildErrorResponse(idNode, -32800, "Request cancelled."), serverCt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _log.WriteLineAsync($"[haa-mcp] Internal error handling '{method}': {ex.Message}").ConfigureAwait(false);
            await WriteJsonAsync(output, BuildErrorResponse(idNode, -32603, $"Internal error: {ex.Message}"), serverCt).ConfigureAwait(false);
        }
        finally
        {
            if (reqKey is not null)
                _inflight.TryRemove(reqKey, out _);
        }
    }

    private void HandleNotification(string method, JsonObject? paramsObj)
    {
        switch (method)
        {
            case "notifications/initialized":
                _log.WriteLine("[haa-mcp] Client initialized.");
                break;

            case "notifications/cancelled":
                if (paramsObj is not null && paramsObj.ContainsKey("requestId"))
                {
                    var key = CanonicalIdKey(paramsObj["requestId"]);
                    if (key is not null && _inflight.TryGetValue(key, out var cts))
                    {
                        try
                        {
                            cts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Already completed.
                        }
                    }
                }
                break;

            default:
                _log.WriteLine($"[haa-mcp] Ignored notification '{method}'.");
                break;
        }
    }

    private JsonObject HandleInitialize(JsonNode? idNode, JsonObject? paramsObj)
    {
        var requestedVersion = paramsObj?["protocolVersion"]?.GetValueKind() == JsonValueKind.String
            ? paramsObj["protocolVersion"]!.GetValue<string>()
            : null;

        var negotiated = NegotiateProtocolVersion(requestedVersion);

        var result = new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["listChanged"] = false
                }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "haa-engine",
                ["version"] = EngineBuildInfo.Version
            },
            ["instructions"] = "HAA-engine strict lower-triangular automation server. All run execution requires preview commitment digest before submit."
        };

        return BuildResultResponse(idNode, result);
    }

    private async Task<JsonObject> HandleToolsCallAsync(JsonNode? idNode, JsonObject? paramsObj, CancellationToken ct)
    {
        if (paramsObj is null)
            return BuildErrorResponse(idNode, -32602, "Invalid params: expected object.");

        var toolName = paramsObj["name"]?.GetValueKind() == JsonValueKind.String
            ? paramsObj["name"]!.GetValue<string>()
            : null;
        if (string.IsNullOrWhiteSpace(toolName))
            return BuildErrorResponse(idNode, -32602, "Invalid params: 'name' is required.");

        var arguments = paramsObj["arguments"] as JsonObject ?? new JsonObject();

        var perm = _permissions.CheckToolCall(toolName, arguments);
        if (!perm.Allowed)
        {
            return BuildResultResponse(idNode, BuildToolResult(
                isError: true,
                structured: new JsonObject
                {
                    ["ok"] = false,
                    ["errorCode"] = perm.ErrorCode,
                    ["message"] = perm.Message
                }));
        }

        if (_beforeToolHook is not null)
            await _beforeToolHook(toolName, ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        try
        {
            return toolName switch
            {
                "haa_catalog_describe" => await CallCatalogDescribeAsync(idNode, arguments, ct).ConfigureAwait(false),
                "haa_state_snapshot" => await CallStateSnapshotAsync(idNode, ct).ConfigureAwait(false),
                "haa_device_discover" => await CallDeviceDiscoverAsync(idNode, ct).ConfigureAwait(false),
                "haa_device_capture_screen" => await CallDeviceCaptureScreenAsync(idNode, arguments, ct).ConfigureAwait(false),
                "haa_run_preview" => await CallRunPreviewAsync(idNode, arguments, ct).ConfigureAwait(false),
                "haa_run_submit" => await CallRunSubmitAsync(idNode, arguments, ct).ConfigureAwait(false),
                "haa_run_cancel" => await CallRunCancelAsync(idNode, arguments, ct).ConfigureAwait(false),
                "haa_events_read" => await CallEventsReadAsync(idNode, arguments, ct).ConfigureAwait(false),
                "haa_inventory_import" => await CallInventoryImportAsync(idNode, arguments, ct).ConfigureAwait(false),
                "haa_inventory_query" => await CallInventoryQueryAsync(idNode, arguments, ct).ConfigureAwait(false),
                "haa_diagnose_inspect" => await CallDiagnoseInspectAsync(idNode, ct).ConfigureAwait(false),
                "haa_plan_ap" => await CallPlanApAsync(idNode, arguments, ct).ConfigureAwait(false),
                _ => BuildResultResponse(idNode, BuildToolResult(true, new JsonObject
                {
                    ["ok"] = false,
                    ["errorCode"] = "UNKNOWN_TOOL",
                    ["message"] = $"Unknown tool '{toolName}'."
                }))
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return BuildResultResponse(idNode, BuildToolResult(true, new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = "TOOL_EXECUTION_ERROR",
                ["message"] = ex.Message
            }));
        }
    }

    private async Task<JsonObject> CallCatalogDescribeAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        var lang = args["languageCode"]?.GetValueKind() == JsonValueKind.String
            ? args["languageCode"]!.GetValue<string>()
            : "zh_cn";
        var taskEntry = args["taskEntry"]?.GetValueKind() == JsonValueKind.String
            ? args["taskEntry"]!.GetValue<string>()
            : null;
        var res = CatalogSubsetFilter.FilterByTask(
            await _engine.DescribeCatalogAsync(lang, ct).ConfigureAwait(false),
            taskEntry);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.CatalogDescribeResult)!.AsObject();
        node["ok"] = true;
        return BuildResultResponse(idNode, BuildToolResult(false, node));
    }

    private async Task<JsonObject> CallStateSnapshotAsync(JsonNode? idNode, CancellationToken ct)
    {
        var res = await _engine.GetStateSnapshotAsync(ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.EngineStateSnapshot)!.AsObject();
        node["ok"] = true;
        return BuildResultResponse(idNode, BuildToolResult(false, node));
    }

    private async Task<JsonObject> CallDeviceDiscoverAsync(JsonNode? idNode, CancellationToken ct)
    {
        var res = await _engine.DiscoverDevicesAsync(ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.DeviceDiscoverResult)!.AsObject();
        node["ok"] = true;
        return BuildResultResponse(idNode, BuildToolResult(false, node));
    }

    private async Task<JsonObject> CallDeviceCaptureScreenAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        var deviceId = args["deviceId"]?.GetValueKind() == JsonValueKind.String
            ? args["deviceId"]!.GetValue<string>()
            : "";
        var reason = args["reason"]?.GetValueKind() == JsonValueKind.String
            ? args["reason"]!.GetValue<string>()
            : null;
        var res = await _engine.CaptureScreenAsync(new ScreenCaptureRequest(deviceId, reason), ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.ScreenCaptureResult)!.AsObject();
        return BuildResultResponse(idNode, BuildToolResult(!res.Ok, node));
    }

    private async Task<JsonObject> CallRunPreviewAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        var draftNode = args["draft"] as JsonObject ?? args;
        var draft = JsonSerializer.Deserialize(draftNode.ToJsonString(WireJsonOptions), EngineJsonContext.Default.RunDraft);
        if (draft is null)
        {
            return BuildResultResponse(idNode, BuildToolResult(true, new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = "INVALID_DRAFT",
                ["message"] = "Could not deserialize RunDraft."
            }));
        }

        var res = await _engine.PreviewAsync(draft, ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.RunPreviewResult)!.AsObject();
        return BuildResultResponse(idNode, BuildToolResult(!res.Ok, node));
    }

    private async Task<JsonObject> CallRunSubmitAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        var digest = args["previewDigest"]?.GetValueKind() == JsonValueKind.String
            ? args["previewDigest"]!.GetValue<string>()
            : "";
        var key = args["idempotencyKey"]?.GetValueKind() == JsonValueKind.String
            ? args["idempotencyKey"]!.GetValue<string>()
            : "";
        var caller = args["caller"]?.GetValueKind() == JsonValueKind.String
            ? args["caller"]!.GetValue<string>()
            : "mcp";

        var res = await _engine.SubmitAsync(new RunSubmitRequest(digest, key, caller), ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.RunSubmitResult)!.AsObject();
        return BuildResultResponse(idNode, BuildToolResult(!res.Ok, node));
    }

    private async Task<JsonObject> CallRunCancelAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        var intentId = args["intentId"]?.GetValueKind() == JsonValueKind.String
            ? args["intentId"]!.GetValue<string>()
            : "";
        var force = args["force"]?.GetValueKind() is JsonValueKind.True;

        var res = await _engine.CancelAsync(new RunCancelRequest(intentId, force), ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.RunCancelResult)!.AsObject();
        return BuildResultResponse(idNode, BuildToolResult(!res.Ok, node));
    }

    private async Task<JsonObject> CallEventsReadAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        long afterSeq = 0;
        if (args["afterSeq"] is JsonValue av && av.TryGetValue<long>(out var parsedSeq))
            afterSeq = parsedSeq;
        int limit = 100;
        if (args["limit"] is JsonValue lv && lv.TryGetValue<int>(out var parsedLimit))
            limit = parsedLimit;
        int waitTimeoutMs = 0;
        if (args["waitTimeoutMs"] is JsonValue wv && wv.TryGetValue<int>(out var parsedWait))
            waitTimeoutMs = Math.Clamp(parsedWait, 0, 30_000);
        var intentId = args["intentId"]?.GetValueKind() == JsonValueKind.String
            ? args["intentId"]!.GetValue<string>()
            : null;

        var res = await _engine.ReadEventsAsync(new EventsReadRequest(afterSeq, limit, intentId, waitTimeoutMs), ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.EventsReadResult)!.AsObject();
        node["ok"] = true;
        return BuildResultResponse(idNode, BuildToolResult(false, node));
    }

    private async Task<JsonObject> CallInventoryImportAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        var snapNode = args["snapshot"] as JsonObject ?? args;
        var snap = JsonSerializer.Deserialize(snapNode.ToJsonString(WireJsonOptions), EngineJsonContext.Default.InventorySnapshotV1);
        if (snap is null)
        {
            return BuildResultResponse(idNode, BuildToolResult(true, new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = "INVALID_SNAPSHOT",
                ["message"] = "Could not deserialize haa.inventory.v1 snapshot."
            }));
        }

        var res = await _engine.ImportInventoryAsync(snap, ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.InventoryImportResult)!.AsObject();
        return BuildResultResponse(idNode, BuildToolResult(!res.Ok, node));
    }

    private async Task<JsonObject> CallInventoryQueryAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        var req = JsonSerializer.Deserialize(args.ToJsonString(WireJsonOptions), EngineJsonContext.Default.InventoryQueryRequest)
            ?? new InventoryQueryRequest();

        var res = await _engine.QueryInventoryAsync(req, ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.InventoryQueryResult)!.AsObject();
        return BuildResultResponse(idNode, BuildToolResult(!res.Ok, node));
    }

    private async Task<JsonObject> CallDiagnoseInspectAsync(JsonNode? idNode, CancellationToken ct)
    {
        var res = await _engine.InspectDiagnosticsAsync(ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, EngineJsonContext.Default.DiagnosticReport)!.AsObject();
        return BuildResultResponse(idNode, BuildToolResult(!res.Ok, node));
    }

    private async Task<JsonObject> CallPlanApAsync(JsonNode? idNode, JsonObject args, CancellationToken ct)
    {
        var res = await ApPlanFacade.PlanFromJsonAsync(_engine, args, ct).ConfigureAwait(false);
        var node = JsonSerializer.SerializeToNode(res, PlannerJsonContext.Default.ApPlanResult)!.AsObject();
        node["ok"] = true;
        return BuildResultResponse(idNode, BuildToolResult(false, node));
    }

    private static JsonObject BuildToolsListResult(bool compactSchemas = false)
    {
        var tools = new JsonArray(
            BuildToolDef(
                name: "haa_catalog_describe",
                description: compactSchemas ? "List tasks/options from interface.json." : "Describe tasks, options, and capabilities directly from interface.json and task_capabilities.json.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["languageCode"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = compactSchemas ? "zh_cn|en_us|ja_jp|zh_tw" : "Locale code such as zh_cn, en_us, ja_jp, or zh_tw."
                        },
                        ["taskEntry"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = compactSchemas ? "Filter by task entry/stableId/name." : "Optional task entry, stableId, or name to return only that task and its reachable options."
                        }
                    },
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok", "tasks", "options"),
                readOnly: true,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_state_snapshot",
                description: compactSchemas ? "Read AP, runs, and inventory summary." : "Read current engine state, freshness-checked app resources, recent runs, and inventory summary.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject(),
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok", "installHash", "appState"),
                readOnly: true,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_device_discover",
                description: compactSchemas ? "List online ADB/emulator devices." : "Discover online devices without exposing arbitrary shell execution.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject(),
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok", "devices"),
                readOnly: true,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_device_capture_screen",
                description: compactSchemas ? "Capture frame (--allow-screen; blocks auth)." : "Capture a single frame from an online device. Requires --allow-screen and blocks account/auth screens.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["deviceId"] = new JsonObject { ["type"] = "string" },
                        ["reason"] = new JsonObject { ["type"] = "string" }
                    },
                    ["required"] = new JsonArray(JsonValue.Create("deviceId")),
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok"),
                readOnly: true,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_run_preview",
                description: compactSchemas ? "Compile RunDraft to digest commitment." : "Strictly compile a RunDraft into an immutable CompiledCommitment with SHA-256 contentDigest.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["draft"] = compactSchemas
                            ? new JsonObject { ["type"] = "object" }
                            : new JsonObject
                            {
                                ["type"] = "object",
                                ["description"] = "RunDraft containing tasks, budget, optional policy, deviceId, playerSpaceId, and languageCode."
                            }
                    },
                    ["additionalProperties"] = true
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok"),
                readOnly: true,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_run_submit",
                description: compactSchemas ? "Submit previewDigest (--allow-run)." : "Submit an idempotent run by previewDigest. Requires --allow-run.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["previewDigest"] = new JsonObject { ["type"] = "string" },
                        ["idempotencyKey"] = new JsonObject { ["type"] = "string" },
                        ["caller"] = new JsonObject { ["type"] = "string" }
                    },
                    ["required"] = new JsonArray(JsonValue.Create("previewDigest"), JsonValue.Create("idempotencyKey")),
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok"),
                readOnly: false,
                destructive: true,
                idempotent: true),

            BuildToolDef(
                name: "haa_run_cancel",
                description: compactSchemas ? "Cancel run (--allow-run)." : "Cancel a pending or active run (force=false graceful, force=true force stop). Requires --allow-run.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["intentId"] = new JsonObject { ["type"] = "string" },
                        ["force"] = new JsonObject { ["type"] = "boolean" }
                    },
                    ["required"] = new JsonArray(JsonValue.Create("intentId")),
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok"),
                readOnly: false,
                destructive: true,
                idempotent: true),

            BuildToolDef(
                name: "haa_events_read",
                description: compactSchemas ? "Read/long-poll execution events." : "Read monotonic execution events and terminal receipt after a cursor sequence number (supports waitTimeoutMs long-polling).",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["afterSeq"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 1000 },
                        ["intentId"] = new JsonObject { ["type"] = "string" },
                        ["waitTimeoutMs"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 30000 }
                    },
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok", "events", "nextAfterSeq"),
                readOnly: true,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_inventory_import",
                description: compactSchemas ? "Import haa.inventory.v1 (--allow-config-write)." : "Import and merge a haa.inventory.v1 snapshot with eventId deduplication and monotonic timestamp protection. Requires --allow-config-write.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["snapshot"] = compactSchemas
                            ? new JsonObject { ["type"] = "object" }
                            : new JsonObject
                            {
                                ["type"] = "object",
                                ["description"] = "haa.inventory.v1 JSON object."
                            }
                    },
                    ["additionalProperties"] = true
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok"),
                readOnly: false,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_inventory_query",
                description: compactSchemas ? "Query haa.inventory.v1 items/cards." : "Query stored haa.inventory.v1 resources, items, characters, and AR cards with fine-grained filters (read-only).",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["playerSpaceId"] = new JsonObject { ["type"] = "string" },
                        ["itemId"] = new JsonObject { ["type"] = "string" },
                        ["nameContains"] = new JsonObject { ["type"] = "string" },
                        ["category"] = new JsonObject { ["type"] = "string" },
                        ["minQuantity"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["cardId"] = new JsonObject { ["type"] = "string" },
                        ["arId"] = new JsonObject { ["type"] = "string" },
                        ["includeResources"] = new JsonObject { ["type"] = "boolean" },
                        ["includeItems"] = new JsonObject { ["type"] = "boolean" },
                        ["includeCharacters"] = new JsonObject { ["type"] = "boolean" },
                        ["includeArCards"] = new JsonObject { ["type"] = "boolean" },
                        ["limit"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 2000 }
                    },
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok", "totalSpacesMatched", "spaces", "truncated"),
                readOnly: true,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_diagnose_inspect",
                description: compactSchemas ? "Inspect engine/MAA/asset diagnostics." : "Inspect read-only engine diagnostics: install identity, catalog load, state freshness, inventory, ledger health, and optional MaaFramework/ADB readiness.",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject(),
                    ["additionalProperties"] = false
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok", "overallStatus", "installHash", "pipeName", "checks"),
                readOnly: true,
                destructive: false,
                idempotent: true),

            BuildToolDef(
                name: "haa_plan_ap",
                description: compactSchemas ? "Compute AP plan and suggestedDraft." : "Compute deterministic AP regeneration bounds, optimal 1D knapsack stage runs, potion budget, material gaps, and ready-to-preview suggestedDraft (read-only).",
                inputSchema: new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["currentAp"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["maxAp"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["observedAtUtc"] = new JsonObject { ["type"] = "string" },
                        ["nowUtc"] = new JsonObject { ["type"] = "string" },
                        ["targetRemainingAp"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["horizonMinutes"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["stages"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "object" } },
                        ["allowPotions"] = new JsonObject { ["type"] = "boolean" },
                        ["potionStock"] = new JsonObject { ["type"] = "object" },
                        ["materialTargets"] = new JsonObject { ["type"] = "object" },
                        ["ownedItems"] = new JsonObject { ["type"] = "object" },
                        ["targetSpendAp"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["miniPotionAp"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                        ["deviceId"] = new JsonObject { ["type"] = "string" },
                        ["playerSpaceId"] = new JsonObject { ["type"] = "string" },
                        ["languageCode"] = new JsonObject { ["type"] = "string" },
                        ["request"] = new JsonObject { ["type"] = "object" }
                    },
                    ["additionalProperties"] = true
                },
                outputSchema: compactSchemas ? null : BuildGenericObjectOutputSchema("ok", "estimatedApMin", "estimatedApMax", "runs", "totalSpentAp", "expectedRemainingAp", "potionsUsed", "materialGaps", "warnings"),
                readOnly: true,
                destructive: false,
                idempotent: true)
        );

        return new JsonObject { ["tools"] = tools };
    }

    private static JsonObject BuildGenericObjectOutputSchema(params string[] requiredKeys)
    {
        var props = new JsonObject();
        var req = new JsonArray();
        foreach (var k in requiredKeys)
        {
            props[k] = k == "ok"
                ? new JsonObject { ["type"] = "boolean" }
                : new JsonObject();
            req.Add((JsonNode)JsonValue.Create(k));
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = req,
            ["additionalProperties"] = true
        };
    }

    private static JsonObject BuildToolDef(
        string name,
        string description,
        JsonObject inputSchema,
        JsonObject? outputSchema,
        bool readOnly,
        bool destructive,
        bool idempotent)
    {
        var def = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = inputSchema
        };
        if (outputSchema is not null)
        {
            def["outputSchema"] = outputSchema;
            def["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = readOnly,
                ["destructiveHint"] = destructive,
                ["idempotentHint"] = idempotent,
                ["openWorldHint"] = false
            };
        }
        return def;
    }

    private static JsonObject BuildToolResult(bool isError, JsonObject structured)
    {
        if (isError)
        {
            AgentErrorAdvisor.EnrichToolErrorPayload(structured);
        }

        var text = structured.ToJsonString(WireJsonOptions);
        return new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            ),
            ["structuredContent"] = structured,
            ["isError"] = isError
        };
    }

    private static JsonObject BuildResultResponse(JsonNode? idNode, JsonObject result)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["result"] = result
        };
    }

    private static JsonObject BuildErrorResponse(JsonNode? idNode, int code, string message)
    {
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
    }

    private static string? CanonicalIdKey(JsonNode? idNode)
    {
        if (idNode is null) return null;
        return idNode.ToJsonString(WireJsonOptions);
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
