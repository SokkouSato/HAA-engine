namespace Haa.Engine.Abstractions;

public sealed record DiagnosticCheck(
    string Id,
    string Category,
    string Status,
    string Message,
    string? Detail = null);

public sealed record LedgerDiagnosticSummary(
    int TotalIntents,
    int ActiveCount,
    int OutcomeUnknownCount,
    int FailedCount,
    int SucceededCount,
    int StoppedCount,
    int CancelledCount,
    long LastEventSeq,
    IReadOnlyList<RunReceipt> RecentTerminalReceipts,
    IReadOnlyList<RunEventRecord> RecentErrorEvents);

public sealed record DiagnosticReport(
    bool Ok,
    string OverallStatus,
    string InstallHash,
    string PipeName,
    string RootDirectory,
    string AssetsDirectory,
    DateTimeOffset GeneratedAtUtc,
    bool CatalogLoaded,
    int CatalogTaskCount,
    int CatalogOptionCount,
    string? CatalogError,
    AppStateSnapshot AppState,
    InventorySummary Inventory,
    LedgerDiagnosticSummary Ledger,
    IReadOnlyList<DiagnosticCheck> Checks);
