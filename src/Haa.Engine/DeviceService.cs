using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Device discovery and gated single-frame screen capture.
/// Always blocks account, login, transfer, and AuthKey screens.
/// </summary>
public sealed class DeviceService : IDeviceProvider
{
    private static readonly string[] BlockedScreenTokens =
    [
        "auth",
        "authkey",
        "account",
        "transfer",
        "login",
        "password",
        "credential"
    ];

    // Minimal 1x1 transparent PNG used for deterministic headless screen capture tests.
    private const string SamplePngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";

    private readonly object _lock = new();
    private readonly Dictionary<string, DeviceInfo> _devices = new(StringComparer.Ordinal);

    public DeviceService(IEnumerable<DeviceInfo>? initialDevices = null)
    {
        if (initialDevices is not null)
        {
            foreach (var d in initialDevices)
                _devices[d.DeviceId] = d;
        }
    }

    public void RegisterDevice(DeviceInfo device)
    {
        lock (_lock)
        {
            _devices[device.DeviceId] = device;
        }
    }

    public Task<DeviceDiscoverResult> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<DeviceInfo> snapshot;
        lock (_lock)
        {
            snapshot = _devices.Values
                .OrderBy(d => d.DeviceId, StringComparer.Ordinal)
                .ToList();
        }
        return Task.FromResult(new DeviceDiscoverResult(snapshot, DateTimeOffset.UtcNow));
    }

    public Task<ScreenCaptureResult> CaptureScreenAsync(
        string deviceId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return Task.FromResult(new ScreenCaptureResult(
                Ok: false,
                ErrorCode: "INVALID_DEVICE_ID",
                Message: "deviceId is required.",
                DeviceId: null,
                ScreenTag: null,
                Width: 0,
                Height: 0,
                MimeType: null,
                ImageBase64: null,
                CapturedAtUtc: now));
        }

        DeviceInfo? device;
        lock (_lock)
        {
            _devices.TryGetValue(deviceId.Trim(), out device);
        }

        if (device is null)
        {
            return Task.FromResult(new ScreenCaptureResult(
                Ok: false,
                ErrorCode: "DEVICE_NOT_FOUND",
                Message: $"Device '{deviceId}' not found.",
                DeviceId: deviceId,
                ScreenTag: null,
                Width: 0,
                Height: 0,
                MimeType: null,
                ImageBase64: null,
                CapturedAtUtc: now));
        }

        if (!device.Online)
        {
            return Task.FromResult(new ScreenCaptureResult(
                Ok: false,
                ErrorCode: "DEVICE_OFFLINE",
                Message: $"Device '{deviceId}' is offline.",
                DeviceId: device.DeviceId,
                ScreenTag: device.CurrentScreenTag,
                Width: 0,
                Height: 0,
                MimeType: null,
                ImageBase64: null,
                CapturedAtUtc: now));
        }

        if (IsBlockedScreen(device.CurrentScreenTag) || IsBlockedScreen(reason))
        {
            return Task.FromResult(new ScreenCaptureResult(
                Ok: false,
                ErrorCode: "AUTH_SCREEN_BLOCKED",
                Message: "Screen capture is blocked on account, login, transfer, or AuthKey screens.",
                DeviceId: device.DeviceId,
                ScreenTag: device.CurrentScreenTag,
                Width: 0,
                Height: 0,
                MimeType: null,
                ImageBase64: null,
                CapturedAtUtc: now));
        }

        return Task.FromResult(new ScreenCaptureResult(
            Ok: true,
            ErrorCode: null,
            Message: "Captured single frame.",
            DeviceId: device.DeviceId,
            ScreenTag: device.CurrentScreenTag ?? "unknown",
            Width: 1,
            Height: 1,
            MimeType: "image/png",
            ImageBase64: SamplePngBase64,
            CapturedAtUtc: now));
    }

    public static bool IsBlockedScreen(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        foreach (var token in BlockedScreenTokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
