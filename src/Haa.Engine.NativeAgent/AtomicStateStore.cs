using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Haa.Engine.NativeAgent;

public sealed record HomepageResourceUpdate(
    int? Stone = null,
    int? Rf = null,
    int? Coin = null,
    int? ApValue = null,
    int? ApUpperLimit = null,
    int? DpValue = null);

/// <summary>
/// Atomic reader/writer for HAA data/state.json matching Python data_io.py and AppStateReader.cs.
/// Uses a workspace-scoped cross-process lock file, fail-closed reads on existing state files,
/// sparse resource updates, and flush-to-disk temp file replacement with bounded retries.
/// </summary>
public sealed class AtomicStateStore
{
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultInitialRetryDelay = TimeSpan.FromMilliseconds(10);
    public static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromMilliseconds(100);
    public const int DefaultMaxIoRetries = 6;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _fileLock = new();
    private readonly TimeSpan _lockTimeout;
    private readonly int _maxIoRetries;
    private readonly TimeSpan _initialRetryDelay;
    private readonly TimeSpan _maxRetryDelay;

    public string WorkspaceRoot { get; }
    public string StateFilePath => Path.Combine(WorkspaceRoot, "data", "state.json");
    public string LockFilePath => Path.Combine(WorkspaceRoot, "data", ".state.json.lock");
    public string DebugDirPath => Path.Combine(WorkspaceRoot, "debug");

    public AtomicStateStore(string workspaceRoot)
        : this(workspaceRoot, DefaultLockTimeout, DefaultMaxIoRetries, DefaultInitialRetryDelay)
    {
    }

    public AtomicStateStore(
        string workspaceRoot,
        TimeSpan lockTimeout,
        int maxIoRetries = DefaultMaxIoRetries,
        TimeSpan? initialRetryDelay = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("Workspace root is required.", nameof(workspaceRoot));
        if (lockTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lockTimeout), "Lock timeout must be non-negative.");
        if (maxIoRetries < 0)
            throw new ArgumentOutOfRangeException(nameof(maxIoRetries), "Max I/O retries must be non-negative.");

        var delay = initialRetryDelay ?? DefaultInitialRetryDelay;
        if (delay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(initialRetryDelay), "Initial retry delay must be positive.");

