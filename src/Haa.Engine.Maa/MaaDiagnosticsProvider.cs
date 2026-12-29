using Haa.Engine.Abstractions;

namespace Haa.Engine.Maa;

/// <summary>
/// Produces read-only DiagnosticCheck entries for MaaFramework native runtime,
/// ADB binary discovery, and online devices. Injected into DiagnosticsService
/// via callback so Haa.Engine core keeps zero dependency on Haa.Engine.Maa.
/// </summary>
public static class MaaDiagnosticsProvider
{
    public static async Task<IReadOnlyList<DiagnosticCheck>> ProbeChecksAsync(
        MaaBackendOptions? options,
        string workspaceRoot,
        IAdbCommandRunner? adbRunner = null,
        IAdbEnvironment? adbEnv = null,
        CancellationToken cancellationToken = default)
    {
        var probe = await MaaRuntimeLocator.ProbeRuntimeAsync(
                maaRoot: options?.MaaRuntimeDirectory,
                adbPath: options?.AdbPath,
                workspaceRoot: workspaceRoot,
                adbRunner: adbRunner,
                adbEnv: adbEnv,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var agentBinaryDir = MaaExecutionBackend.ResolveAgentBinaryDirectory(
            workspaceRoot,
            probe.RuntimeDirectory,
            options?.AgentBinaryDirectory);

        return BuildChecksFromProbe(probe, agentBinaryDir);
    }

    public static IReadOnlyList<DiagnosticCheck> BuildChecksFromProbe(
        MaaRuntimeProbeResult probe,
        string? agentBinaryDirectory = null)
    {
        var checks = new List<DiagnosticCheck>(4);

        // 1. MaaFramework native DLL & MaaVersion()
        if (!probe.Found)
        {
            checks.Add(new DiagnosticCheck(
                Id: "maa.runtime",
                Category: "maa",
                Status: "warn",
                Message: $"Native {MaaRuntimeLocator.FrameworkFileName} not found.",
                Detail: $"searched={string.Join("; ", probe.SearchedDirectories)}"));
        }
        else if (!probe.NativeLibraryLoaded)
        {
            checks.Add(new DiagnosticCheck(
                Id: "maa.runtime",
                Category: "maa",
                Status: "error",
                Message: $"Found {MaaRuntimeLocator.FrameworkFileName} but failed to load native library.",
                Detail: probe.NativeLoadError ?? probe.FrameworkLibraryPath));
        }
        else
        {
            var versionText = string.IsNullOrWhiteSpace(probe.MaaVersion) ? "unknown" : probe.MaaVersion;
            var agentInfo = string.IsNullOrWhiteSpace(probe.AgentClientLibraryPath)
                ? "agentClient=missing"
                : $"agentClient={probe.AgentClientLibraryPath}";
            checks.Add(new DiagnosticCheck(
                Id: "maa.runtime",
                Category: "maa",
                Status: "ok",
                Message: $"MaaFramework native runtime loaded (MaaVersion={versionText}).",
                Detail: $"framework={probe.FrameworkLibraryPath}; {agentInfo}"));
        }

        // 2. ADB binary readiness
        if (!probe.AdbFound)
        {
            checks.Add(new DiagnosticCheck(
                Id: "maa.adb",
                Category: "adb",
                Status: "warn",
                Message: "ADB binary not found.",
                Detail: probe.AdbError));
        }
        else if (!string.IsNullOrWhiteSpace(probe.AdbError))
        {
            checks.Add(new DiagnosticCheck(
                Id: "maa.adb",
                Category: "adb",
                Status: "warn",
                Message: $"ADB binary found at '{probe.AdbPath}', but device query failed.",
                Detail: probe.AdbError));
        }
        else
        {
            checks.Add(new DiagnosticCheck(
                Id: "maa.adb",
                Category: "adb",
                Status: "ok",
                Message: $"ADB binary ready: {probe.AdbPath}",
                Detail: probe.AdbPath));
        }

        // 3. Online ADB devices
        var ids = probe.OnlineDeviceIds ?? [];
        if (probe.OnlineDeviceCount > 0)
        {
            checks.Add(new DiagnosticCheck(
                Id: "maa.devices",
                Category: "device",
                Status: "ok",
                Message: $"Detected {probe.OnlineDeviceCount} online ADB device(s): {string.Join(", ", ids)}",
                Detail: string.Join(", ", ids)));
        }
        else
        {
            checks.Add(new DiagnosticCheck(
                Id: "maa.devices",
                Category: "device",
                Status: probe.AdbFound ? "warn" : "info",
                Message: "No online ADB devices detected.",
                Detail: probe.AdbError));
        }

        // 4. MaaAgentBinary directory readiness (informational; optional for ADB/agent)
        var hasAgentBinary = !string.IsNullOrWhiteSpace(agentBinaryDirectory) && Directory.Exists(agentBinaryDirectory);
        checks.Add(new DiagnosticCheck(
            Id: "maa.agent_binary",
            Category: "maa",
            Status: hasAgentBinary ? "ok" : "info",
            Message: hasAgentBinary
                ? $"MaaAgentBinary directory ready: {agentBinaryDirectory}"
                : "MaaAgentBinary directory not found (optional).",
            Detail: hasAgentBinary ? agentBinaryDirectory : null));

        return checks;
    }
}
