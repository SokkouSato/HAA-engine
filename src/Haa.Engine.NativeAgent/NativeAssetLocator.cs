namespace Haa.Engine.NativeAgent;

/// <summary>
/// Centralized, NativeAOT-safe native asset path resolver unifying lookup precedence across
/// external --assets directories, environment overrides, workspace fallbacks, and legacy repos.
/// </summary>
public sealed class NativeAssetLocator
{
    public const string AvatarIndexFileName = "avatar_descriptors_v2.npz";
    public const string AvatarIndexBinaryFileName = "avatar_descriptors_v2.hbin";
    public const string LayoutConfigFileName = "layout.v1.json";

    public string WorkspaceRoot { get; }
    public string? AssetsDirectory { get; }

    public NativeAssetLocator(string? workspaceRoot, string? assetsDirectory = null)
    {
        WorkspaceRoot = NormalizeDirectoryPath(workspaceRoot) ?? "";
        AssetsDirectory = NormalizeDirectoryPath(assetsDirectory);
    }

    public TinyOcrAssetPaths ResolveTinyOcrAssets(string? explicitDirectory = null)
    {
        var dirs = GetTinyOcrSearchDirectories(explicitDirectory);
        foreach (var dir in dirs)
        {
            if (TryResolveHaa32MultiInDirectory(dir, dirs, out var multi))
                return multi;
            if (TryResolveLegacyTinyInDirectory(dir, dirs, out var legacy))
                return legacy;
        }

        return new TinyOcrAssetPaths(false, null, null, null, dirs);
    }

    public TinyOcrAssetPaths ResolveHaaTextOcrAssets(string? explicitDirectory = null)
    {
        var dirs = GetTinyOcrSearchDirectories(explicitDirectory);
        foreach (var dir in dirs)
        {
            if (TryResolveHaa32MultiInDirectory(dir, dirs, out var multi))
                return multi;
        }

        return new TinyOcrAssetPaths(false, null, null, null, dirs, TinyOcrBridge.VariantHaa32Multi);
    }

    public TinyOcrAssetPaths ResolveLegacyTinyOcrAssets(string? explicitDirectory = null)
    {
        var dirs = GetTinyOcrSearchDirectories(explicitDirectory);
        foreach (var dir in dirs)
        {
            if (TryResolveLegacyTinyInDirectory(dir, dirs, out var legacy))
                return legacy;
        }

        return new TinyOcrAssetPaths(false, null, null, null, dirs, TinyOcrBridge.VariantLegacyTiny);
    }

