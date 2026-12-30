namespace Haa.Engine.Abstractions;

public sealed record RunBudget(
    int? MaxSpentAp = null,
    int? MaxRuns = null,
    bool AllowPremium = false,
    int MaxMiniPotions = 0,
    int MaxHalfPotions = 0,
    int MaxFullPotions = 0);

public sealed record RequestedExecutionPolicy(
    string? PreRunScript = null,
    string? PostRunScript = null,
    bool RunProgram = false,
    bool Shutdown = false,
    bool CloseController = false,
    bool StrictMode = true,
    bool UntrustedSource = true);

public sealed record SanitizedExecutionPolicy(
    bool StrictMode,
    bool CloseController,
    bool ScriptsStripped,
    IReadOnlyList<string> StrippedFields);

public sealed record TaskDraft(
    string TaskEntry,
    IReadOnlyDictionary<string, OptionValue>? Options = null,
    int? MaxRuns = null,
    int? MaxSpentAp = null);

public sealed record RunDraft(
    IReadOnlyList<TaskDraft> Tasks,
    RunBudget? Budget = null,
    RequestedExecutionPolicy? Policy = null,
    string? DeviceId = null,
    string? PlayerSpaceId = null,
    string? LanguageCode = null,
    string? Notes = null);

public enum CompileIssueSeverity
{
    Warning,
    Error
}

public sealed record CompileIssue(
    string Code,
    CompileIssueSeverity Severity,
    string? TaskEntry,
    string? OptionName,
    string? FieldName,
    string Message);

public sealed record CompiledTaskCommitment(
    string Entry,
    string? StableId,
    string Name,
    IReadOnlyDictionary<string, string> ResolvedSelections,
    string PipelineOverrideJson);

public sealed record CompiledCommitment(
    string PreviewId,
    string ContentDigest,
    string InterfaceVersion,
    string LanguageCode,
    string? DeviceId,
    string PlayerSpaceId,
    IReadOnlyList<CompiledTaskCommitment> Tasks,
    RunBudget Budget,
    SanitizedExecutionPolicy Policy,
    IReadOnlyList<CompileIssue> Warnings,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed record RunPreviewResult(
    bool Ok,
    CompiledCommitment? Commitment,
    IReadOnlyList<CompileIssue> Errors,
    IReadOnlyList<CompileIssue> Warnings);

public sealed record RunSubmitRequest(
    string PreviewDigest,
    string IdempotencyKey,
    string? Caller = null);

public sealed record RunSubmitResult(
    bool Ok,
    string? ErrorCode,
    string? Message,
    string? IntentId,
    RunState? State,
    bool IdempotentReplay,
    string? ContentDigest,
    DateTimeOffset? CreatedAtUtc);

public sealed record RunCancelRequest(
    string IntentId,
    bool Force = false);

public sealed record RunCancelResult(
    bool Ok,
    string? ErrorCode,
    string? Message,
    string? IntentId,
    RunState? State,
    bool ForceRequested);
