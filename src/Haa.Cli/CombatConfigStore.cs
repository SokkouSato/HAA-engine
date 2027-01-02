using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine;

namespace Haa.Cli;

/// <summary>
/// User-authored combat config files under the engine workspace (data/auto_combat/*.json) —
/// the storage SelectSupport and Formation read by name (AutoCombatAction.FindCombatConfig).
/// Exposed over RPC (combat_config.write/list/delete) so a frontend such as HAA-nsh2 can
/// author presets without any filesystem capability: the engine owns its workspace.
/// </summary>
public static class CombatConfigStore
{
    private const int MaxNameLength = 64;
    private const int MaxContentBytes = 256 * 1024;

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly string[] AllowedDomains = ["formations", "supports", "combats"];

    public static JsonObject Fail(string errorCode, string message) => new()
    {
        ["ok"] = false,
        ["errorCode"] = errorCode,
        ["message"] = message,
    };

    public static JsonObject Write(string root, string? name, JsonNode? content)
    {
        if (!TryNormalizeValidName(name, out var canonicalName, out var nameError))
            return Fail("INVALID_NAME", nameError!);
        if (content is not JsonObject obj) return Fail("INVALID_CONTENT", "content must be a JSON object.");

        var json = obj.ToJsonString(StdioJsonTransport.WireJsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaxContentBytes)
            return Fail("CONTENT_TOO_LARGE", $"content must be at most {MaxContentBytes} bytes.");

        var dir = GetAutoCombatDirectory(root);
        if (!TryResolveSafePath(dir, canonicalName, out var target))
            return Fail("INVALID_NAME", "name escapes auto_combat directory.");

        using var _ = WorkspaceFileLock.Acquire(GetLockPath(dir));
        var parentDir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);
        AtomicFileWriter.WriteAllTextAtomic(target, json, createBackup: false);
        return new JsonObject
        {
            ["ok"] = true,
            ["name"] = canonicalName,
            ["path"] = target,
        };
    }

    public static JsonObject Read(string root, string? name)
    {
        if (!TryNormalizeValidName(name, out var canonicalName, out var nameError))
            return Fail("INVALID_NAME", nameError!);

        var dir = GetAutoCombatDirectory(root);
        if (!TryResolveSafePath(dir, canonicalName, out var target))
            return Fail("INVALID_NAME", "name escapes auto_combat directory.");

        if (!Directory.Exists(dir))
            return Fail("NOT_FOUND", $"No combat config named '{canonicalName}'.");

        using var _ = WorkspaceFileLock.Acquire(GetLockPath(dir));

        var buffer = new byte[MaxContentBytes + 1];
        var totalRead = 0;
        try
        {
            using var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            while (totalRead < buffer.Length)
            {
                var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                    break;
                totalRead += read;
            }
        }
        catch (FileNotFoundException)
        {
            return Fail("NOT_FOUND", $"No combat config named '{canonicalName}'.");
        }
        catch (DirectoryNotFoundException)
        {
            return Fail("NOT_FOUND", $"No combat config named '{canonicalName}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("READ_FAILED", $"Failed to read combat config '{canonicalName}': {ex.Message}");
        }

        if (totalRead > MaxContentBytes)
            return Fail("CONTENT_TOO_LARGE", $"Combat config '{canonicalName}' exceeds {MaxContentBytes} bytes.");

        JsonNode? parsed;
        try
        {
            var raw = Encoding.UTF8.GetString(buffer, 0, totalRead);
            if (raw.Length > 0 && raw[0] == '\uFEFF')
                raw = raw[1..];
            parsed = JsonNode.Parse(raw);
        }
        catch (JsonException ex)
        {
            return Fail("INVALID_JSON", $"Failed to parse combat config '{canonicalName}': {ex.Message}");
        }

        if (parsed is not JsonObject obj)
            return Fail("INVALID_JSON", $"Combat config '{canonicalName}' root must be a JSON object.");

        return new JsonObject
        {
            ["ok"] = true,
            ["name"] = canonicalName,
            ["content"] = obj,
        };
    }

    public static JsonObject List(string root)
    {
        var collected = new List<string>();
        var dir = GetAutoCombatDirectory(root);
        if (Directory.Exists(dir))
        {
            using var _ = WorkspaceFileLock.Acquire(GetLockPath(dir));
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                var leaf = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(leaf))
                    collected.Add(leaf);
            }

            foreach (var domain in AllowedDomains)
            {
                var subDir = Path.Combine(dir, domain);
                if (!Directory.Exists(subDir))
                    continue;
                foreach (var file in Directory.GetFiles(subDir, "*.json"))
                {
                    var leaf = Path.GetFileNameWithoutExtension(file);
                    if (!string.IsNullOrEmpty(leaf))
                        collected.Add($"{domain}/{leaf}");
                }
            }
        }

        collected.Sort(StringComparer.Ordinal);
        var names = new JsonArray();
        foreach (var item in collected)
            names.Add((JsonNode?)JsonValue.Create(item));
        return new JsonObject
        {
            ["ok"] = true,
            ["names"] = names,
        };
    }

    public static JsonObject Delete(string root, string? name)
    {
        if (!TryNormalizeValidName(name, out var canonicalName, out var nameError))
            return Fail("INVALID_NAME", nameError!);

        var dir = GetAutoCombatDirectory(root);
        if (!TryResolveSafePath(dir, canonicalName, out var target))
            return Fail("INVALID_NAME", "name escapes auto_combat directory.");

        if (!Directory.Exists(dir))
            return Fail("NOT_FOUND", $"No combat config named '{canonicalName}'.");

        using var _ = WorkspaceFileLock.Acquire(GetLockPath(dir));
        if (!File.Exists(target)) return Fail("NOT_FOUND", $"No combat config named '{canonicalName}'.");
        if (!AtomicFileWriter.DeleteWithRetry(target))
            return Fail("DELETE_FAILED", $"Failed to delete combat config '{canonicalName}'.");
        return new JsonObject
        {
            ["ok"] = true,
            ["name"] = canonicalName,
        };
    }

    private static string GetAutoCombatDirectory(string root)
        => Path.GetFullPath(Path.Combine(root, "data", "auto_combat"));

    private static string GetLockPath(string autoCombatDir)
        => Path.Combine(autoCombatDir, ".auto_combat.lock");

    private static bool TryResolveSafePath(string dir, string canonicalName, out string fullTarget)
    {
        fullTarget = "";
        var normalizedDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = canonicalName.Replace('/', Path.DirectorySeparatorChar) + ".json";
        var candidate = Path.GetFullPath(Path.Combine(normalizedDir, relative));
        var prefix = normalizedDir + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(prefix, comparison))
            return false;
        fullTarget = candidate;
        return true;
    }

    private static bool TryNormalizeValidName(string? name, out string canonicalName, out string? error)
    {
        canonicalName = "";
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "name is required.";
            return false;
        }

        var trimmed = name.Trim();
        if (trimmed.Length > MaxNameLength)
        {
            error = $"name must be at most {MaxNameLength} characters.";
            return false;
        }
        if (trimmed.Any(char.IsControl))
        {
            error = "name must not contain control characters.";
            return false;
        }
        if (trimmed.Contains('\\', StringComparison.Ordinal))
        {
            error = "name must not contain backslashes.";
            return false;
        }

        var slashIdx = trimmed.IndexOf('/');
        string domainPrefix = "";
        string leaf;
        if (slashIdx >= 0)
        {
            if (slashIdx == 0 || slashIdx == trimmed.Length - 1)
            {
                error = "name must not start or end with '/'.";
                return false;
            }
            var rawDomain = trimmed[..slashIdx];
            leaf = trimmed[(slashIdx + 1)..];
            if (leaf.Contains('/', StringComparison.Ordinal))
            {
                error = "nested subdirectories are not allowed.";
                return false;
            }

            string? matchedDomain = null;
            foreach (var d in AllowedDomains)
            {
                if (string.Equals(rawDomain, d, StringComparison.OrdinalIgnoreCase))
                {
                    matchedDomain = d;
                    break;
                }
            }
            if (matchedDomain is null)
            {
                error = "domain prefix must be one of: formations, supports, combats.";
                return false;
            }
            domainPrefix = matchedDomain;
        }
        else
        {
            leaf = trimmed;
        }

        if (leaf != leaf.Trim())
        {
            error = "name leaf must not have leading or trailing whitespace.";
            return false;
        }

        var leafError = ValidateLeafName(leaf);
        if (leafError is not null)
        {
            error = leafError;
            return false;
        }

        canonicalName = string.IsNullOrEmpty(domainPrefix) ? leaf : $"{domainPrefix}/{leaf}";
        error = null;
        return true;
    }

    private static string? ValidateLeafName(string leaf)
    {
        if (string.IsNullOrEmpty(leaf))
            return "name is required.";
        if (leaf.Contains('.', StringComparison.Ordinal) ||
            leaf.Contains('/', StringComparison.Ordinal) ||
            leaf.Contains('\\', StringComparison.Ordinal) ||
            leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "name must not contain dots or path characters.";
        if (WindowsReservedNames.Contains(leaf))
            return $"name '{leaf}' is a reserved device name.";
        return null;
    }
}