    private IReadOnlyList<string> GetTinyOcrSearchDirectories(string? explicitDirectory)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? p)
        {
            var full = NormalizeDirectoryPath(p);
            if (full is not null && seen.Add(full))
                dirs.Add(full);
        }

        Add(explicitDirectory);
        Add(Environment.GetEnvironmentVariable("HAA_OCR_TINY_DIR"));
        if (!string.IsNullOrWhiteSpace(AssetsDirectory))
            Add(Path.Combine(AssetsDirectory, "model", "ocr_tiny"));
        if (!string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            Add(Path.Combine(WorkspaceRoot, "assets", "model", "ocr_tiny"));
            Add(Path.Combine(WorkspaceRoot, "game", "model", "ocr_tiny"));
            Add(Path.Combine(WorkspaceRoot, "src", "native", "ocr_text", "build"));
            Add(Path.Combine(WorkspaceRoot, "src", "native", "ocr_tiny", "build"));
            Add(Path.Combine(WorkspaceRoot, "native", "ocr_text"));
            Add(Path.Combine(WorkspaceRoot, "native", "ocr_tiny"));
        }
        var baseDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        if (baseDir is not null)
        {
            Add(Path.Combine(baseDir, "assets", "model", "ocr_tiny"));
            Add(Path.Combine(baseDir, "game", "model", "ocr_tiny"));
            Add(Path.Combine(baseDir, "model", "ocr_tiny"));
            Add(baseDir);
        }
        var legacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        if (!string.IsNullOrWhiteSpace(legacyRepo))
        {
            Add(Path.Combine(legacyRepo, "assets", "model", "ocr_tiny"));
            Add(Path.Combine(legacyRepo, "src", "native", "ocr_text", "build"));
        }

        return dirs;
    }

    private static bool TryResolveHaa32MultiInDirectory(
        string dir,
        IReadOnlyList<string> searchedDirs,
        out TinyOcrAssetPaths resolved)
    {
        var dll = Path.Combine(dir, HaaTextOcrBridge.DllFileName);
        var model = Path.Combine(dir, HaaTextOcrBridge.ModelFileName);
        if (File.Exists(dll) && File.Exists(model))
        {
            resolved = new TinyOcrAssetPaths(true, dll, model, null, searchedDirs, TinyOcrBridge.VariantHaa32Multi);
            return true;
        }

        resolved = null!;
        return false;
    }

    private static bool TryResolveLegacyTinyInDirectory(
        string dir,
        IReadOnlyList<string> searchedDirs,
        out TinyOcrAssetPaths resolved)
    {
        var dll = Path.Combine(dir, TinyOcrBridge.DllFileName);
        var weights = Path.Combine(dir, TinyOcrBridge.WeightsFileName);
        var keys = Path.Combine(dir, TinyOcrBridge.KeysFileName);
        if (!File.Exists(keys))
        {
            var parent = Directory.GetParent(dir)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent))
            {
                var parentKeys = Path.Combine(parent, TinyOcrBridge.KeysFileName);
                if (File.Exists(parentKeys))
                    keys = parentKeys;
            }
        }

        if (File.Exists(dll) && File.Exists(weights) && File.Exists(keys))
        {
            resolved = new TinyOcrAssetPaths(true, dll, weights, keys, searchedDirs, TinyOcrBridge.VariantLegacyTiny);
            return true;
        }

        resolved = null!;
        return false;
    }

    public string? ResolveAvatarIndexPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        var envPath = Environment.GetEnvironmentVariable("HAA_AVATAR_INDEX_V2_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return Path.GetFullPath(envPath);

        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string path)
        {
            var full = NormalizeDirectoryPath(path);
            if (full is not null && seen.Add(full))
                candidates.Add(full);
        }

        void AddPair(string dir)
        {
            AddCandidate(Path.Combine(dir, AvatarIndexBinaryFileName));
            AddCandidate(Path.Combine(dir, AvatarIndexFileName));
        }

        if (!string.IsNullOrWhiteSpace(AssetsDirectory))
            AddPair(Path.Combine(AssetsDirectory, "index"));

        if (!string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            AddPair(Path.Combine(WorkspaceRoot, "assets", "index"));
            AddPair(Path.Combine(WorkspaceRoot, "game", "index"));
            AddPair(Path.Combine(WorkspaceRoot, "resource", "index"));
            AddPair(Path.Combine(WorkspaceRoot, "index"));
        }

        var baseDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        if (baseDir is not null)
        {
            AddPair(Path.Combine(baseDir, "assets", "index"));
            AddPair(Path.Combine(baseDir, "game", "index"));
            AddPair(Path.Combine(baseDir, "resource", "index"));
            AddPair(Path.Combine(baseDir, "index"));
            AddPair(baseDir);
        }

        var legacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        if (!string.IsNullOrWhiteSpace(legacyRepo))
            AddPair(Path.Combine(legacyRepo, "assets", "index"));

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    public string? ResolveTraverseIndexDirectory()
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string path)
        {
            var full = NormalizeDirectoryPath(path);
            if (full is not null && seen.Add(full))
                candidates.Add(full);
        }

        if (!string.IsNullOrWhiteSpace(AssetsDirectory))
            AddCandidate(Path.Combine(AssetsDirectory, "index"));

        if (!string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            AddCandidate(Path.Combine(WorkspaceRoot, "assets", "index"));
            AddCandidate(Path.Combine(WorkspaceRoot, "game", "index"));
            AddCandidate(Path.Combine(WorkspaceRoot, "resource", "index"));
            AddCandidate(Path.Combine(WorkspaceRoot, "index"));
        }

        var baseDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        if (baseDir is not null)
        {
            AddCandidate(Path.Combine(baseDir, "assets", "index"));
            AddCandidate(Path.Combine(baseDir, "game", "index"));
            AddCandidate(Path.Combine(baseDir, "resource", "index"));
            AddCandidate(Path.Combine(baseDir, "index"));
        }

        var legacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        if (!string.IsNullOrWhiteSpace(legacyRepo))
            AddCandidate(Path.Combine(legacyRepo, "assets", "index"));

        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir) &&
                (File.Exists(Path.Combine(dir, "characters.json")) ||
                 File.Exists(Path.Combine(dir, "ar.json")) ||
                 File.Exists(Path.Combine(dir, "ui.json"))))
            {
                return dir;
            }
        }

        return null;
    }

    public IReadOnlyList<string> GetTraverseImageDirectoryCandidates()
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string path)
        {
            var full = NormalizeDirectoryPath(path);
            if (full is not null && seen.Add(full))
                candidates.Add(full);
        }

        if (!string.IsNullOrWhiteSpace(AssetsDirectory))
        {
            AddCandidate(Path.Combine(AssetsDirectory, "resource", "base", "image"));
            AddCandidate(Path.Combine(AssetsDirectory, "resource", "image"));
        }

        if (!string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            AddCandidate(Path.Combine(WorkspaceRoot, "resource", "base", "image"));
            AddCandidate(Path.Combine(WorkspaceRoot, "assets", "resource", "base", "image"));
            AddCandidate(Path.Combine(WorkspaceRoot, "game", "resource", "base", "image"));
            AddCandidate(Path.Combine(WorkspaceRoot, "resource", "image"));
            AddCandidate(Path.Combine(WorkspaceRoot, "assets", "resource", "image"));
            AddCandidate(Path.Combine(WorkspaceRoot, "game", "resource", "image"));
        }

        var baseDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        if (baseDir is not null)
        {
            AddCandidate(Path.Combine(baseDir, "assets", "resource", "base", "image"));
            AddCandidate(Path.Combine(baseDir, "game", "resource", "base", "image"));
            AddCandidate(Path.Combine(baseDir, "resource", "base", "image"));
            AddCandidate(Path.Combine(baseDir, "assets", "resource", "image"));
            AddCandidate(Path.Combine(baseDir, "game", "resource", "image"));
            AddCandidate(Path.Combine(baseDir, "resource", "image"));
        }

        var legacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        if (!string.IsNullOrWhiteSpace(legacyRepo))
            AddCandidate(Path.Combine(legacyRepo, "assets", "resource", "base", "image"));

        return candidates;
    }

    public string? ResolveTraverseImageDirectory(string? explicitImageBaseDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitImageBaseDir))
        {
            var fullExplicit = NormalizeDirectoryPath(explicitImageBaseDir);
            if (fullExplicit is not null && Directory.Exists(fullExplicit))
                return fullExplicit;
        }

        foreach (var candidate in GetTraverseImageDirectoryCandidates())
        {
            if (Directory.Exists(candidate))
                return candidate;
        }

        return null;
    }

    public IReadOnlyList<string> GetCombatConfigRoots()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRoot(string path)
        {
            var full = NormalizeDirectoryPath(path);
            if (full is not null && seen.Add(full))
                roots.Add(full);
        }

        // Local workspace user presets always take priority over shared external --assets configs.
        if (!string.IsNullOrWhiteSpace(WorkspaceRoot))
            AddRoot(Path.Combine(WorkspaceRoot, "data", "auto_combat"));

        if (!string.IsNullOrWhiteSpace(AssetsDirectory))
            AddRoot(Path.Combine(AssetsDirectory, "data", "auto_combat"));

        if (!string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            AddRoot(Path.Combine(WorkspaceRoot, "assets", "data", "auto_combat"));
            AddRoot(Path.Combine(WorkspaceRoot, "game", "data", "auto_combat"));
        }

        var baseDir = NormalizeDirectoryPath(AppContext.BaseDirectory);
        if (baseDir is not null)
        {
            AddRoot(Path.Combine(baseDir, "assets", "data", "auto_combat"));
            AddRoot(Path.Combine(baseDir, "game", "data", "auto_combat"));
            AddRoot(Path.Combine(baseDir, "data", "auto_combat"));
        }

        return roots;
    }

    public string? ResolveLayoutConfigPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        // Workspace overrides always take precedence over shared external --assets layout data.
        if (!string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            var workspaceOverride = Path.Combine(WorkspaceRoot, "overrides", LayoutConfigFileName);
            if (File.Exists(workspaceOverride))
                return Path.GetFullPath(workspaceOverride);
        }

        if (!string.IsNullOrWhiteSpace(AssetsDirectory))
        {
            var assetsLayout = Path.Combine(AssetsDirectory, "data", LayoutConfigFileName);
            if (File.Exists(assetsLayout))
                return Path.GetFullPath(assetsLayout);
        }

        if (!string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            var wsAssetsLayout = Path.Combine(WorkspaceRoot, "assets", "data", LayoutConfigFileName);
            if (File.Exists(wsAssetsLayout))
                return Path.GetFullPath(wsAssetsLayout);

            var wsGameLayout = Path.Combine(WorkspaceRoot, "game", "data", LayoutConfigFileName);
            if (File.Exists(wsGameLayout))
                return Path.GetFullPath(wsGameLayout);
        }

        return null;
    }

    private static string? NormalizeDirectoryPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;
        try
        {
            return Path.GetFullPath(rawPath.Trim());
        }
        catch
        {
            return null;
        }
    }
}
