using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haa.Engine.Abstractions;

public sealed class FlexibleStringIdConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? "",
            JsonTokenType.Number when reader.TryGetInt64(out var l) => l.ToString(CultureInfo.InvariantCulture),
            JsonTokenType.Number => reader.GetDouble().ToString(CultureInfo.InvariantCulture),
            _ => throw new JsonException($"Expected string or integer ID, got {reader.TokenType}.")
        };
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        => writer.WriteStringValue(value);
}

public sealed class InventoryResourceValueConverter : JsonConverter<InventoryResourceValue?>
{
    public override InventoryResourceValue? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;

        if (reader.TokenType == JsonTokenType.Number)
        {
            var val = reader.GetInt64();
            return new InventoryResourceValue(val);
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            long value = 0;
            var hasValue = false;
            long? upperLimit = null;
            DateTimeOffset? observedAtUtc = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("Expected property name in InventoryResourceValue.");

                var prop = reader.GetString() ?? "";
                reader.Read();

                if (string.Equals(prop, "value", StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.TokenType == JsonTokenType.Number)
                    {
                        value = reader.GetInt64();
                        hasValue = true;
                    }
                }
                else if (string.Equals(prop, "upperLimit", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prop, "upper_limit", StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.TokenType == JsonTokenType.Number)
                        upperLimit = reader.GetInt64();
                }
                else if (string.Equals(prop, "observedAtUtc", StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.TokenType == JsonTokenType.String &&
                        DateTimeOffset.TryParse(reader.GetString(), out var dt))
                    {
                        observedAtUtc = dt.ToUniversalTime();
                    }
                }
                else
                {
                    reader.Skip();
                }
            }

            return hasValue ? new InventoryResourceValue(value, upperLimit, observedAtUtc) : null;
        }

        throw new JsonException($"Unsupported token '{reader.TokenType}' for InventoryResourceValue.");
    }

    public override void Write(Utf8JsonWriter writer, InventoryResourceValue? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteNumber("value", value.Value);
        if (value.UpperLimit.HasValue)
            writer.WriteNumber("upperLimit", value.UpperLimit.Value);
        if (value.ObservedAtUtc.HasValue)
            writer.WriteString("observedAtUtc", value.ObservedAtUtc.Value);
        writer.WriteEndObject();
    }
}

[JsonConverter(typeof(InventoryResourceValueConverter))]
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
    [property: JsonConverter(typeof(FlexibleStringIdConverter))] string CardId,
    int? Level = null,
    int? LimitBreak = null,
    int? SkillLevel = null,
    DateTimeOffset? ObservedAtUtc = null);

public sealed record InventoryArCardEntry(
    [property: JsonConverter(typeof(FlexibleStringIdConverter))] string ArId,
    int? Level = null,
    int? LimitBreak = null,
    DateTimeOffset? ObservedAtUtc = null);

public sealed record InventoryProvenance(
    string? Tool = null,
    string? CaptureTool = null,
    string? Version = null,
    string? CaptureMethod = null,
    IReadOnlyList<string>? Endpoints = null,
    string? Notes = null);

public sealed record InventorySnapshotV1(
    int SchemaVersion,
    string EventId,
    DateTimeOffset CapturedAtUtc,
    string Source,
    string PlayerSpaceId,
    string Scope,
    IReadOnlyDictionary<string, InventoryResourceValue?>? Resources = null,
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
