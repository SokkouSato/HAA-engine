namespace Haa.Engine.Abstractions;

/// <summary>
/// Saved automation profile reusing core RunDraft building blocks for reflection-free NativeAOT JSON serialization.
/// </summary>
public sealed record HaaProfile(
    string Name,
    string? Description = null,
    IReadOnlyList<TaskDraft>? Tasks = null,
    RunBudget? Budget = null,
    RequestedExecutionPolicy? Policy = null,
    string? DeviceId = null,
    string? PlayerSpaceId = null,
    string? LanguageCode = null);

/// <summary>
/// Persisted workspace configuration document stored at data/config.json.
/// </summary>
public sealed record HaaConfig(
    int SchemaVersion = 1,
    string? DefaultProfile = null,
    IReadOnlyDictionary<string, HaaProfile>? Profiles = null);
