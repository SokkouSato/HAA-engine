using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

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
    DateTimeOffset ServerTimeUtc,
    string? BackendMode = null,
    bool? HasRunnerLease = null,
    string? RootDirectory = null,
    string? AssetsDirectory = null);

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
public sealed partial class EngineIpcJsonContext : JsonSerializerContext;
