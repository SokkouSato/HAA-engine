using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Ipc;

/// <summary>
/// Named Pipe JSON-RPC 2.0 server with PipeOptions.CurrentUserOnly and pre-allocated
/// next listener instance to eliminate accept gaps under concurrent client connections.
/// </summary>
public sealed class EnginePipeServer : IAsyncDisposable
{
    private const int AcceptConcurrency = 4;

    private readonly EngineRuntime _runtime;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<long, Task> _connectionTasks = new();
    private long _nextConnId;
    private List<Task>? _acceptLoopTasks;

    public EnginePipeServer(EngineRuntime runtime, string? pipeName = null)
    {
        _runtime = runtime;
        _pipeName = string.IsNullOrWhiteSpace(pipeName)
            ? PathHashing.BuildEnginePipeName(runtime.RootDirectory)
            : pipeName.Trim();
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        if (_acceptLoopTasks is not null)
            return;

        // Pre-allocate multiple concurrent listeners synchronously before Start() returns,
        // so bursty concurrent clients immediately find listening pipe instances without
        // accept gaps or ThreadPool starvation on low-core hosts.
        var loops = new List<Task>(AcceptConcurrency);
        for (var i = 0; i < AcceptConcurrency; i++)
        {
            var initial = CreateListener();
            loops.Add(AcceptLoopAsync(initial));
        }
        _acceptLoopTasks = loops;
    }