        WorkspaceRoot = Path.GetFullPath(workspaceRoot);
        _lockTimeout = lockTimeout;
        _maxIoRetries = maxIoRetries;
        _initialRetryDelay = delay;
        _maxRetryDelay = delay > DefaultMaxRetryDelay ? delay : DefaultMaxRetryDelay;
    }

    public JsonObject ReadRoot()
    {
        lock (_fileLock)
        {
            return ReadRootUnsafe();
        }
    }

    public JsonObject? ReadAppStateObject(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        lock (_fileLock)
        {
            var root = ReadRootUnsafe();
            var section = root["HAA"] as JsonObject ?? root["MAH"] as JsonObject;
            if (section is null)
                return null;
            return section[key] is JsonObject obj ? obj.DeepClone().AsObject() : null;
        }
    }

    public bool WriteAppStateSection(string key, JsonNode value)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("State key is required.", nameof(key));
        ArgumentNullException.ThrowIfNull(value);

        lock (_fileLock)
        {
            using var crossProcessLock = AcquireCrossProcessLock();
            var root = ReadRootUnsafe();
            var haaSection = GetOrCreateHaaSection(root);
            haaSection[key] = value.DeepClone();
            WriteAtomicUnsafe(root);
            return true;
        }
    }

    public bool UpdateResources(HomepageResourceUpdate update, DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!HasAnyUpdate(update))
            return false;

        var nowUnix = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds() / 1000.0;

        lock (_fileLock)
        {
            using var crossProcessLock = AcquireCrossProcessLock();
            var root = ReadRootUnsafe();
            var haaSection = GetOrCreateHaaSection(root);
            var resources = EnsureResourcesObject(haaSection);

            var changed = false;

            if (update.Stone.HasValue)
            {
                resources["Stone"] = update.Stone.Value;
                changed = true;
            }
            if (update.Rf.HasValue)
            {
                resources["RF"] = update.Rf.Value;
                changed = true;
            }
            if (update.Coin.HasValue)
            {
                resources["Coin"] = update.Coin.Value;
                changed = true;
            }
            if (update.ApValue.HasValue && update.ApUpperLimit.HasValue)
            {
                var apObj = resources["AP"] as JsonObject ?? new JsonObject();
                apObj["value"] = update.ApValue.Value;
                apObj["upper_limit"] = update.ApUpperLimit.Value;
                apObj["last_updated"] = nowUnix;
                resources["AP"] = apObj;
                changed = true;
            }
            if (update.DpValue.HasValue)
            {
                var dpObj = resources["DP"] as JsonObject ?? new JsonObject();
                dpObj["value"] = update.DpValue.Value;
                dpObj["last_updated"] = nowUnix;
                resources["DP"] = dpObj;
                changed = true;
            }

            if (!changed)
                return false;

            WriteAtomicUnsafe(root);
            return true;
        }
    }

    public void AppendOcrDebugLog(string nodeName, string detailText, DateTimeOffset? nowUtc = null)
    {
        lock (_fileLock)
        {
            Directory.CreateDirectory(DebugDirPath);
            var logPath = Path.Combine(DebugDirPath, "ocr_detail.log");
            var ts = (nowUtc ?? DateTimeOffset.UtcNow).ToLocalTime().ToString("[yyyy-MM-dd HH:mm:ss]");
            var entry = $"{ts}\n{nodeName}:\n{(detailText ?? "").Trim()}\n";
            File.AppendAllText(logPath, entry, Utf8NoBom);
        }
    }

    private static bool HasAnyUpdate(HomepageResourceUpdate update)
        => update.Stone.HasValue
           || update.Rf.HasValue
           || update.Coin.HasValue
           || (update.ApValue.HasValue && update.ApUpperLimit.HasValue)
           || update.DpValue.HasValue;

    private FileStream AcquireCrossProcessLock()
    {
        var dir = Path.GetDirectoryName(LockFilePath)!;
        Directory.CreateDirectory(dir);

        var sw = Stopwatch.StartNew();
        var delayMs = _initialRetryDelay.TotalMilliseconds;
        var maxDelayMs = _maxRetryDelay.TotalMilliseconds;
        Exception? lastError = null;

        while (true)
        {
            try
            {
                // Keep lock file on disk across releases to avoid POSIX unlink-inode lock races.
                return new FileStream(
                    LockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
            }
            catch (IOException ex)
            {
                lastError = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
            }

            var remaining = _lockTimeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new IOException(
                    $"Timed out after {_lockTimeout.TotalMilliseconds:F0}ms acquiring cross-process state lock '{LockFilePath}'.",
                    lastError);
            }

            var sleepMs = Math.Min(delayMs, remaining.TotalMilliseconds);
            if (sleepMs > 0)
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(sleepMs)));

            delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
        }
    }

    private JsonObject ReadRootUnsafe()
    {
        if (!File.Exists(StateFilePath))
            return new JsonObject();

        var delayMs = _initialRetryDelay.TotalMilliseconds;
        var maxDelayMs = _maxRetryDelay.TotalMilliseconds;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                string text;
                using (var fs = new FileStream(
                    StateFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    text = reader.ReadToEnd();
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    throw new InvalidDataException(
                        $"Existing state file '{StateFilePath}' is empty; refusing to overwrite.");
                }

                JsonNode? parsed;
                try
                {
                    parsed = JsonNode.Parse(text);
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException(
                        $"Existing state file '{StateFilePath}' contains malformed JSON; refusing to overwrite.",
                        ex);
                }

                if (parsed is not JsonObject obj)
                {
                    throw new InvalidDataException(
                        $"Existing state file '{StateFilePath}' root is not a JSON object; refusing to overwrite.");
                }

                return obj;
            }
            catch (FileNotFoundException)
            {
                return new JsonObject();
            }
            catch (DirectoryNotFoundException)
            {
                return new JsonObject();
            }
            catch (Exception ex) when (IsRetryableReadException(ex) && attempt < _maxIoRetries)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
        }
    }

    private static bool IsRetryableReadException(Exception ex)
        => ex is IOException
           or UnauthorizedAccessException
           or InvalidDataException;

    private static JsonObject GetOrCreateHaaSection(JsonObject root)
    {
        if (root["HAA"] is JsonObject haa)
            return haa;

        // Migrate legacy MAH section in-memory if HAA is absent.
        if (root["MAH"] is JsonObject mah)
        {
            var cloned = mah.DeepClone().AsObject();
            root["HAA"] = cloned;
            return cloned;
        }

        var created = new JsonObject();
        root["HAA"] = created;
        return created;
    }

    private static JsonObject EnsureResourcesObject(JsonObject haaSection)
    {
        if (haaSection["resources"] is not JsonObject resources)
        {
            resources = new JsonObject();
            haaSection["resources"] = resources;
        }

        return resources;
    }

    private void WriteAtomicUnsafe(JsonObject root)
    {
        var dir = Path.GetDirectoryName(StateFilePath)!;
        Directory.CreateDirectory(dir);
        var json = root.ToJsonString(WriteOptions);
        var tmpPath = Path.Combine(dir, $".state.json.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                var bytes = Utf8NoBom.GetBytes(json);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            ReplaceStateFileWithRetry(tmpPath);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private void ReplaceStateFileWithRetry(string tmpPath)
    {
        var delayMs = _initialRetryDelay.TotalMilliseconds;
        var maxDelayMs = _maxRetryDelay.TotalMilliseconds;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(StateFilePath))
                {
                    try
                    {
                        File.Replace(tmpPath, StateFilePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        File.Move(tmpPath, StateFilePath, overwrite: true);
                    }
                    catch (FileNotFoundException) when (File.Exists(tmpPath) && !File.Exists(StateFilePath))
                    {
                        File.Move(tmpPath, StateFilePath, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tmpPath, StateFilePath, overwrite: true);
                }

                return;
            }
            catch (Exception ex) when (IsRetryableWriteException(ex) && attempt < _maxIoRetries)
            {
                Thread.Sleep(Math.Max(1, (int)Math.Ceiling(delayMs)));
                delayMs = Math.Min(maxDelayMs, delayMs * 2.0);
            }
        }
    }

    private static bool IsRetryableWriteException(Exception ex)
        => (ex is IOException && ex is not DirectoryNotFoundException && ex is not FileNotFoundException)
           || ex is UnauthorizedAccessException;
}
