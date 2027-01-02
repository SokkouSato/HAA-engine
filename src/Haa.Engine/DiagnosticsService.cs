using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Read-only diagnostics aggregator for `haa doctor` and `haa_diagnose_inspect`.
/// Keeps zero reference to adapter/tool layers; optional backend/device readiness checks
/// are injected via a delegate callback by the host/CLI layer.
/// </summary>
public sealed class DiagnosticsService
{
    private readonly string _rootDirectory;
    private readonly string _assetsDirectory;
    private readonly string _installHash;
    private readonly string _pipeName;
    private readonly CatalogLoader _catalogLoader;
    private readonly AppStateReader _stateReader;
    private readonly Func<InventoryStore> _inventoryStoreProvider;
    private readonly ExecutionLedger _ledger;
    private readonly IDeviceProvider _deviceProvider;
    private readonly Func<CancellationToken, Task<IReadOnlyList<DiagnosticCheck>>>? _backendProbeAsync;

    public DiagnosticsService(
        string rootDirectory,
        string assetsDirectory,
        CatalogLoader catalogLoader,
        AppStateReader stateReader,
        InventoryStore inventoryStore,
        ExecutionLedger ledger,
        IDeviceProvider deviceProvider,
        Func<CancellationToken, Task<IReadOnlyList<DiagnosticCheck>>>? backendProbeAsync = null)
        : this(
            rootDirectory,
            assetsDirectory,
            catalogLoader,
            stateReader,
            () => inventoryStore,
            ledger,
            deviceProvider,
            backendProbeAsync)
    {
    }

