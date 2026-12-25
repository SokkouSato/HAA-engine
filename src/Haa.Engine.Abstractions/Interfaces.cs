namespace Haa.Engine.Abstractions;

public sealed record ExecutionContextInfo(
    string IntentId,
    CompiledCommitment Commitment,
    string WorkspaceRoot);

public sealed record BackendExecutionResult(
    bool Succeeded,
    bool Stopped,
    string ReasonCode,
    string Message);

public interface IExecutionBackend
{
    Task<BackendExecutionResult> ExecuteAsync(
        ExecutionContextInfo context,
        CancellationToken gracefulCancellationToken);

    Task ForceStopAsync(
        string intentId,
        CancellationToken cancellationToken = default);
}

public interface IStateStore
{
    AppStateSnapshot ReadAppState(
        string rootDirectory,
        TimeSpan? maxAge = null,
        DateTimeOffset? nowUtc = null);
}

public interface IDeviceProvider
{
    Task<DeviceDiscoverResult> DiscoverAsync(CancellationToken cancellationToken = default);

    Task<ScreenCaptureResult> CaptureScreenAsync(
        string deviceId,
        string? reason = null,
        CancellationToken cancellationToken = default);
}
