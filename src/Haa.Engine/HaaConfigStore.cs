using System.Text;
using System.Text.Json;
using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Thread-safe, atomic persistence store for workspace profile configuration at data/config.json.
/// </summary>
public sealed class HaaConfigStore
{
    public const int SupportedSchemaVersion = 1;
    public const int MaxProfileNameLength = 64;

    private readonly object _lock = new();
    private readonly string _configPath;
    private readonly string _lockPath;

    public HaaConfigStore(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("Workspace root directory must not be empty.", nameof(workspaceRoot));

        var fullRoot = Path.GetFullPath(workspaceRoot);
        var dataDir = Path.Combine(fullRoot, "data");
        _configPath = Path.Combine(dataDir, "config.json");
        _lockPath = Path.Combine(dataDir, "config.lock");
    }

    public string ConfigPath => _configPath;

    public bool Exists
    {
        get
        {
            lock (_lock)
            {
                return File.Exists(_configPath);
            }
        }
    }

    public static bool IsValidProfileName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxProfileNameLength)
            return false;

        if (name is "." or ".." || name.Contains("..", StringComparison.Ordinal))
            return false;

        var first = name[0];
        if (!IsAsciiLetterOrDigit(first))
            return false;

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c))
                return false;

            if (!(IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                return false;
        }

        return true;
    }

    public static string ValidateProfileName(string? name, string paramName = "profileName")
    {
        if (!IsValidProfileName(name))
        {
            throw new ArgumentException(
                $"Invalid profile name '{name}'. Profile names must be 1-{MaxProfileNameLength} ASCII characters matching [A-Za-z0-9][A-Za-z0-9._-]* without '..' or whitespace/control characters.",
                paramName);
        }

        return name!;
    }

    public HaaConfig Load()
    {
        lock (_lock)
        using (WorkspaceFileLock.Acquire(_lockPath))
        {
            return LoadLocked();
        }
    }

    public void Save(HaaConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var normalized = ValidateAndNormalize(config, forLoad: false);

        lock (_lock)
        using (WorkspaceFileLock.Acquire(_lockPath))
        {
            PersistLocked(normalized);
        }
    }

    public void UpsertProfile(HaaProfile profile, bool setAsDefault = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var validatedName = ValidateProfileName(profile.Name, nameof(profile));

        lock (_lock)
        using (WorkspaceFileLock.Acquire(_lockPath))
        {
            var current = LoadLocked();
            var profiles = new Dictionary<string, HaaProfile>(StringComparer.Ordinal);
            if (current.Profiles is not null)
            {
                foreach (var (key, value) in current.Profiles)
                {
                    profiles[key] = value;
                }
            }

            profiles[validatedName] = profile;
            var defaultProfile = setAsDefault ? validatedName : current.DefaultProfile;
            var updated = new HaaConfig(
                SchemaVersion: SupportedSchemaVersion,
                DefaultProfile: defaultProfile,
                Profiles: profiles);

            PersistLocked(ValidateAndNormalize(updated, forLoad: false));
        }
    }

    public bool TryGetProfile(string? profileName, out HaaProfile? profile, out string? resolvedName)
    {
        if (profileName is not null)
            ValidateProfileName(profileName, nameof(profileName));

        lock (_lock)
        using (WorkspaceFileLock.Acquire(_lockPath))
        {
            var config = LoadLocked();
            var target = profileName ?? config.DefaultProfile;
            if (string.IsNullOrEmpty(target))
            {
                profile = null;
                resolvedName = null;
                return false;
            }

            ValidateProfileName(target, nameof(profileName));
            if (config.Profiles is not null && config.Profiles.TryGetValue(target, out var found))
            {
                profile = found;
                resolvedName = target;
                return true;
            }

            profile = null;
            resolvedName = target;
            return false;
        }
    }

    public bool RemoveProfile(string profileName)
    {
        var validatedName = ValidateProfileName(profileName, nameof(profileName));

        lock (_lock)
        using (WorkspaceFileLock.Acquire(_lockPath))
        {
            var current = LoadLocked();
            if (current.Profiles is null || !current.Profiles.ContainsKey(validatedName))
                return false;

            var profiles = new Dictionary<string, HaaProfile>(StringComparer.Ordinal);
            foreach (var (key, value) in current.Profiles)
            {
                if (!string.Equals(key, validatedName, StringComparison.Ordinal))
                    profiles[key] = value;
            }

            var defaultProfile = string.Equals(current.DefaultProfile, validatedName, StringComparison.Ordinal)
                ? null
                : current.DefaultProfile;

            var updated = new HaaConfig(
                SchemaVersion: SupportedSchemaVersion,
                DefaultProfile: defaultProfile,
                Profiles: profiles);

            PersistLocked(ValidateAndNormalize(updated, forLoad: false));
            return true;
        }
    }

    private HaaConfig LoadLocked()
    {
        if (!File.Exists(_configPath))
            return CreateEmptyConfig();

        var parsed = AtomicFileReader.ReadJsonWithBackupFallback(_configPath, EngineJsonContext.Default.HaaConfig);
        if (parsed is null)
            throw new InvalidDataException("Config JSON root must be an object, not null.");

        return ValidateAndNormalize(parsed, forLoad: true);
    }

    private void PersistLocked(HaaConfig config)
    {
        var json = JsonSerializer.Serialize(config, EngineJsonContext.Default.HaaConfig);
        AtomicFileWriter.WriteAllTextAtomic(_configPath, json);
    }

    private static HaaConfig CreateEmptyConfig()
        => new(
            SchemaVersion: SupportedSchemaVersion,
            DefaultProfile: null,
            Profiles: new Dictionary<string, HaaProfile>(StringComparer.Ordinal));

    private static HaaConfig ValidateAndNormalize(HaaConfig config, bool forLoad)
    {
        if (config.SchemaVersion != SupportedSchemaVersion)
        {
            var msg = $"Unsupported HaaConfig schemaVersion={config.SchemaVersion} (expected {SupportedSchemaVersion}).";
            throw forLoad ? new InvalidDataException(msg) : new ArgumentException(msg, nameof(config));
        }

        var normalizedProfiles = new Dictionary<string, HaaProfile>(StringComparer.Ordinal);
        if (config.Profiles is not null)
        {
            foreach (var (key, profile) in config.Profiles.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!IsValidProfileName(key))
                {
                    var msg = $"Invalid profile key '{key}' in HaaConfig.";
                    throw forLoad ? new InvalidDataException(msg) : new ArgumentException(msg, nameof(config));
                }

                if (profile is null)
                {
                    var msg = $"Profile entry '{key}' must not be null.";
                    throw forLoad ? new InvalidDataException(msg) : new ArgumentException(msg, nameof(config));
                }

                if (!IsValidProfileName(profile.Name))
                {
                    var msg = $"Invalid profile name '{profile.Name}' for entry '{key}'.";
                    throw forLoad ? new InvalidDataException(msg) : new ArgumentException(msg, nameof(config));
                }

                if (!string.Equals(key, profile.Name, StringComparison.Ordinal))
                {
                    var msg = $"Profile key '{key}' does not match profile.Name '{profile.Name}'.";
                    throw forLoad ? new InvalidDataException(msg) : new ArgumentException(msg, nameof(config));
                }

                normalizedProfiles[key] = profile;
            }
        }

        if (config.DefaultProfile is not null)
        {
            if (!IsValidProfileName(config.DefaultProfile))
            {
                var msg = $"Invalid defaultProfile '{config.DefaultProfile}'.";
                throw forLoad ? new InvalidDataException(msg) : new ArgumentException(msg, nameof(config));
            }

            if (!normalizedProfiles.ContainsKey(config.DefaultProfile))
            {
                var msg = $"defaultProfile '{config.DefaultProfile}' does not exist in profiles.";
                throw forLoad ? new InvalidDataException(msg) : new ArgumentException(msg, nameof(config));
            }
        }

        return new HaaConfig(
            SchemaVersion: SupportedSchemaVersion,
            DefaultProfile: config.DefaultProfile,
            Profiles: normalizedProfiles);
    }

    private static bool IsAsciiLetterOrDigit(char c)
        => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
}
