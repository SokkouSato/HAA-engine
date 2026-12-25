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
/// Preserves unrelated top-level and HAA-section keys and writes via flush-to-disk temp file replace.
/// </summary>
public sealed class AtomicStateStore
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _fileLock = new();
    public string WorkspaceRoot { get; }
    public string StateFilePath => Path.Combine(WorkspaceRoot, "data", "state.json");
    public string DebugDirPath => Path.Combine(WorkspaceRoot, "debug");

    public AtomicStateStore(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("Workspace root is required.", nameof(workspaceRoot));
        WorkspaceRoot = Path.GetFullPath(workspaceRoot);
    }

    public JsonObject ReadRoot()
    {
        lock (_fileLock)
        {
            return ReadRootUnsafe();
        }
    }

    public bool UpdateResources(HomepageResourceUpdate update, DateTimeOffset? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        var nowUnix = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds() / 1000.0;

        lock (_fileLock)
        {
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
            File.AppendAllText(logPath, entry, new UTF8Encoding(false));
        }
    }

    private JsonObject ReadRootUnsafe()
    {
        if (!File.Exists(StateFilePath))
            return new JsonObject();

        try
        {
            var text = File.ReadAllText(StateFilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text))
                return new JsonObject();
            return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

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

        if (resources["DP"] is not JsonObject)
        {
            resources["DP"] = new JsonObject
            {
                ["value"] = 0,
                ["last_updated"] = 0
            };
        }

        if (resources["AP"] is not JsonObject)
        {
            resources["AP"] = new JsonObject
            {
                ["value"] = 0,
                ["upper_limit"] = 0,
                ["last_updated"] = 0
            };
        }

        if (!resources.ContainsKey("Stone"))
            resources["Stone"] = 0;

        if (!resources.ContainsKey("RF"))
            resources["RF"] = 0;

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
                var bytes = new UTF8Encoding(false).GetBytes(json);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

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
            }
            else
            {
                File.Move(tmpPath, StateFilePath, overwrite: true);
            }
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }
}
