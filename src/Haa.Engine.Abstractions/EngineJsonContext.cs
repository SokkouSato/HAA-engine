using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haa.Engine.Abstractions;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(OptionValue))]
[JsonSerializable(typeof(CatalogDescribeResult))]
[JsonSerializable(typeof(RunDraft))]
[JsonSerializable(typeof(TaskDraft))]
[JsonSerializable(typeof(RunPreviewResult))]
[JsonSerializable(typeof(CompiledCommitment))]
[JsonSerializable(typeof(RunSubmitRequest))]
[JsonSerializable(typeof(RunSubmitResult))]
[JsonSerializable(typeof(RunCancelRequest))]
[JsonSerializable(typeof(RunCancelResult))]
[JsonSerializable(typeof(ExecutionLedgerDocument))]
[JsonSerializable(typeof(RunEventRecord))]
[JsonSerializable(typeof(EventsReadRequest))]
[JsonSerializable(typeof(EventsReadResult))]
[JsonSerializable(typeof(AppStateSnapshot))]
[JsonSerializable(typeof(EngineStateSnapshot))]
[JsonSerializable(typeof(InventorySnapshotV1))]
[JsonSerializable(typeof(InventoryStoreDocument))]
[JsonSerializable(typeof(InventoryImportResult))]
[JsonSerializable(typeof(InventorySummary))]
[JsonSerializable(typeof(InventoryQueryRequest))]
[JsonSerializable(typeof(InventoryQueryResult))]
[JsonSerializable(typeof(EngineEvent))]
[JsonSerializable(typeof(DeviceDiscoverResult))]
[JsonSerializable(typeof(ScreenCaptureRequest))]
[JsonSerializable(typeof(ScreenCaptureResult))]
[JsonSerializable(typeof(DiagnosticCheck))]
[JsonSerializable(typeof(LedgerDiagnosticSummary))]
[JsonSerializable(typeof(DiagnosticReport))]
[JsonSerializable(typeof(HaaConfig))]
public sealed partial class EngineJsonContext : JsonSerializerContext;
