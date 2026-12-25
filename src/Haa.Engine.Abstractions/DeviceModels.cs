namespace Haa.Engine.Abstractions;

public sealed record DeviceInfo(
    string DeviceId,
    string Name,
    string Kind,
    bool Online,
    string Resolution,
    string? CurrentScreenTag = null);

public sealed record DeviceDiscoverResult(
    IReadOnlyList<DeviceInfo> Devices,
    DateTimeOffset ObservedAtUtc);

public sealed record ScreenCaptureRequest(
    string DeviceId,
    string? Reason = null);

public sealed record ScreenCaptureResult(
    bool Ok,
    string? ErrorCode,
    string? Message,
    string? DeviceId,
    string? ScreenTag,
    int Width,
    int Height,
    string? MimeType,
    string? ImageBase64,
    DateTimeOffset CapturedAtUtc);