    public DiagnosticsService(
        string rootDirectory,
        string assetsDirectory,
        CatalogLoader catalogLoader,
        AppStateReader stateReader,
        Func<InventoryStore> inventoryStoreProvider,
        ExecutionLedger ledger,
        IDeviceProvider deviceProvider,
        Func<CancellationToken, Task<IReadOnlyList<DiagnosticCheck>>>? backendProbeAsync = null)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _assetsDirectory = Path.GetFullPath(assetsDirectory);
        _installHash = PathHashing.ComputeInstallPathHash(_rootDirectory);
        _pipeName = PathHashing.BuildEnginePipeName(_rootDirectory);
        _catalogLoader = catalogLoader;
        _stateReader = stateReader;
        _inventoryStoreProvider = inventoryStoreProvider;
        _ledger = ledger;
        _deviceProvider = deviceProvider;
        _backendProbeAsync = backendProbeAsync;
    }

    public async Task<DiagnosticReport> InspectAsync(
        DateTimeOffset? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var checks = new List<DiagnosticCheck>
        {
            new(
                Id: "runtime.identity",
                Category: "runtime",
                Status: "ok",
                Message: $"Install hash {_installHash}, pipe {_pipeName}.",
                Detail: _rootDirectory)
        };

        // 1. Catalog load status & task/option counts
        var catalogLoaded = false;
        var catalogTaskCount = 0;
        var catalogOptionCount = 0;
        string? catalogError = null;
        try
        {
            var doc = _catalogLoader.Load(_assetsDirectory);
            var described = CatalogLoader.Describe(doc);
            catalogLoaded = true;
            catalogTaskCount = described.Tasks.Count;
            catalogOptionCount = described.Options.Count;
            checks.Add(new DiagnosticCheck(
                Id: "catalog.load",
                Category: "catalog",
                Status: "ok",
                Message: $"Loaded {catalogTaskCount} task(s) and {catalogOptionCount} option(s).",
                Detail: _assetsDirectory));
        }
        catch (FileNotFoundException ex)
        {
            catalogError = ex.Message;
            checks.Add(new DiagnosticCheck(
                Id: "catalog.load",
                Category: "catalog",
                Status: "warn",
                Message: "Catalog assets not found.",
                Detail: ex.Message));
        }
        catch (DirectoryNotFoundException ex)
        {
            catalogError = ex.Message;
            checks.Add(new DiagnosticCheck(
                Id: "catalog.load",
                Category: "catalog",
                Status: "warn",
                Message: "Assets directory not found.",
                Detail: ex.Message));
        }
        catch (Exception ex)
        {
            catalogError = ex.Message;
            checks.Add(new DiagnosticCheck(
                Id: "catalog.load",
                Category: "catalog",
                Status: "error",
                Message: "Failed to parse catalog assets.",
                Detail: ex.Message));
        }

        // 2. App state freshness & AP summary
        var appState = _stateReader.ReadAppState(_rootDirectory, nowUtc: now);
        if (!appState.Exists)
        {
            checks.Add(new DiagnosticCheck(
                Id: "state.freshness",
                Category: "state",
                Status: "warn",
                Message: "data/state.json not found.",
                Detail: Path.Combine(_rootDirectory, "data", "state.json")));
        }
        else if (appState.Ap is not null)
        {
            var apText = appState.Ap.UpperLimit.HasValue
                ? $"AP={appState.Ap.Value}/{appState.Ap.UpperLimit.Value}"
                : $"AP={appState.Ap.Value}";
            if (appState.Ap.IsFutureTimestamp)
            {
                checks.Add(new DiagnosticCheck(
                    Id: "state.freshness",
                    Category: "state",
                    Status: "warn",
                    Message: $"{apText} has a future timestamp and is treated as stale.",
                    Detail: string.Join("; ", appState.Warnings)));
            }
            else if (!appState.Ap.IsFresh)
            {
                checks.Add(new DiagnosticCheck(
                    Id: "state.freshness",
                    Category: "state",
                    Status: "warn",
                    Message: $"{apText} is stale (age={appState.Ap.AgeSeconds:0.#}s).",
                    Detail: string.Join("; ", appState.Warnings)));
            }
            else
            {
                checks.Add(new DiagnosticCheck(
                    Id: "state.freshness",
                    Category: "state",
                    Status: "ok",
                    Message: $"{apText} is fresh (age={appState.Ap.AgeSeconds:0.#}s).",
                    Detail: appState.SourceSection));
            }
        }
        else
        {
            checks.Add(new DiagnosticCheck(
                Id: "state.freshness",
                Category: "state",
                Status: appState.Warnings.Count > 0 ? "warn" : "ok",
                Message: appState.Warnings.Count > 0
                    ? "data/state.json loaded with warnings (no AP metric)."
                    : "data/state.json loaded (no AP metric present).",
                Detail: appState.Warnings.Count > 0 ? string.Join("; ", appState.Warnings) : appState.SourceSection));
        }

        // 3. Inventory summary
        var inventory = _inventoryStoreProvider().GetSummary();
        var latestCapture = inventory.PlayerSpaces
            .Where(s => s.LastCapturedAtUtc.HasValue)
            .Select(s => s.LastCapturedAtUtc!.Value)
            .OrderByDescending(t => t)
            .FirstOrDefault();
        checks.Add(new DiagnosticCheck(
            Id: "inventory.store",
            Category: "inventory",
            Status: "ok",
            Message: $"{inventory.PlayerSpaces.Count} player space(s), {inventory.TotalEventsApplied} event(s) applied.",
            Detail: latestCapture == default ? null : latestCapture.ToString("O")));

        // 4. Execution ledger summary
        var ledgerSummary = _ledger.GetDiagnosticSummary();
        if (ledgerSummary.OutcomeUnknownCount > 0)
        {
            checks.Add(new DiagnosticCheck(
                Id: "ledger.health",
                Category: "ledger",
                Status: "warn",
                Message: $"{ledgerSummary.OutcomeUnknownCount} run(s) in OUTCOME_UNKNOWN state; verify in-game state manually.",
                Detail: $"total={ledgerSummary.TotalIntents}, active={ledgerSummary.ActiveCount}, failed={ledgerSummary.FailedCount}"));
        }
        else if (ledgerSummary.FailedCount > 0 &&
                 ledgerSummary.RecentTerminalReceipts.FirstOrDefault()?.TerminalState == RunState.Failed)
        {
            checks.Add(new DiagnosticCheck(
                Id: "ledger.health",
                Category: "ledger",
                Status: "warn",
                Message: $"Latest terminal run failed ({ledgerSummary.RecentTerminalReceipts[0].ReasonCode}).",
                Detail: $"total={ledgerSummary.TotalIntents}, active={ledgerSummary.ActiveCount}, failed={ledgerSummary.FailedCount}"));
        }
        else
        {
            checks.Add(new DiagnosticCheck(
                Id: "ledger.health",
                Category: "ledger",
                Status: "ok",
                Message: $"Ledger healthy: {ledgerSummary.TotalIntents} total, {ledgerSummary.ActiveCount} active, {ledgerSummary.OutcomeUnknownCount} unknown, {ledgerSummary.FailedCount} failed.",
                Detail: $"lastEventSeq={ledgerSummary.LastEventSeq}"));
        }

        // 5. Optional backend/device readiness probe callback (or fallback device provider probe)
        if (_backendProbeAsync is not null)
        {
            try
            {
                var extraChecks = await _backendProbeAsync(cancellationToken).ConfigureAwait(false);
                if (extraChecks is not null)
                    checks.AddRange(extraChecks);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                checks.Add(new DiagnosticCheck(
                    Id: "backend.probe",
                    Category: "backend",
                    Status: "error",
                    Message: "Backend diagnostic probe threw an exception.",
                    Detail: ex.Message));
            }
        }
        else
        {
            try
            {
                var discovered = await _deviceProvider.DiscoverAsync(cancellationToken).ConfigureAwait(false);
                var onlineCount = discovered.Devices.Count(d => d.Online);
                checks.Add(new DiagnosticCheck(
                    Id: "device.discovery",
                    Category: "device",
                    Status: onlineCount > 0 ? "ok" : "info",
                    Message: onlineCount > 0
                        ? $"Detected {onlineCount} online device(s) ({discovered.Devices.Count} total)."
                        : $"No online devices detected ({discovered.Devices.Count} total).",
                    Detail: onlineCount > 0
                        ? string.Join(", ", discovered.Devices.Where(d => d.Online).Select(d => d.DeviceId))
                        : null));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                checks.Add(new DiagnosticCheck(
                    Id: "device.discovery",
                    Category: "device",
                    Status: "warn",
                    Message: "Device discovery probe failed.",
                    Detail: ex.Message));
            }
        }

        var overallStatus = ComputeOverallStatus(checks);

        return new DiagnosticReport(
            Ok: true,
            OverallStatus: overallStatus,
            InstallHash: _installHash,
            PipeName: _pipeName,
            RootDirectory: _rootDirectory,
            AssetsDirectory: _assetsDirectory,
            GeneratedAtUtc: now,
            CatalogLoaded: catalogLoaded,
            CatalogTaskCount: catalogTaskCount,
            CatalogOptionCount: catalogOptionCount,
            CatalogError: catalogError,
            AppState: appState,
            Inventory: inventory,
            Ledger: ledgerSummary,
            Checks: checks);
    }

    private static string ComputeOverallStatus(IReadOnlyList<DiagnosticCheck> checks)
    {
        if (checks.Any(c => string.Equals(c.Status, "error", StringComparison.OrdinalIgnoreCase)))
            return "unhealthy";
        if (checks.Any(c => string.Equals(c.Status, "warn", StringComparison.OrdinalIgnoreCase)))
            return "degraded";
        return "healthy";
    }
}
