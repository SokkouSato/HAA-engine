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

    public static JsonObject Fail(string errorCode, string message) => new()
    {
        ["ok"] = false,
        ["errorCode"] = errorCode,
        ["message"] = message,
    };

    public static JsonObject Write(string root, string? name, JsonNode? content)
    {
        var nameError = ValidateName(name);
        if (nameError is not null) return Fail("INVALID_NAME", nameError);
        if (content is not JsonObject obj) return Fail("INVALID_CONTENT", "content must be a JSON object.");

        var json = obj.ToJsonString(StdioJsonTransport.WireJsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaxContentBytes)
            return Fail("CONTENT_TOO_LARGE", $"content must be at most {MaxContentBytes} bytes.");

        var trimmedName = name!.Trim();
        var dir = GetAutoCombatDirectory(root);
        if (!TryResolveSafePath(dir, trimmedName, out var target))
            return Fail("INVALID_NAME", "name escapes auto_combat directory.");

        using var _ = WorkspaceFileLock.Acquire(GetLockPath(dir));
        AtomicFileWriter.WriteAllTextAtomic(target, json, createBackup: false);
        return new JsonObject
        {
            ["ok"] = true,
            ["name"] = trimmedName,
            ["path"] = target,
        };
    }

    public static JsonObject Read(string root, string? name)
    {
        var nameError = ValidateName(name);
        if (nameError is not null) return Fail("INVALID_NAME", nameError);

        var trimmedName = name!.Trim();
        var dir = GetAutoCombatDirectory(root);
        if (!TryResolveSafePath(dir, trimmedName, out var target))
            return Fail("INVALID_NAME", "name escapes auto_combat directory.");

        if (!Directory.Exists(dir))
            return Fail("NOT_FOUND", $"No combat config named '{trimmedName}'.");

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
            return Fail("NOT_FOUND", $"No combat config named '{trimmedName}'.");
        }
        catch (DirectoryNotFoundException)
        {
            return Fail("NOT_FOUND", $"No combat config named '{trimmedName}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("READ_FAILED", $"Failed to read combat config '{trimmedName}': {ex.Message}");
        }

        if (totalRead > MaxContentBytes)
            return Fail("CONTENT_TOO_LARGE", $"Combat config '{trimmedName}' exceeds {MaxContentBytes} bytes.");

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
            return Fail("INVALID_JSON", $"Failed to parse combat config '{trimmedName}': {ex.Message}");
        }

        if (parsed is not JsonObject obj)
            return Fail("INVALID_JSON", $"Combat config '{trimmedName}' root must be a JSON object.");

        return new JsonObject
        {
            ["ok"] = true,
            ["name"] = trimmedName,
            ["content"] = obj,
        };
    }

    public static JsonObject List(string root)
    {
        var names = new JsonArray();
        var dir = GetAutoCombatDirectory(root);
        if (Directory.Exists(dir))
        {
            using var _ = WorkspaceFileLock.Acquire(GetLockPath(dir));
            foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(Path.GetFileName, StringComparer.Ordinal))
                names.Add((JsonNode?)JsonValue.Create(Path.GetFileNameWithoutExtension(file)));
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["names"] = names,
        };
    }

    public static JsonObject Delete(string root, string? name)
    {
        var nameError = ValidateName(name);
        if (nameError is not null) return Fail("INVALID_NAME", nameError);

        var trimmedName = name!.Trim();
        var dir = GetAutoCombatDirectory(root);
        if (!TryResolveSafePath(dir, trimmedName, out var target))
            return Fail("INVALID_NAME", "name escapes auto_combat directory.");

        if (!Directory.Exists(dir))
            return Fail("NOT_FOUND", $"No combat config named '{trimmedName}'.");

        using var _ = WorkspaceFileLock.Acquire(GetLockPath(dir));
        if (!File.Exists(target)) return Fail("NOT_FOUND", $"No combat config named '{trimmedName}'.");
        if (!AtomicFileWriter.DeleteWithRetry(target))
            return Fail("DELETE_FAILED", $"Failed to delete combat config '{trimmedName}'.");
        return new JsonObject
        {
            ["ok"] = true,
            ["name"] = trimmedName,
        };
    }

    private static string GetAutoCombatDirectory(string root)
        => Path.GetFullPath(Path.Combine(root, "data", "auto_combat"));

    private static string GetLockPath(string autoCombatDir)
        => Path.Combine(autoCombatDir, ".auto_combat.lock");

    private static bool TryResolveSafePath(string dir, string name, out string fullTarget)
    {
        fullTarget = "";
        var normalizedDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(Path.Combine(normalizedDir, name + ".json"));
        var prefix = normalizedDir + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(prefix, comparison))
            return false;
        fullTarget = candidate;
        return true;
    }

    private static string? ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "name is required.";
        var trimmed = name.Trim();
        if (trimmed.Length > MaxNameLength) return $"name must be at most {MaxNameLength} characters.";
        if (trimmed.Any(char.IsControl))
            return "name must not contain control characters.";
        if (trimmed.Contains('.', StringComparison.Ordinal) ||
            trimmed.Contains('/', StringComparison.Ordinal) ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "name must not contain dots or path characters.";
        if (WindowsReservedNames.Contains(trimmed))
            return $"name '{trimmed}' is a reserved device name.";
        return null;
    }
}
