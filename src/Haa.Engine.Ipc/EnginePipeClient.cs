using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Ipc;

public sealed class PipeRpcException : Exception
{
    public string ErrorCode { get; }

    public PipeRpcException(string errorCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// Named Pipe JSON-RPC 2.0 client enforcing PipeOptions.CurrentUserOnly
/// and mapping UnauthorizedAccessException to PRIVILEGE_MISMATCH.
/// </summary>
public sealed class EnginePipeClient
{
    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;

    public EnginePipeClient(string pipeName, TimeSpan? connectTimeout = null)
    {
        _pipeName = pipeName;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(3);
    }

    public string PipeName => _pipeName;

    public Task<PingResult> PingAsync(CancellationToken cancellationToken = default)
        => CallAsync<object?, PingResult>(
            "host.ping",
            null,
            null,
            EngineIpcJsonContext.Default.PingResult,
            cancellationToken);

    public async Task<bool> TryPingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var res = await PingAsync(cancellationToken).ConfigureAwait(false);
            return res.Ok;
        }
        catch
        {
            return false;
        }
    }

    public Task<CatalogDescribeResult> DescribeCatalogAsync(string languageCode = "zh_cn", CancellationToken ct = default)
        => CallAsync(
            "catalog.describe",
            new CatalogDescribeParams(languageCode),
            EngineIpcJsonContext.Default.CatalogDescribeParams,
            EngineJsonContext.Default.CatalogDescribeResult,
            ct);

    public Task<EngineStateSnapshot> GetStateSnapshotAsync(CancellationToken ct = default)
        => CallAsync<object?, EngineStateSnapshot>(
            "state.snapshot",
            null,
            null,
            EngineJsonContext.Default.EngineStateSnapshot,
            ct);

    public Task<DeviceDiscoverResult> DiscoverDevicesAsync(CancellationToken ct = default)
        => CallAsync<object?, DeviceDiscoverResult>(
            "device.discover",
            null,
            null,
            EngineJsonContext.Default.DeviceDiscoverResult,
            ct);

    public Task<ScreenCaptureResult> CaptureScreenAsync(ScreenCaptureRequest request, CancellationToken ct = default)
        => CallAsync(
            "device.capture_screen",
            request,
            EngineJsonContext.Default.ScreenCaptureRequest,
            EngineJsonContext.Default.ScreenCaptureResult,
            ct);

    public Task<RunPreviewResult> PreviewAsync(RunDraft draft, CancellationToken ct = default)
        => CallAsync(
            "run.preview",
            draft,
            EngineJsonContext.Default.RunDraft,
            EngineJsonContext.Default.RunPreviewResult,
            ct);

    public Task<RunSubmitResult> SubmitAsync(RunSubmitRequest request, CancellationToken ct = default)
        => CallAsync(
            "run.submit",
            request,
            EngineJsonContext.Default.RunSubmitRequest,
            EngineJsonContext.Default.RunSubmitResult,
            ct);

    public Task<RunCancelResult> CancelAsync(RunCancelRequest request, CancellationToken ct = default)
        => CallAsync(
            "run.cancel",
            request,
            EngineJsonContext.Default.RunCancelRequest,
            EngineJsonContext.Default.RunCancelResult,
            ct);

    public Task<EventsReadResult> ReadEventsAsync(EventsReadRequest request, CancellationToken ct = default)
        => CallAsync(
            "events.read",
            request,
            EngineJsonContext.Default.EventsReadRequest,
            EngineJsonContext.Default.EventsReadResult,
            ct);

    public Task<InventoryImportResult> ImportInventoryAsync(InventorySnapshotV1 snapshot, CancellationToken ct = default)
        => CallAsync(
            "inventory.import",
            snapshot,
            EngineJsonContext.Default.InventorySnapshotV1,
            EngineJsonContext.Default.InventoryImportResult,
            ct);

    public Task<InventoryQueryResult> QueryInventoryAsync(InventoryQueryRequest request, CancellationToken ct = default)
        => CallAsync(
            "inventory.query",
            request,
            EngineJsonContext.Default.InventoryQueryRequest,
            EngineJsonContext.Default.InventoryQueryResult,
            ct);

    public Task<DiagnosticReport> InspectDiagnosticsAsync(CancellationToken ct = default)
        => CallAsync<object?, DiagnosticReport>(
            "diagnose.inspect",
            null,
            null,
            EngineJsonContext.Default.DiagnosticReport,
            ct);

    public async Task<TResult> CallAsync<TParams, TResult>(
        string method,
        TParams? parameters,
        JsonTypeInfo<TParams>? paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken cancellationToken = default)
    {
        using var pipe = new NamedPipeClientStream(
            ".",
            _pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(_connectTimeout);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PipeRpcException(
                "PRIVILEGE_MISMATCH",
                "Cannot connect to HAA engine pipe due to privilege/ACL mismatch. Align elevation level with the running host.",
                ex);
        }

        JsonElement? paramElement = null;
        if (parameters is not null && paramsTypeInfo is not null)
        {
            var paramBytes = JsonSerializer.SerializeToUtf8Bytes(parameters, paramsTypeInfo);
            using var doc = JsonDocument.Parse(paramBytes);
            paramElement = doc.RootElement.Clone();
        }

        var req = new PipeRpcRequest("2.0", Guid.NewGuid().ToString("N"), method, paramElement);
        var reqJson = JsonSerializer.Serialize(req, EngineIpcJsonContext.Default.PipeRpcRequest);
        await PipeFraming.WriteFrameAsync(pipe, reqJson, cancellationToken).ConfigureAwait(false);

        var respJson = await PipeFraming.ReadFrameAsync(pipe, cancellationToken).ConfigureAwait(false)
            ?? throw new PipeRpcException("EOF", "Pipe server closed connection before sending a response.");

        var resp = JsonSerializer.Deserialize(respJson, EngineIpcJsonContext.Default.PipeRpcResponse)
            ?? throw new PipeRpcException("INVALID_RESPONSE", "Empty JSON-RPC response.");

        if (resp.Error is not null)
            throw new PipeRpcException(resp.Error.ErrorCode ?? "RPC_ERROR", resp.Error.Message);

        if (resp.Result is null)
            throw new PipeRpcException("EMPTY_RESULT", "JSON-RPC response contained neither result nor error.");

        var result = resp.Result.Deserialize(resultTypeInfo);
        if (result is null)
            throw new PipeRpcException("DESERIALIZE_FAILED", $"Failed to deserialize result for method '{method}'.");
        return result;
    }
}
