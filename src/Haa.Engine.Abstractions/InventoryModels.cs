using System.Text.Json.Serialization;

namespace Haa.Engine.Abstractions;

public sealed record InventoryResourceValue(
    long Value,
    long? UpperLimit = null,
    DateTimeOffset? ObservedAtUtc = null);

public sealed record InventoryItemEntry(
    int Quantity,
    string? Name = null,
    string? Category = null,
    DateTimeOffset? ObservedAtUtc = null);

public sealed record InventoryCharacterEntry(
    string CardId,
    int? Level = null,
    int? LimitBreak = null,
    int? SkillLevel = null,
    DateTimeOffset? ObservedAtUtc = null);

public sealed record InventoryArCardEntry(
    string ArId,
    int? Level = null,
    int? LimitBreak = null,
    DateTimeOffset? ObservedAtUtc = null);

public sealed record InventoryProvenance(
    string? Tool = null,
    string? Version = null,
    string? CaptureMethod = null,
    string? Notes = null);

public sealed record InventorySnapshotV1(
    int SchemaVersion,
    string EventId,
    DateTimeOffset CapturedAtUtc,
    string Source,
    string PlayerSpaceId,
    string Scope,
    IReadOnlyDictionary<string, InventoryResourceValue>? Resources = null,
    IReadOnlyDictionary<string, InventoryItemEntry>? Items = null,
    IReadOnlyList<InventoryCharacterEntry>? Characters = null,
    IReadOnlyList<InventoryArCardEntry>? ArCards = null,
    InventoryProvenance? Provenance = null);

public sealed class StoredInventoryFact<T>
{
    public T Value { get; set; } = default!;
    public DateTimeOffset ObservedAtUtc { get; set; }
    public string Source { get; set; } = "";
    public string EventId { get; set; } = "";
}

public sealed class InventoryPlayerSpaceDocument
{
    public string PlayerSpaceId { get; set; } = "default";
    public DateTimeOffset? LastCapturedAtUtc { get; set; }
    public Dictionary<string, StoredInventoryFact<InventoryResourceValue>> Resources { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, StoredInventoryFact<InventoryItemEntry>> Items { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, StoredInventoryFact<InventoryCharacterEntry>> Characters { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, StoredInventoryFact<InventoryArCardEntry>> ArCards { get; set; } = new(StringComparer.Ordinal);
    public List<string> AppliedEventIds { get; set; } = [];
}

public sealed class InventoryStoreDocument
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, InventoryPlayerSpaceDocument> Spaces { get; set; } = new(StringComparer.Ordinal);
}

public sealed record InventoryImportResult(
    bool Ok,
    string? ErrorCode,
    string? Message,
    string? EventId,
    string? PlayerSpaceId,
    string? Scope,
    bool Duplicate,
    int AppliedCount,
    int SkippedStaleCount,
    int PrunedCount,
    int TotalItems,
    int TotalCharacters,
    int TotalArCards);

public sealed record InventorySpaceSummary(
    string PlayerSpaceId,
    DateTimeOffset? LastCapturedAtUtc,
    int ItemCount,
    int CharacterCount,
    int ArCardCount,
    IReadOnlyList<string> ResourceKeys);

public sealed record InventorySummary(
    IReadOnlyList<InventorySpaceSummary> PlayerSpaces,
    int TotalEventsApplied);
