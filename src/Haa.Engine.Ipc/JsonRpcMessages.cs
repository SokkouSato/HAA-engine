using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Haa.Engine.Abstractions;

namespace Haa.Engine.Ipc;

public sealed record PipeRpcRequest(
    string Jsonrpc,
    string? Id,
    string Method,
    JsonElement? Params = null);

public sealed record PipeRpcError(
    int Code,
    string Message,
    string? ErrorCode = null);

public sealed record PipeRpcResponse(
    string Jsonrpc,
    string? Id,
    JsonNode? Result = null,
    PipeRpcError? Error = null);

public sealed record CatalogDescribeParams(string? LanguageCode = null);

public sealed record PingResult(
    bool Ok,
    string PipeName,
    string InstallHash,
    DateTimeOffset ServerTimeUtc);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(PipeRpcRequest))]
[JsonSerializable(typeof(PipeRpcResponse))]
[JsonSerializable(typeof(PipeRpcError))]
[JsonSerializable(typeof(CatalogDescribeParams))]
[JsonSerializable(typeof(PingResult))]
[JsonSerializable(typeof(CatalogDescribeResult))]
[JsonSerializable(typeof(EngineStateSnapshot))]
[JsonSerializable(typeof(DeviceDiscoverResult))]
[JsonSerializable(typeof(ScreenCaptureRequest))]
[JsonSerializable(typeof(ScreenCaptureResult))]
[JsonSerializable(typeof(RunDraft))]
[JsonSerializable(typeof(RunPreviewResult))]
[JsonSerializable(typeof(RunSubmitRequest))]
[JsonSerializable(typeof(RunSubmitResult))]
[JsonSerializable(typeof(RunCancelRequest))]
[JsonSerializable(typeof(RunCancelResult))]
[JsonSerializable(typeof(EventsReadRequest))]
[JsonSerializable(typeof(EventsReadResult))]
[JsonSerializable(typeof(InventorySnapshotV1))]
[JsonSerializable(typeof(InventoryImportResult))]
[JsonSerializable(typeof(InventoryQueryRequest))]
[JsonSerializable(typeof(InventoryQueryResult))]
[JsonSerializable(typeof(DiagnosticCheck))]
[JsonSerializable(typeof(LedgerDiagnosticSummary))]
[JsonSerializable(typeof(DiagnosticReport))]
public sealed partial class EngineIpcJsonContext : JsonSerializerContext;
