using System.Text;
using System.Text.Json;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Persists and merges `haa.inventory.v1` snapshots (shared contract with HAA-mitm-reader)
/// with idempotent eventId deduplication, monotonic timestamp protection, and partial/full scoping.
/// </summary>
public sealed class InventoryStore
{
    public const int SupportedSchemaVersion = 1;
    public static readonly TimeSpan FutureSkewTolerance = TimeSpan.FromSeconds(5);

    private readonly object _lock = new();
    private readonly string _storePath;
    private readonly InventoryStoreDocument _doc;

    public InventoryStore(string rootDirectory)
    {
        var invDir = Path.Combine(Path.GetFullPath(rootDirectory), "data", "inventory");
        Directory.CreateDirectory(invDir);
        _storePath = Path.Combine(invDir, "inventory.json");
        _doc = LoadOrInitialize();
    }

    public string StorePath => _storePath;

    public InventoryImportResult Import(InventorySnapshotV1 snapshot, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;

        if (snapshot.SchemaVersion != SupportedSchemaVersion)
        {
            return Error("UNSUPPORTED_SCHEMA_VERSION", $"Expected schemaVersion={SupportedSchemaVersion}, got {snapshot.SchemaVersion}.", snapshot);
        }
        if (string.IsNullOrWhiteSpace(snapshot.EventId))
        {
            return Error("INVALID_EVENT_ID", "eventId is required.", snapshot);
        }
        if (string.IsNullOrWhiteSpace(snapshot.Source))
        {
            return Error("INVALID_SOURCE", "source is required.", snapshot);
        }
        if (string.IsNullOrWhiteSpace(snapshot.PlayerSpaceId))
        {
            return Error("INVALID_PLAYER_SPACE", "playerSpaceId is required.", snapshot);
        }

        var scope = (snapshot.Scope ?? "").Trim().ToLowerInvariant();
        if (scope is not ("partial" or "full"))
        {
            return Error("INVALID_SCOPE", $"scope must be 'partial' or 'full', got '{snapshot.Scope}'.", snapshot);
        }

        var capturedAt = snapshot.CapturedAtUtc.ToUniversalTime();
        if (capturedAt > now + FutureSkewTolerance)
        {
            return Error("FUTURE_TIMESTAMP_REJECTED", $"capturedAtUtc '{capturedAt:O}' is in the future relative to '{now:O}'.", snapshot);
        }

        var eventId = snapshot.EventId.Trim();
        var spaceId = snapshot.PlayerSpaceId.Trim();
        var source = snapshot.Source.Trim();

        lock (_lock)
        {
            if (!_doc.Spaces.TryGetValue(spaceId, out var space))
            {
                space = new InventoryPlayerSpaceDocument { PlayerSpaceId = spaceId };
                _doc.Spaces[spaceId] = space;
            }

            if (space.AppliedEventIds.Contains(eventId, StringComparer.Ordinal))
            {
                return new InventoryImportResult(
                    Ok: true,
                    ErrorCode: null,
                    Message: $"Snapshot eventId '{eventId}' already applied (idempotent duplicate).",
                    EventId: eventId,
                    PlayerSpaceId: spaceId,
                    Scope: scope,
                    Duplicate: true,
                    AppliedCount: 0,
                    SkippedStaleCount: 0,
                    PrunedCount: 0,
                    TotalItems: space.Items.Count,
                    TotalCharacters: space.Characters.Count,
                    TotalArCards: space.ArCards.Count);
            }

            var applied = 0;
            var skippedStale = 0;
            var pruned = 0;

            // Validate and merge resources.
            if (snapshot.Resources is not null)
            {
                foreach (var (resKey, resVal) in snapshot.Resources)
                {
                    if (string.IsNullOrWhiteSpace(resKey) || resVal is null) continue;
                    var obsAt = (resVal.ObservedAtUtc ?? capturedAt).ToUniversalTime();
                    if (obsAt > now + FutureSkewTolerance)
                        return Error("FUTURE_TIMESTAMP_REJECTED", $"Resource '{resKey}' has future observedAtUtc '{obsAt:O}'.", snapshot);

                    if (ShouldApply(space.Resources, resKey, obsAt))
                    {
                        space.Resources[resKey] = new StoredInventoryFact<InventoryResourceValue>
                        {
                            Value = resVal with { ObservedAtUtc = obsAt },
                            ObservedAtUtc = obsAt,
                            Source = source,
                            EventId = eventId
                        };
                        applied++;
                    }
                    else
                    {
                        skippedStale++;
                    }
                }
            }

            // Merge items.
            var incomingItemIds = new HashSet<string>(StringComparer.Ordinal);
            if (snapshot.Items is not null)
            {
                foreach (var (itemId, entry) in snapshot.Items)
                {
                    if (string.IsNullOrWhiteSpace(itemId)) continue;
                    incomingItemIds.Add(itemId);
                    var obsAt = (entry.ObservedAtUtc ?? capturedAt).ToUniversalTime();
                    if (obsAt > now + FutureSkewTolerance)
                        return Error("FUTURE_TIMESTAMP_REJECTED", $"Item '{itemId}' has future observedAtUtc '{obsAt:O}'.", snapshot);

                    if (ShouldApply(space.Items, itemId, obsAt))
                    {
                        space.Items[itemId] = new StoredInventoryFact<InventoryItemEntry>
                        {
                            Value = entry with { ObservedAtUtc = obsAt },
                            ObservedAtUtc = obsAt,
                            Source = source,
                            EventId = eventId
                        };
                        applied++;
                    }
                    else
                    {
                        skippedStale++;
                    }
                }
            }

            // Merge characters.
            var incomingCharIds = new HashSet<string>(StringComparer.Ordinal);
            if (snapshot.Characters is not null)
            {
                foreach (var ch in snapshot.Characters)
                {
                    if (string.IsNullOrWhiteSpace(ch.CardId)) continue;
                    var cardId = ch.CardId.Trim();
                    incomingCharIds.Add(cardId);
                    var obsAt = (ch.ObservedAtUtc ?? capturedAt).ToUniversalTime();
                    if (obsAt > now + FutureSkewTolerance)
                        return Error("FUTURE_TIMESTAMP_REJECTED", $"Character '{cardId}' has future observedAtUtc '{obsAt:O}'.", snapshot);

                    if (ShouldApply(space.Characters, cardId, obsAt))
                    {
                        space.Characters[cardId] = new StoredInventoryFact<InventoryCharacterEntry>
                        {
                            Value = ch with { CardId = cardId, ObservedAtUtc = obsAt },
                            ObservedAtUtc = obsAt,
                            Source = source,
                            EventId = eventId
                        };
                        applied++;
                    }
                    else
                    {
                        skippedStale++;
                    }
                }
            }

            // Merge AR cards.
            var incomingArIds = new HashSet<string>(StringComparer.Ordinal);
            if (snapshot.ArCards is not null)
            {
                foreach (var ar in snapshot.ArCards)
                {
                    if (string.IsNullOrWhiteSpace(ar.ArId)) continue;
                    var arId = ar.ArId.Trim();
                    incomingArIds.Add(arId);
                    var obsAt = (ar.ObservedAtUtc ?? capturedAt).ToUniversalTime();
                    if (obsAt > now + FutureSkewTolerance)
                        return Error("FUTURE_TIMESTAMP_REJECTED", $"AR card '{arId}' has future observedAtUtc '{obsAt:O}'.", snapshot);

                    if (ShouldApply(space.ArCards, arId, obsAt))
                    {
                        space.ArCards[arId] = new StoredInventoryFact<InventoryArCardEntry>
                        {
                            Value = ar with { ArId = arId, ObservedAtUtc = obsAt },
                            ObservedAtUtc = obsAt,
                            Source = source,
                            EventId = eventId
                        };
                        applied++;
                    }
                    else
                    {
                        skippedStale++;
                    }
                }
            }

            // Full scope prunes absent facts ONLY if they are strictly older than snapshot.CapturedAtUtc.
            if (scope == "full")
            {
                pruned += PruneOlderAbsent(space.Items, incomingItemIds, capturedAt);
                pruned += PruneOlderAbsent(space.Characters, incomingCharIds, capturedAt);
                pruned += PruneOlderAbsent(space.ArCards, incomingArIds, capturedAt);
            }

            space.AppliedEventIds.Add(eventId);
            if (!space.LastCapturedAtUtc.HasValue || capturedAt > space.LastCapturedAtUtc.Value)
                space.LastCapturedAtUtc = capturedAt;

            PersistLocked();

            return new InventoryImportResult(
                Ok: true,
                ErrorCode: null,
                Message: $"Imported haa.inventory.v1 snapshot '{eventId}' ({scope}).",
                EventId: eventId,
                PlayerSpaceId: spaceId,
                Scope: scope,
                Duplicate: false,
                AppliedCount: applied,
                SkippedStaleCount: skippedStale,
                PrunedCount: pruned,
                TotalItems: space.Items.Count,
                TotalCharacters: space.Characters.Count,
                TotalArCards: space.ArCards.Count);
        }
    }