    private NamedPipeServerStream CreateListener()
    {
        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream firstListener)
    {
        NamedPipeServerStream? active = firstListener;
        NamedPipeServerStream? standby = null;

        try
        {
            // Keep one pre-allocated standby instance ready per accept slot.
            standby = CreateListener();

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await active.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    await active.DisposeAsync().ConfigureAwait(false);
                    active = standby;
                    standby = CreateListener();
                    continue;
                }

                var connected = active;
                // Immediately promote standby and pre-allocate a fresh standby (zero accept gap).
                active = standby;
                standby = CreateListener();

                var connId = Interlocked.Increment(ref _nextConnId);
                var task = Task.Run(() => HandleConnectionAsync(connected));
                _connectionTasks[connId] = task;
                _ = task.ContinueWith(
                    _ => _connectionTasks.TryRemove(connId, out Task? _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        finally
        {
            if (active is not null)
                await active.DisposeAsync().ConfigureAwait(false);
            if (standby is not null)
                await standby.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        {
            try
            {
                while (!_cts.IsCancellationRequested && pipe.IsConnected)
                {
                    var frame = await PipeFraming.ReadFrameAsync(pipe, _cts.Token).ConfigureAwait(false);
                    if (frame is null)
                        break;

                    var response = await DispatchFrameAsync(frame, _cts.Token).ConfigureAwait(false);
                    if (response is not null)
                    {
                        var outJson = JsonSerializer.Serialize(response, EngineIpcJsonContext.Default.PipeRpcResponse);
                        await PipeFraming.WriteFrameAsync(pipe, outJson, _cts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Server shutting down.
            }
            catch (IOException)
            {
                // Client disconnected.
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[haa-ipc] Connection error: {ex.Message}");
            }
        }
    }

    private async Task<PipeRpcResponse?> DispatchFrameAsync(string frame, CancellationToken ct)
    {
        PipeRpcRequest? req;
        try
        {
            req = JsonSerializer.Deserialize(frame, EngineIpcJsonContext.Default.PipeRpcRequest);
        }
        catch (Exception ex)
        {
            return new PipeRpcResponse("2.0", null, null, new PipeRpcError(-32700, $"Parse error: {ex.Message}", "PARSE_ERROR"));
        }

        if (req is null || !string.Equals(req.Jsonrpc, "2.0", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(req.Method))
        {
            return new PipeRpcResponse("2.0", req?.Id, null, new PipeRpcError(-32600, "Invalid JSON-RPC 2.0 request.", "INVALID_REQUEST"));
        }

        try
        {
            JsonNode? resultNode = req.Method switch
            {
                "host.ping" => ToNode(
                    new PingResult(
                        Ok: true,
                        PipeName: _pipeName,
                        InstallHash: _runtime.InstallHash,
                        ServerTimeUtc: DateTimeOffset.UtcNow,
                        BackendMode: _runtime.BackendMode,
                        HasRunnerLease: _runtime.Ledger.HasRunnerLease,
                        RootDirectory: _runtime.RootDirectory,
                        AssetsDirectory: _runtime.AssetsDirectory),
                    EngineIpcJsonContext.Default.PingResult),

                "catalog.describe" => HandleCatalogDescribe(req.Params),

                "state.snapshot" => ToNode(
                    _runtime.GetStateSnapshot(),
                    EngineJsonContext.Default.EngineStateSnapshot),

                "device.discover" => ToNode(
                    await _runtime.Devices.DiscoverAsync(ct).ConfigureAwait(false),
                    EngineJsonContext.Default.DeviceDiscoverResult),

                "device.capture_screen" => await HandleCaptureScreenAsync(req.Params, ct).ConfigureAwait(false),

                "run.preview" => HandleRunPreview(req.Params),

                "run.submit" => await HandleRunSubmitAsync(req.Params, ct).ConfigureAwait(false),

                "run.cancel" => await HandleRunCancelAsync(req.Params, ct).ConfigureAwait(false),

                "events.read" => await HandleEventsReadAsync(req.Params, ct).ConfigureAwait(false),

                "inventory.import" => HandleInventoryImport(req.Params),

                "inventory.query" => HandleInventoryQuery(req.Params),

                "diagnose.inspect" => ToNode(
                    await _runtime.InspectDiagnosticsAsync(cancellationToken: ct).ConfigureAwait(false),
                    EngineJsonContext.Default.DiagnosticReport),

                _ => null
            };

            if (resultNode is null)
            {
                return new PipeRpcResponse(
                    "2.0",
                    req.Id,
                    null,
                    new PipeRpcError(-32601, $"Method not found: '{req.Method}'.", "METHOD_NOT_FOUND"));
            }

            return new PipeRpcResponse("2.0", req.Id, resultNode, null);
        }
        catch (JsonException ex)
        {
            return new PipeRpcResponse(
                "2.0",
                req.Id,
                null,
                new PipeRpcError(-32602, $"Invalid params: {ex.Message}", "INVALID_PARAMS"));
        }
        catch (Exception ex)
        {
            return new PipeRpcResponse(
                "2.0",
                req.Id,
                null,
                new PipeRpcError(-32000, ex.Message, "INTERNAL_ERROR"));
        }
    }

    private JsonNode HandleCatalogDescribe(JsonElement? p)
    {
        var lang = "zh_cn";
        if (p.HasValue && p.Value.ValueKind == JsonValueKind.Object)
        {
            var parsed = p.Value.Deserialize(EngineIpcJsonContext.Default.CatalogDescribeParams);
            if (!string.IsNullOrWhiteSpace(parsed?.LanguageCode))
                lang = parsed.LanguageCode;
        }
        return ToNode(_runtime.DescribeCatalog(lang), EngineJsonContext.Default.CatalogDescribeResult);
    }

    private async Task<JsonNode> HandleCaptureScreenAsync(JsonElement? p, CancellationToken ct)
    {
        var req = RequireParams(p, EngineJsonContext.Default.ScreenCaptureRequest);
        var res = await _runtime.Devices.CaptureScreenAsync(req.DeviceId, req.Reason, ct).ConfigureAwait(false);
        return ToNode(res, EngineJsonContext.Default.ScreenCaptureResult);
    }

    private JsonNode HandleRunPreview(JsonElement? p)
    {
        var draft = RequireParams(p, EngineJsonContext.Default.RunDraft);
        var res = _runtime.Coordinator.Preview(draft);
        return ToNode(res, EngineJsonContext.Default.RunPreviewResult);
    }

    private async Task<JsonNode> HandleRunSubmitAsync(JsonElement? p, CancellationToken ct)
    {
        var req = RequireParams(p, EngineJsonContext.Default.RunSubmitRequest);
        var res = await _runtime.Coordinator.SubmitAsync(req, cancellationToken: ct).ConfigureAwait(false);
        return ToNode(res, EngineJsonContext.Default.RunSubmitResult);
    }

    private async Task<JsonNode> HandleRunCancelAsync(JsonElement? p, CancellationToken ct)
    {
        var req = RequireParams(p, EngineJsonContext.Default.RunCancelRequest);
        var res = await _runtime.Coordinator.CancelAsync(req, ct).ConfigureAwait(false);
        return ToNode(res, EngineJsonContext.Default.RunCancelResult);
    }

    private async Task<JsonNode> HandleEventsReadAsync(JsonElement? p, CancellationToken ct)
    {
        var req = p.HasValue && p.Value.ValueKind == JsonValueKind.Object
            ? p.Value.Deserialize(EngineJsonContext.Default.EventsReadRequest) ?? new EventsReadRequest()
            : new EventsReadRequest();
        var res = await _runtime.Coordinator.ReadEventsAsync(req, ct).ConfigureAwait(false);
        return ToNode(res, EngineJsonContext.Default.EventsReadResult);
    }

    private JsonNode HandleInventoryImport(JsonElement? p)
    {
        var snap = RequireParams(p, EngineJsonContext.Default.InventorySnapshotV1);
        var res = _runtime.Inventory.Import(snap);
        return ToNode(res, EngineJsonContext.Default.InventoryImportResult);
    }

    private JsonNode HandleInventoryQuery(JsonElement? p)
    {
        var req = p.HasValue && p.Value.ValueKind == JsonValueKind.Object
            ? p.Value.Deserialize(EngineJsonContext.Default.InventoryQueryRequest) ?? new InventoryQueryRequest()
            : new InventoryQueryRequest();
        var res = _runtime.Inventory.Query(req);
        return ToNode(res, EngineJsonContext.Default.InventoryQueryResult);
    }

    private static T RequireParams<T>(JsonElement? p, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        if (!p.HasValue || p.Value.ValueKind != JsonValueKind.Object)
            throw new JsonException("Params object is required.");
        return p.Value.Deserialize(typeInfo) ?? throw new JsonException("Failed to deserialize params.");
    }

    private static JsonNode ToNode<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        => JsonSerializer.SerializeToNode(value, typeInfo)
           ?? throw new InvalidOperationException("Serialization produced null node.");

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_acceptLoopTasks is not null)
        {
            try
            {
                await Task.WhenAll(_acceptLoopTasks).ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown cancellation.
            }
        }

        if (!_connectionTasks.IsEmpty)
        {
            try
            {
                await Task.WhenAll(_connectionTasks.Values).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore hung client connections on shutdown.
            }
        }

        _cts.Dispose();
    }
}
