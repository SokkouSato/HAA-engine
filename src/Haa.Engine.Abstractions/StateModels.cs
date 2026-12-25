namespace Haa.Engine.Abstractions;

public sealed record ResourceMetricSnapshot(
    int Value,
    int? UpperLimit,
    DateTimeOffset? UpdatedAtUtc,
    double? AgeSeconds,
    bool IsFresh,
    bool IsFutureTimestamp);

public sealed record AppStateSnapshot(
    bool Exists,
    string? SourceSection,
    DateTimeOffset ReadAtUtc,
    ResourceMetricSnapshot? Ap,
    ResourceMetricSnapshot? Dp,
    long? Stone,
    long? Rf,
    long? Coin,
    string? WeeklyMissionsJson,
    IReadOnlyList<string> Warnings);

public sealed record RunIntentSummary(
    string IntentId,
    string ContentDigest,
    RunState State,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    RunReceipt? Receipt);

public sealed record EngineStateSnapshot(
    string InstallHash,
    DateTimeOffset ObservedAtUtc,
    AppStateSnapshot AppState,
    string? ActiveIntentId,
    RunState? ActiveState,
    IReadOnlyList<RunIntentSummary> RecentIntents,
    long LastEventSeq,
    InventorySummary Inventory);