    public InventoryPlayerSpaceDocument? GetPlayerSpace(string playerSpaceId)
    {
        lock (_lock)
        {
            return _doc.Spaces.TryGetValue(playerSpaceId, out var space) ? space : null;
        }
    }

    public InventorySummary GetSummary()
    {
        lock (_lock)
        {
            var spaces = _doc.Spaces.Values
                .OrderBy(s => s.PlayerSpaceId, StringComparer.Ordinal)
                .Select(s => new InventorySpaceSummary(
                    PlayerSpaceId: s.PlayerSpaceId,
                    LastCapturedAtUtc: s.LastCapturedAtUtc,
                    ItemCount: s.Items.Count,
                    CharacterCount: s.Characters.Count,
                    ArCardCount: s.ArCards.Count,
                    ResourceKeys: s.Resources.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList()))
                .ToList();

            var totalEvents = _doc.Spaces.Values.Sum(s => s.AppliedEventIds.Count);
            return new InventorySummary(spaces, totalEvents);
        }
    }

    public InventoryQueryResult Query(InventoryQueryRequest? request = null)
    {
        var req = request ?? new InventoryQueryRequest();
        if (req.MinQuantity is < 0)
        {
            return new InventoryQueryResult(
                Ok: false,
                ErrorCode: "INVALID_QUERY_FILTER",
                Message: "minQuantity must be >= 0.",
                TotalSpacesMatched: 0,
                ReturnedResourceCount: 0,
                ReturnedItemCount: 0,
                ReturnedCharacterCount: 0,
                ReturnedArCardCount: 0,
                Truncated: false,
                Spaces: []);
        }

        var limit = req.Limit <= 0 ? 200 : Math.Clamp(req.Limit, 1, 2000);
        var playerSpaceFilter = string.IsNullOrWhiteSpace(req.PlayerSpaceId) ? null : req.PlayerSpaceId.Trim();
        var itemIdFilter = string.IsNullOrWhiteSpace(req.ItemId) ? null : req.ItemId.Trim();
        var nameContainsFilter = string.IsNullOrWhiteSpace(req.NameContains) ? null : req.NameContains.Trim();
        var categoryFilter = string.IsNullOrWhiteSpace(req.Category) ? null : req.Category.Trim();
        var cardIdFilter = string.IsNullOrWhiteSpace(req.CardId) ? null : req.CardId.Trim();
        var arIdFilter = string.IsNullOrWhiteSpace(req.ArId) ? null : req.ArId.Trim();

        lock (_lock)
        {
            IEnumerable<InventoryPlayerSpaceDocument> candidateSpaces = _doc.Spaces.Values
                .OrderBy(s => s.PlayerSpaceId, StringComparer.Ordinal);

            if (playerSpaceFilter is not null)
            {
                candidateSpaces = candidateSpaces.Where(s =>
                    string.Equals(s.PlayerSpaceId, playerSpaceFilter, StringComparison.Ordinal));
            }

            var matchedSpaces = candidateSpaces.ToList();
            var spaceResults = new List<InventoryQuerySpaceResult>(matchedSpaces.Count);

            var remaining = limit;
            var truncated = false;
            var totalResources = 0;
            var totalItems = 0;
            var totalChars = 0;
            var totalAr = 0;

            foreach (var space in matchedSpaces)
            {
                var resources = new List<InventoryQueriedResource>();
                if (req.IncludeResources)
                {
                    foreach (var (key, fact) in space.Resources.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        if (remaining <= 0)
                        {
                            truncated = true;
                            break;
                        }

                        resources.Add(new InventoryQueriedResource(
                            Key: key,
                            Value: fact.Value.Value,
                            UpperLimit: fact.Value.UpperLimit,
                            ObservedAtUtc: fact.ObservedAtUtc,
                            Source: fact.Source,
                            EventId: fact.EventId));
                        remaining--;
                        totalResources++;
                    }
                }

                var items = new List<InventoryQueriedItem>();
                if (req.IncludeItems)
                {
                    foreach (var (itemId, fact) in space.Items.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        if (itemIdFilter is not null && !string.Equals(itemId, itemIdFilter, StringComparison.Ordinal))
                            continue;
                        if (nameContainsFilter is not null &&
                            (string.IsNullOrEmpty(fact.Value.Name) ||
                             !fact.Value.Name.Contains(nameContainsFilter, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        if (categoryFilter is not null &&
                            !string.Equals(fact.Value.Category, categoryFilter, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (req.MinQuantity.HasValue && fact.Value.Quantity < req.MinQuantity.Value)
                            continue;

                        if (remaining <= 0)
                        {
                            truncated = true;
                            break;
                        }

                        items.Add(new InventoryQueriedItem(
                            ItemId: itemId,
                            Quantity: fact.Value.Quantity,
                            Name: fact.Value.Name,
                            Category: fact.Value.Category,
                            ObservedAtUtc: fact.ObservedAtUtc,
                            Source: fact.Source,
                            EventId: fact.EventId));
                        remaining--;
                        totalItems++;
                    }
                }

                var characters = new List<InventoryQueriedCharacter>();
                if (req.IncludeCharacters)
                {
                    foreach (var (cardId, fact) in space.Characters.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        if (cardIdFilter is not null && !string.Equals(cardId, cardIdFilter, StringComparison.Ordinal))
                            continue;

                        if (remaining <= 0)
                        {
                            truncated = true;
                            break;
                        }

                        characters.Add(new InventoryQueriedCharacter(
                            CardId: cardId,
                            Level: fact.Value.Level,
                            LimitBreak: fact.Value.LimitBreak,
                            SkillLevel: fact.Value.SkillLevel,
                            ObservedAtUtc: fact.ObservedAtUtc,
                            Source: fact.Source,
                            EventId: fact.EventId));
                        remaining--;
                        totalChars++;
                    }
                }

                var arCards = new List<InventoryQueriedArCard>();
                if (req.IncludeArCards)
                {
                    foreach (var (arId, fact) in space.ArCards.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        if (arIdFilter is not null && !string.Equals(arId, arIdFilter, StringComparison.Ordinal))
                            continue;

                        if (remaining <= 0)
                        {
                            truncated = true;
                            break;
                        }

                        arCards.Add(new InventoryQueriedArCard(
                            ArId: arId,
                            Level: fact.Value.Level,
                            LimitBreak: fact.Value.LimitBreak,
                            ObservedAtUtc: fact.ObservedAtUtc,
                            Source: fact.Source,
                            EventId: fact.EventId));
                        remaining--;
                        totalAr++;
                    }
                }

                spaceResults.Add(new InventoryQuerySpaceResult(
                    PlayerSpaceId: space.PlayerSpaceId,
                    LastCapturedAtUtc: space.LastCapturedAtUtc,
                    Resources: resources,
                    Items: items,
                    Characters: characters,
                    ArCards: arCards));
            }

            return new InventoryQueryResult(
                Ok: true,
                ErrorCode: null,
                Message: $"Queried {matchedSpaces.Count} player space(s).",
                TotalSpacesMatched: matchedSpaces.Count,
                ReturnedResourceCount: totalResources,
                ReturnedItemCount: totalItems,
                ReturnedCharacterCount: totalChars,
                ReturnedArCardCount: totalAr,
                Truncated: truncated,
                Spaces: spaceResults);
        }
    }

    private static bool ShouldApply<T>(
        Dictionary<string, StoredInventoryFact<T>> table,
        string key,
        DateTimeOffset incomingObservedAt)
    {
        if (!table.TryGetValue(key, out var existing))
            return true;
        return incomingObservedAt >= existing.ObservedAtUtc;
    }

    private static int PruneOlderAbsent<T>(
        Dictionary<string, StoredInventoryFact<T>> table,
        HashSet<string> incomingKeys,
        DateTimeOffset snapshotCapturedAt)
    {
        var toRemove = new List<string>();
        foreach (var (key, fact) in table)
        {
            if (!incomingKeys.Contains(key) && fact.ObservedAtUtc < snapshotCapturedAt)
                toRemove.Add(key);
        }
        foreach (var key in toRemove)
            table.Remove(key);
        return toRemove.Count;
    }

    private static InventoryImportResult Error(string code, string message, InventorySnapshotV1 snapshot)
        => new(false, code, message, snapshot.EventId, snapshot.PlayerSpaceId, snapshot.Scope, false, 0, 0, 0, 0, 0, 0);

    private InventoryStoreDocument LoadOrInitialize()
    {
        if (File.Exists(_storePath))
        {
            var text = File.ReadAllText(_storePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize(text, EngineJsonContext.Default.InventoryStoreDocument);
            if (parsed is not null)
                return parsed;
        }

        return new InventoryStoreDocument { SchemaVersion = SupportedSchemaVersion };
    }

    private void PersistLocked()
    {
        var json = JsonSerializer.Serialize(_doc, EngineJsonContext.Default.InventoryStoreDocument);
        AtomicFileWriter.WriteAllTextAtomic(_storePath, json);
    }
}
