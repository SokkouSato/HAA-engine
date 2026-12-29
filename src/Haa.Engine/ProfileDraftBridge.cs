using Haa.Engine.Abstractions;

namespace Haa.Engine;

/// <summary>
/// Resolves saved HaaProfile entries from HaaConfigStore and compiles them into
/// RunDraft payloads compatible with RunPreviewService.Preview(...).
/// </summary>
public sealed class ProfileDraftBridge
{
    private readonly HaaConfigStore _configStore;
    private readonly RunPreviewService? _previewService;

    public ProfileDraftBridge(HaaConfigStore configStore, RunPreviewService? previewService = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _previewService = previewService;
    }

    public HaaProfile ResolveProfile(string? profileName = null)
    {
        if (profileName is not null)
            HaaConfigStore.ValidateProfileName(profileName, nameof(profileName));

        var config = _configStore.Load();
        var targetName = profileName ?? config.DefaultProfile;
        if (string.IsNullOrEmpty(targetName))
        {
            throw new InvalidOperationException(
                $"No profile name was specified and no defaultProfile is configured in '{_configStore.ConfigPath}'.");
        }

        HaaConfigStore.ValidateProfileName(targetName, nameof(profileName));

        if (config.Profiles is null || !config.Profiles.TryGetValue(targetName, out var profile))
        {
            throw new KeyNotFoundException(
                $"Profile '{targetName}' was not found in '{_configStore.ConfigPath}'.");
        }

        return profile;
    }

    public RunDraft BuildDraft(
        string? profileName = null,
        string? deviceIdOverride = null,
        string? playerSpaceIdOverride = null,
        string? languageCodeOverride = null,
        string? notesOverride = null)
    {
        var profile = ResolveProfile(profileName);
        return CompileToDraft(
            profile,
            deviceIdOverride,
            playerSpaceIdOverride,
            languageCodeOverride,
            notesOverride);
    }

    public RunPreviewResult PreviewProfile(
        string? profileName = null,
        string? deviceIdOverride = null,
        string? playerSpaceIdOverride = null,
        string? languageCodeOverride = null,
        DateTimeOffset? nowUtc = null)
    {
        if (_previewService is null)
        {
            throw new InvalidOperationException(
                "RunPreviewService is not attached to this ProfileDraftBridge instance.");
        }

        var draft = BuildDraft(
            profileName,
            deviceIdOverride,
            playerSpaceIdOverride,
            languageCodeOverride);
        return _previewService.Preview(draft, nowUtc);
    }

    public static RunDraft CompileToDraft(
        HaaProfile profile,
        string? deviceIdOverride = null,
        string? playerSpaceIdOverride = null,
        string? languageCodeOverride = null,
        string? notesOverride = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var validatedName = HaaConfigStore.ValidateProfileName(profile.Name, nameof(profile));

        var deviceId = !string.IsNullOrWhiteSpace(deviceIdOverride)
            ? deviceIdOverride.Trim()
            : profile.DeviceId;
        var playerSpaceId = !string.IsNullOrWhiteSpace(playerSpaceIdOverride)
            ? playerSpaceIdOverride.Trim()
            : profile.PlayerSpaceId;
        var languageCode = !string.IsNullOrWhiteSpace(languageCodeOverride)
            ? languageCodeOverride.Trim()
            : profile.LanguageCode;
        var notes = !string.IsNullOrWhiteSpace(notesOverride)
            ? notesOverride.Trim()
            : string.IsNullOrWhiteSpace(profile.Description)
                ? $"profile:{validatedName}"
                : $"profile:{validatedName} - {profile.Description.Trim()}";

        // Pass Budget and Policy through intact so RunPreviewService.Preview enforces
        // allowPremium=false and strips unsafe policy fields (PreRunScript, PostRunScript,
        // RunProgram, Shutdown) with canonical diagnostics.
        return new RunDraft(
            Tasks: profile.Tasks ?? [],
            Budget: profile.Budget,
            Policy: profile.Policy,
            DeviceId: deviceId,
            PlayerSpaceId: playerSpaceId,
            LanguageCode: languageCode,
            Notes: notes);
    }
}
