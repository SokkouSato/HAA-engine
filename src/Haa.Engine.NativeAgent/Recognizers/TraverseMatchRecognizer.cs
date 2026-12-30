using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Recognizers;

/// <summary>
/// Typed character metadata entry parsed from assets/index/characters.json or characters_lowstar.json.
/// </summary>
public sealed record TraverseCharacterEntry(
    string Name,
    string VariantId,
    string Element,
    int Rarity,
    string Weapon,
    string Path);

/// <summary>
/// Typed AR metadata entry parsed from assets/index/ar.json preserving template path,
/// rarity, and effect tags required by SupportRuleVm (areff) and Formation AR filtering.
/// </summary>
public sealed record TraverseArEntry(
    string Name,
    string Path,
    IReadOnlyList<string> Effects,
    int Rarity = 0);

/// <summary>
/// Read-only index catalog of character, low-star character, AR, and UI template metadata
/// loaded lazily from assets/index/{characters,characters_lowstar,ar,ui}.json.
/// </summary>
public sealed class TraverseMetadataCatalog
{
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> CharacterPaths { get; }
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LowstarPaths { get; }
    public IReadOnlyDictionary<string, string> ArPaths { get; }
    public IReadOnlyDictionary<string, TraverseArEntry> ArEntries { get; }
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>> CharacterEntries { get; }
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>> LowstarEntries { get; }
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> UiMetadata { get; }

    public TraverseMetadataCatalog(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> characterPaths,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> lowstarPaths,
        IReadOnlyDictionary<string, string> arPaths,
        IReadOnlyDictionary<string, TraverseArEntry>? arEntries = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>? characterEntries = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>? lowstarEntries = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? uiMetadata = null)
    {
        CharacterPaths = characterPaths;
        LowstarPaths = lowstarPaths;
        ArPaths = arPaths;
        if (arEntries is not null)
        {
            ArEntries = arEntries;
        }
        else
        {
            var built = new Dictionary<string, TraverseArEntry>(arPaths.Count, StringComparer.Ordinal);
            foreach (var (name, path) in arPaths)
                built[name] = new TraverseArEntry(name, path, []);
            ArEntries = built;
        }

        if (characterEntries is not null)
        {
            CharacterEntries = characterEntries;
        }
        else
        {
            var builtChars = new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(characterPaths.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, byId) in characterPaths)
            {
                var inner = new Dictionary<string, TraverseCharacterEntry>(byId.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (idKey, path) in byId)
                    inner[idKey] = new TraverseCharacterEntry(name, idKey, "", 0, "", path);
                builtChars[name] = inner;
            }
            CharacterEntries = builtChars;
        }

        if (lowstarEntries is not null)
        {
            LowstarEntries = lowstarEntries;
        }
        else
        {
            var builtLow = new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(lowstarPaths.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, byElem) in lowstarPaths)
            {
                var inner = new Dictionary<string, TraverseCharacterEntry>(byElem.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var (elemKey, path) in byElem)
                    inner[elemKey] = new TraverseCharacterEntry(name, "", elemKey, 0, "", path);
                builtLow[name] = inner;
            }
            LowstarEntries = builtLow;
        }

        UiMetadata = uiMetadata ?? new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<string> GetArEffects(string? arName)
        => !string.IsNullOrWhiteSpace(arName) && ArEntries.TryGetValue(arName.Trim(), out var entry)
            ? entry.Effects
            : [];

    public string GetUiTemplate(string section, string? key)
    {
        if (string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(key))
            return "";
        if (UiMetadata.TryGetValue(section.Trim(), out var map) &&
            map.TryGetValue(key.Trim(), out var val) &&
            !string.IsNullOrWhiteSpace(val))
        {
            return val.Trim();
        }
        return "";
    }

    public List<string> GetCharacterElements(string? name, int variantId = 0)
    {
        var result = new List<string>();
        var key = (name ?? "").Trim();
        if (string.IsNullOrEmpty(key) || !CharacterEntries.TryGetValue(key, out var variants))
            return result;

        if (variantId > 0)
        {
            var idKey = variantId.ToString("D2");
            if (variants.TryGetValue(idKey, out var entry) && !string.IsNullOrWhiteSpace(entry.Element))
                result.Add(entry.Element.Trim().ToLowerInvariant());
            return result;
        }

        foreach (var entry in variants.Values)
        {
            var elem = (entry.Element ?? "").Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(elem) && !result.Contains(elem, StringComparer.Ordinal))
                result.Add(elem);
        }
        return result;
    }

    public static TraverseMetadataCatalog Empty { get; } = new(
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, TraverseArEntry>(StringComparer.Ordinal));

    public static TraverseMetadataCatalog LoadFromWorkspace(string? workspaceRoot, string? assetsDirectory = null)
    {
        var indexDir = ResolveIndexDirectory(workspaceRoot, assetsDirectory);
        if (indexDir is null)
            return Empty;

        var (chars, charEntries) = ParseCharacterIndex(Path.Combine(indexDir, "characters.json"));
        var (lowstar, lowstarEntries) = ParseLowstarIndex(Path.Combine(indexDir, "characters_lowstar.json"));
        var (arPaths, arEntries) = ParseArIndex(Path.Combine(indexDir, "ar.json"));
        var uiMeta = ParseUiIndex(Path.Combine(indexDir, "ui.json"));
        return new TraverseMetadataCatalog(chars, lowstar, arPaths, arEntries, charEntries, lowstarEntries, uiMeta);
    }

    public static string? ResolveIndexDirectory(string? workspaceRoot, string? assetsDirectory = null)
        => new NativeAssetLocator(workspaceRoot, assetsDirectory).ResolveTraverseIndexDirectory();

    private static (
        Dictionary<string, IReadOnlyDictionary<string, string>> Paths,
        Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>> Entries)
        ParseCharacterIndex(string filePath)
    {
        var paths = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var entries = new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(filePath))
            return (paths, entries);

        try
        {
            if (JsonNode.Parse(File.ReadAllText(filePath)) is not JsonObject root)
                return (paths, entries);

            foreach (var (outerKey, outerNode) in root)
            {
                if (outerNode is not JsonObject outerObj)
                    continue;
                var innerPathMap = new Dictionary<string, string>(StringComparer.Ordinal);
                var innerEntryMap = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var (innerKey, innerNode) in outerObj)
                {
                    if (innerNode is not JsonObject innerObj)
                        continue;
                    var pathStr = ReadCleanString(innerObj["path"]);
                    var elem = ReadCleanString(innerObj["element"]).ToLowerInvariant();
                    var weapon = ReadCleanString(innerObj["weapon"]).ToLowerInvariant();
                    var rarity = ReadCleanInt(innerObj["rarity"]);
                    if (!string.IsNullOrEmpty(pathStr))
                        innerPathMap[innerKey] = pathStr;
                    if (!string.IsNullOrEmpty(pathStr) || !string.IsNullOrEmpty(elem) || rarity > 0)
                        innerEntryMap[innerKey] = new TraverseCharacterEntry(outerKey, innerKey, elem, rarity, weapon, pathStr);
                }
                if (innerPathMap.Count > 0)
                    paths[outerKey] = innerPathMap;
                if (innerEntryMap.Count > 0)
                    entries[outerKey] = innerEntryMap;
            }
        }
        catch
        {
            // Ignore malformed metadata JSON and fail closed on lookup.
        }

        return (paths, entries);
    }

    private static (
        Dictionary<string, IReadOnlyDictionary<string, string>> Paths,
        Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>> Entries)
        ParseLowstarIndex(string filePath)
    {
        var paths = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var entries = new Dictionary<string, IReadOnlyDictionary<string, TraverseCharacterEntry>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(filePath))
            return (paths, entries);

        try
        {
            if (JsonNode.Parse(File.ReadAllText(filePath)) is not JsonObject root)
                return (paths, entries);

            foreach (var (outerKey, outerNode) in root)
            {
                if (outerNode is not JsonObject outerObj)
                    continue;
                var parentRarity = ReadCleanInt(outerObj["rarity"]);
                var parentWeapon = ReadCleanString(outerObj["weapon"]).ToLowerInvariant();
                var innerPathMap = new Dictionary<string, string>(StringComparer.Ordinal);
                var innerEntryMap = new Dictionary<string, TraverseCharacterEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var (innerKey, innerNode) in outerObj)
                {
                    if (innerNode is not JsonObject innerObj)
                        continue;
                    var pathStr = ReadCleanString(innerObj["path"]);
                    var rarity = ReadCleanInt(innerObj["rarity"]);
                    if (rarity <= 0)
                        rarity = parentRarity;
                    var weapon = ReadCleanString(innerObj["weapon"]).ToLowerInvariant();
                    if (string.IsNullOrEmpty(weapon) && !string.Equals(parentWeapon, "varies", StringComparison.Ordinal))
                        weapon = parentWeapon;
                    if (!string.IsNullOrEmpty(pathStr))
                        innerPathMap[innerKey] = pathStr;
                    if (!string.IsNullOrEmpty(pathStr) || rarity > 0)
                        innerEntryMap[innerKey] = new TraverseCharacterEntry(outerKey, "", innerKey.Trim().ToLowerInvariant(), rarity, weapon, pathStr);
                }
                if (innerPathMap.Count > 0)
                    paths[outerKey] = innerPathMap;
                if (innerEntryMap.Count > 0)
                    entries[outerKey] = innerEntryMap;
            }
        }
        catch
        {
            // Ignore malformed metadata JSON.
        }

        return (paths, entries);
    }

    private static Dictionary<string, IReadOnlyDictionary<string, string>> ParseUiIndex(string filePath)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(filePath))
            return result;

        try
        {
            if (JsonNode.Parse(File.ReadAllText(filePath)) is not JsonObject root)
                return result;

            foreach (var (sectionKey, sectionNode) in root)
            {
                if (sectionNode is not JsonObject sectionObj)
                    continue;
                var inner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (itemKey, itemNode) in sectionObj)
                {
                    var val = ReadCleanString(itemNode);
                    if (!string.IsNullOrEmpty(val))
                        inner[itemKey] = val;
                }
                if (inner.Count > 0)
                    result[sectionKey] = inner;
            }
        }
        catch
        {
            // Ignore malformed ui.json.
        }

        return result;
    }

    private static (Dictionary<string, string> Paths, Dictionary<string, TraverseArEntry> Entries) ParseArIndex(string filePath)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var entries = new Dictionary<string, TraverseArEntry>(StringComparer.Ordinal);
        if (!File.Exists(filePath))
            return (paths, entries);

        try
        {
            if (JsonNode.Parse(File.ReadAllText(filePath)) is not JsonObject root)
                return (paths, entries);

            foreach (var (key, node) in root)
            {
                if (node is not JsonObject obj)
                    continue;

                var pathStr = ReadCleanString(obj["path"]);
                var rarity = ReadCleanInt(obj["rarity"]);
                var effects = ParseEffectList(obj["effect"]);
                if (!string.IsNullOrEmpty(pathStr))
                    paths[key] = pathStr;

                if (!string.IsNullOrEmpty(pathStr) || effects.Count > 0 || rarity > 0)
                    entries[key] = new TraverseArEntry(key, pathStr, effects, rarity);
            }
        }
        catch
        {
            // Ignore malformed metadata JSON.
        }

        return (paths, entries);
    }

    private static string ReadCleanString(JsonNode? node)
        => node is JsonValue pv && pv.GetValueKind() == JsonValueKind.String
            ? pv.GetValue<string>().Trim().Trim('"').Trim('\'')
            : "";

    private static int ReadCleanInt(JsonNode? node)
    {
        if (node is not JsonValue jv || jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            return 0;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<double>(out var d)) return (int)d;
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), out var parsed)) return parsed;
        return 0;
    }

    private static IReadOnlyList<string> ParseEffectList(JsonNode? node)
    {
        if (node is null)
            return [];

        if (node is JsonObject obj)
        {
            var list = new List<string>(obj.Count);
            foreach (var (k, _) in obj)
            {
                var low = k.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(low) && !list.Contains(low, StringComparer.Ordinal))
                    list.Add(low);
            }
            return list;
        }

        if (node is JsonValue sv && sv.GetValueKind() == JsonValueKind.String)
        {
            var single = sv.GetValue<string>().Trim().ToLowerInvariant();
            return string.IsNullOrEmpty(single) ? [] : [single];
        }

        if (node is JsonArray arr)
        {
            var list = new List<string>(arr.Count);
            foreach (var item in arr)
            {
                if (item is JsonValue iv && iv.GetValueKind() == JsonValueKind.String)
                {
                    var text = iv.GetValue<string>().Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(text) && !list.Contains(text, StringComparer.Ordinal))
                        list.Add(text);
                }
            }
            return list;
        }

        return [];
    }
}

/// <summary>
/// NativeAOT-safe in-process custom recognizer mirroring @AgentServer.custom_recognition("TraverseMatch")
/// in src/agent/custom/reco/recutils.py: multi-template/ROI FeatureMatch traversal, count filtering,
/// single-target portrait verification via AvatarIdentifierV2, spatial box clustering, dominance check,
/// and single/multi/AR result JSON formatting.
/// </summary>
public sealed partial class TraverseMatchRecognizer : IMaaCustomRecognizer
{
    public const string HandlerName = "TraverseMatch";
    public string Name => HandlerName;

    private static readonly HashSet<string> ValidElements = new(StringComparer.Ordinal)
    {
        "all", "dark", "evil", "fire", "god", "hero", "infinity",
        "light", "none", "water", "wood", "world", "zero"
    };

    private static readonly string[] RemovablePrefixes =
    [
        "assets/resource/base/image/",
        "resource/base/image/",
        "assets/resource/image/",
        "resource/image/"
    ];

    private readonly string _workspaceRoot;
    private readonly NativeAssetLocator _assetLocator;
    private readonly string? _explicitImageBaseDir;
    private readonly Lazy<TraverseMetadataCatalog> _metadata;
    private readonly Lazy<AvatarIndexV2?> _avatarIndex;
    private readonly Func<string, IReadOnlyList<string>>? _templateEnumerator;
    private readonly Func<string, bool>? _pathExistsOverride;
    private readonly ConcurrentDictionary<string, string[]> _templateDirCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _resolvedImageBaseDir;

    public TraverseMatchRecognizer(
        string workspaceRoot,
        TraverseMetadataCatalog? metadata = null,
        Func<AvatarIndexV2?>? avatarIndexProvider = null,
        string? imageBaseDir = null,
        Func<string, IReadOnlyList<string>>? templateEnumerator = null,
        Func<string, bool>? pathExistsOverride = null,
        Func<TraverseMetadataCatalog>? metadataProvider = null,
        string? assetsDirectory = null)
    {
        _workspaceRoot = workspaceRoot ?? "";
        _assetLocator = new NativeAssetLocator(_workspaceRoot, assetsDirectory);
        _explicitImageBaseDir = imageBaseDir;
        _metadata = metadata is not null
            ? new Lazy<TraverseMetadataCatalog>(metadata)
            : metadataProvider is not null
                ? new Lazy<TraverseMetadataCatalog>(metadataProvider)
                : new Lazy<TraverseMetadataCatalog>(() => TraverseMetadataCatalog.LoadFromWorkspace(_workspaceRoot, _assetLocator.AssetsDirectory));
        _avatarIndex = avatarIndexProvider is not null
            ? new Lazy<AvatarIndexV2?>(avatarIndexProvider)
            : new Lazy<AvatarIndexV2?>(() =>
            {
                var path = _assetLocator.ResolveAvatarIndexPath();
                return path is not null ? AvatarIndexV2.TryLoad(path, out _) : null;
            });
        _templateEnumerator = templateEnumerator;
        _pathExistsOverride = pathExistsOverride;
    }

    public MaaRecognitionResult Analyze(IMaaActionContext context, MaaRecognitionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        var parsed = ParseParamObject(param.CustomRecognitionParam);
        var charName = ReadOptionalString(parsed["name"]);
        var charId = NormalizeCharId(parsed["id"]);
        var lowstarMode = false;
        var arMode = false;
        string? arName = null;
        string? charElement = null;
        string? rawTemplatePath = null;

        var meta = _metadata.Value;

        // Low-star mode priority: char_name present, char_id absent, valid element required
        if (!string.IsNullOrEmpty(charName) && string.IsNullOrEmpty(charId))
        {
            charElement = ReadOptionalString(parsed["element"]);
            if (!string.IsNullOrEmpty(charElement) && ValidElements.Contains(charElement))
            {
                lowstarMode = true;
            }
            else
            {
                return NoMatch();
            }
        }

        if (lowstarMode)
        {
            if (meta.LowstarPaths.TryGetValue(charName!, out var byElem) &&
                byElem.TryGetValue(charElement!, out var p))
            {
                rawTemplatePath = p;
            }
        }
        else if (!string.IsNullOrEmpty(charName) && !string.IsNullOrEmpty(charId))
        {
            if (!meta.CharacterPaths.TryGetValue(charName, out var byId) ||
                !byId.TryGetValue(charId, out var p) ||
                string.IsNullOrWhiteSpace(p))
            {
                return NoMatch();
            }
            rawTemplatePath = p;
        }
        else
        {
            arMode = true;
            var arNode = parsed["AR"];
            if (arNode is JsonObject arObj)
                arName = ReadOptionalString(arObj["name"]);
            else
                arName = ReadOptionalString(arNode);
            arName = arName?.Trim();

            if (string.IsNullOrEmpty(arName))
                return NoMatch();

            if (!meta.ArPaths.TryGetValue(arName, out var arPath))
            {
                // Keep exact parity: ar_name must exist in AR_DATA
                return NoMatch();
            }

            rawTemplatePath = !string.IsNullOrEmpty(arPath) ? arPath : ReadOptionalString(parsed["path"]);
        }

        var imageBaseDir = GetImageBaseDir();
        var resolvedPath = ResolveImagePath(rawTemplatePath, imageBaseDir);
        var roiOverride = ParseRoi(parsed["roi"]);
        var templateAvailable = !string.IsNullOrEmpty(resolvedPath) && PathExists(resolvedPath);

        if (!arMode)
        {
            var singleTarget = ReadBool(parsed["single_target"]);
            var charIdInt = int.TryParse(charId, out var parsedId) ? parsedId : 0;
            IReadOnlyList<string> tplFiles = templateAvailable
                ? EnumerateTemplates(resolvedPath!, imageBaseDir)
                : [];
            if (tplFiles.Count == 0)
            {
                return LocateCharacterWithoutTemplates(
                    param, charName, charId, charIdInt, charElement, singleTarget, roiOverride, rawTemplatePath);
            }

            var minCount = singleTarget ? 15 : 11;
            var allHits = new List<TemplateHit>();

            foreach (var tplRel in tplFiles)
            {
                var overrideJson = BuildFeatureMatchOverride(tplRel, roiOverride);
                var reco = context.RunRecognition("UtilsFeatureMatch", param.Frame, overrideJson);
                if (reco is null || !reco.Hit)
                    continue;

                var hits = ExtractFeatureHits(reco);
                if (hits.Count == 0)
                    continue;

                foreach (var (box, count) in hits)
                {
                    if (count < minCount || box.X == 0)
                        continue;

                    if (singleTarget && count < 32)
                    {
                        var idx = _avatarIndex.Value;
                        if (!AvatarIdentifierV2.VerifyCharacterPortrait(
                                param.Frame, box, charName, charIdInt, charElement, idx))
                        {
                            continue;
                        }
                    }

                    allHits.Add(new TemplateHit(tplRel, ExtractSkinFromTemplate(tplRel), box, count));
                }

                if (singleTarget && allHits.Any(h => h.Count >= 40))
                    break;
            }

            if (allHits.Count == 0)
                return NoMatch();

            // Cluster nearby boxes (center distance < 10 px on both axes)
            var clusters = new List<List<TemplateHit>>();
            foreach (var hit in allHits)
            {
                var placed = false;
                foreach (var cluster in clusters)
                {
                    if (BoxesSimilar(cluster[0].Box, hit.Box, 10.0))
                    {
                        cluster.Add(hit);
                        placed = true;
                        break;
                    }
                }
                if (!placed)
                    clusters.Add([hit]);
            }

            // Pick highest-count template per cluster and sort descending by count
            var results = new List<TemplateHit>(clusters.Count);
            foreach (var cluster in clusters)
            {
                var best = cluster[0];
                for (var i = 1; i < cluster.Count; i++)
                {
                    if (cluster[i].Count > best.Count)
                        best = cluster[i];
                }
                results.Add(best);
            }
            results.Sort((a, b) => b.Count.CompareTo(a.Count));

            if (results.Count > 1)
            {
                if (singleTarget)
                {
                    var top = results[0];
                    var second = results[1];
                    if (top.Count >= 24 && top.Count >= second.Count * 1.6)
                    {
                        return new MaaRecognitionResult(
                            Matched: true,
                            Box: top.Box,
                            DetailJson: BuildSingleCharDetail(top.Skin, top.Template, charName, charId));
                    }
                    return NoMatch();
                }

                var multiDetail = new JsonObject();
                for (var idx = 0; idx < results.Count; idx++)
                {
                    var r = results[idx];
                    multiDetail[$"res_{idx}"] = new JsonObject
                    {
                        ["skin"] = r.Skin,
                        ["path"] = r.Template,
                        ["box"] = new JsonArray(r.Box.X, r.Box.Y, r.Box.Width, r.Box.Height),
                        ["name"] = charName,
                        ["id"] = charId,
                        ["count"] = r.Count,
                        ["iffriend"] = false
                    };
                }
                return new MaaRecognitionResult(
                    Matched: true,
                    Box: new MaaRect(0, 0, 1, 1),
                    DetailJson: multiDetail.ToJsonString());
            }
            else
            {
                var r = results[0];
                return new MaaRecognitionResult(
                    Matched: true,
                    Box: r.Box,
                    DetailJson: BuildSingleCharDetail(r.Skin, r.Template, charName, charId));
            }
        }
        else
        {
            if (!templateAvailable)
                return LocateArWithoutTemplate(param, arName, roiOverride, rawTemplatePath);

            var templateRel = ToRelativeTemplatePath(resolvedPath!, imageBaseDir);
            var overrideJson = BuildFeatureMatchOverride(templateRel, roiOverride);
            var arReco = context.RunRecognition("UtilsFeatureMatch", param.Frame, overrideJson);
            if (arReco is null || !arReco.Hit)
                return NoMatch();

            var matchedBox = ExtractBestBox(arReco);
            if (!matchedBox.HasValue)
                return NoMatch();

            var detail = new JsonObject
            {
                ["path"] = templateRel,
                ["name"] = arName
            };
            return new MaaRecognitionResult(
                Matched: true,
                Box: matchedBox.Value,
                DetailJson: detail.ToJsonString());
        }
    }

    public static string ExtractSkinFromTemplate(string templateStr)
    {
        var stem = Path.GetFileNameWithoutExtension(templateStr.Replace('\\', '/'));
        if (string.IsNullOrEmpty(stem))
            return "";

        if (TryExtractTrailingSkinToken(stem.AsSpan(), out var trailingToken))
            return trailingToken.ToString().ToLowerInvariant();

        var parts = stem.Split('_');
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            if (IsExactSkinToken(parts[i].AsSpan()))
                return parts[i].ToLowerInvariant();
        }
        return stem;
    }

    private static bool TryExtractTrailingSkinToken(ReadOnlySpan<char> stem, out ReadOnlySpan<char> token)
    {
        if (stem.EndsWith("default", StringComparison.OrdinalIgnoreCase))
        {
            token = stem[^"default".Length..];
            return true;
        }

        var digitStart = stem.Length;
        while (digitStart > 0 && char.IsDigit(stem[digitStart - 1]))
            digitStart--;

        if (digitStart < stem.Length && digitStart >= 4 &&
            stem.Slice(digitStart - 4, 4).Equals("skin", StringComparison.OrdinalIgnoreCase))
        {
            token = stem[(digitStart - 4)..];
            return true;
        }

        token = default;
        return false;
    }

    private static bool IsExactSkinToken(ReadOnlySpan<char> part)
    {
        if (part.Equals("default", StringComparison.OrdinalIgnoreCase))
            return true;
        if (part.Length <= 4 || !part[..4].Equals("skin", StringComparison.OrdinalIgnoreCase))
            return false;
        for (var i = 4; i < part.Length; i++)
        {
            if (!char.IsDigit(part[i]))
                return false;
        }
        return true;
    }

    public static bool BoxesSimilar(MaaRect a, MaaRect b, double threshold = 10.0)
    {
        var cxA = a.X + a.Width / 2.0;
        var cyA = a.Y + a.Height / 2.0;
        var cxB = b.X + b.Width / 2.0;
        var cyB = b.Y + b.Height / 2.0;
        return Math.Abs(cxA - cxB) < threshold && Math.Abs(cyA - cyB) < threshold;
    }

    private string GetImageBaseDir()
    {
        if (_resolvedImageBaseDir is not null)
            return _resolvedImageBaseDir;

        if (_explicitImageBaseDir is not null)
        {
            _resolvedImageBaseDir = _explicitImageBaseDir;
            return _resolvedImageBaseDir;
        }

        var resolved = _assetLocator.ResolveTraverseImageDirectory();
        if (resolved is not null)
        {
            _resolvedImageBaseDir = resolved;
            return _resolvedImageBaseDir;
        }

        var candidates = _assetLocator.GetTraverseImageDirectoryCandidates();
        _resolvedImageBaseDir = candidates.Count > 0 ? candidates[0] : "";
        return _resolvedImageBaseDir;
    }

    public string? ResolveImagePath(string? rawPath, string imageBaseDir)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;

        var pathStr = rawPath.Replace('\\', '/').Trim();
        while (pathStr.StartsWith("./", StringComparison.Ordinal))
            pathStr = pathStr[2..];

        foreach (var prefix in RemovablePrefixes)
        {
            if (pathStr.StartsWith(prefix, StringComparison.Ordinal))
            {
                pathStr = pathStr[prefix.Length..];
                break;
            }
        }

        string resolved;
        if (Path.IsPathRooted(pathStr))
        {
            resolved = pathStr;
        }
        else if (!string.IsNullOrEmpty(imageBaseDir))
        {
            resolved = Path.Combine(imageBaseDir, pathStr.Replace('/', Path.DirectorySeparatorChar));
        }
        else
        {
            resolved = pathStr;
        }

        if (resolved.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !PathExists(resolved))
        {
            var jpgFallback = Path.ChangeExtension(resolved, ".jpg");
            if (PathExists(jpgFallback))
                return jpgFallback;
        }

        return resolved;
    }

    private bool PathExists(string path)
    {
        if (_pathExistsOverride is not null)
            return _pathExistsOverride(path);
        return File.Exists(path) || Directory.Exists(path);
    }

    /// <summary>
    /// Zero-loose-file fallback: when image/character templates are not shipped (single WebP
    /// sprite atlas builds), locate the requested character tiles directly from the descriptor bank.
    /// </summary>
    private MaaRecognitionResult LocateCharacterWithoutTemplates(
        MaaRecognitionParam param,
        string? charName,
        string? charId,
        int charIdInt,
        string? charElement,
        bool singleTarget,
        MaaRect? roiOverride,
        string? rawTemplatePath)
    {
        var index = _avatarIndex.Value;
        if (index is null)
            return NoMatch();

        var hits = AvatarIdentifierV2.LocateCharacterInRegion(
            param.Frame, roiOverride, index, charName, charIdInt, charElement, singleTarget);
        if (hits.Count == 0)
            return NoMatch();

        var fallbackRel = NormalizeFallbackTemplateRel(rawTemplatePath);
        if (hits.Count == 1 || singleTarget)
        {
            var hit = hits[0];
            var path = string.IsNullOrWhiteSpace(hit.Template) ? fallbackRel : hit.Template;
            return new MaaRecognitionResult(true, hit.Box, BuildSingleCharDetail(hit.Skin, path, charName, charId));
        }

        var multiDetail = new JsonObject();
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            multiDetail[$"res_{i}"] = new JsonObject
            {
                ["skin"] = hit.Skin,
                ["path"] = string.IsNullOrWhiteSpace(hit.Template) ? fallbackRel : hit.Template,
                ["box"] = new JsonArray(hit.Box.X, hit.Box.Y, hit.Box.Width, hit.Box.Height),
                ["name"] = charName,
                ["id"] = charId,
                ["count"] = hit.PseudoCount,
                ["iffriend"] = false
            };
        }

        return new MaaRecognitionResult(true, new MaaRect(0, 0, 1, 1), multiDetail.ToJsonString());
    }

    /// <summary>
    /// Zero-loose-file fallback for AR cards: locate the card rectangle from the descriptor bank
    /// when image/ar templates are absent.
    /// </summary>
    private MaaRecognitionResult LocateArWithoutTemplate(
        MaaRecognitionParam param,
        string? arName,
        MaaRect? roiOverride,
        string? rawTemplatePath)
    {
        var index = _avatarIndex.Value;
        if (index is null)
            return NoMatch();

        var box = AvatarIdentifierV2.LocateArInRegion(param.Frame, roiOverride, index, arName);
        if (!box.HasValue)
            return NoMatch();

        var detail = new JsonObject
        {
            ["path"] = NormalizeFallbackTemplateRel(rawTemplatePath),
            ["name"] = arName
        };
        return new MaaRecognitionResult(true, box.Value, detail.ToJsonString());
    }

    private static string NormalizeFallbackTemplateRel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        var pathStr = raw.Replace('\\', '/').Trim();
        while (pathStr.StartsWith("./", StringComparison.Ordinal))
            pathStr = pathStr[2..];

        foreach (var prefix in RemovablePrefixes)
        {
            if (pathStr.StartsWith(prefix, StringComparison.Ordinal))
            {
                pathStr = pathStr[prefix.Length..];
                break;
            }
        }

        return pathStr;
    }

    private IReadOnlyList<string> EnumerateTemplates(string resolvedPath, string imageBaseDir)
    {
        if (_templateEnumerator is not null)
            return _templateEnumerator(resolvedPath);

        if (File.Exists(resolvedPath))
            return [ToRelativeTemplatePath(resolvedPath, imageBaseDir)];

        if (!Directory.Exists(resolvedPath))
            return [];

        var cacheKey = Path.GetFullPath(resolvedPath);
        return _templateDirCache.GetOrAdd(cacheKey, key =>
        {
            var files = Directory.EnumerateFiles(key, "*", SearchOption.AllDirectories)
                .Where(f =>
                {
                    var ext = Path.GetExtension(f);
                    return ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => ToRelativeTemplatePath(f, imageBaseDir))
                .ToArray();
            return files;
        });
    }

    private static string ToRelativeTemplatePath(string resolvedPath, string imageBaseDir)
    {
        if (!string.IsNullOrEmpty(imageBaseDir))
        {
            try
            {
                var rel = Path.GetRelativePath(imageBaseDir, resolvedPath);
                if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                    return rel.Replace('\\', '/');
            }
            catch
            {
                // Fall through to normalized path.
            }
        }
        return resolvedPath.Replace('\\', '/');
    }

    private static string BuildSingleCharDetail(string skin, string path, string? charName, string? charId)
    {
        var obj = new JsonObject
        {
            ["skin"] = skin,
            ["path"] = path,
            ["name"] = charName,
            ["id"] = charId,
            ["iffriend"] = false
        };
        return obj.ToJsonString();
    }

    private static string BuildFeatureMatchOverride(string templateRel, MaaRect? roi)
    {
        var paramObj = new JsonObject
        {
            ["template"] = templateRel
        };
        if (roi.HasValue)
            paramObj["roi"] = new JsonArray(roi.Value.X, roi.Value.Y, roi.Value.Width, roi.Value.Height);

        var root = new JsonObject
        {
            ["UtilsFeatureMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["param"] = paramObj
                }
            }
        };
        return root.ToJsonString();
    }

    private static List<(MaaRect Box, int Count)> ExtractFeatureHits(MaaRecognitionDetail reco)
    {
        var hits = new List<(MaaRect, int)>();

        if (!string.IsNullOrWhiteSpace(reco.RawDetailJson))
        {
            try
            {
                if (JsonNode.Parse(reco.RawDetailJson) is JsonObject obj &&
                    obj["filtered"] is JsonArray arr &&
                    arr.Count > 0)
                {
                    foreach (var node in arr.OfType<JsonObject>())
                    {
                        var box = ParseBoxArray(node["box"] as JsonArray);
                        if (!box.HasValue)
                            continue;
                        var count = ReadInt(node["count"]);
                        if (count == 0 && node["score"] is JsonValue sv && sv.TryGetValue<double>(out var sc))
                            count = (int)Math.Round(sc);
                        hits.Add((box.Value, count));
                    }
                    if (hits.Count > 0)
                        return hits;
                }
            }
            catch
            {
                // Fall back to FilteredResults below.
            }
        }

        foreach (var item in reco.FilteredResults)
            hits.Add((item.Box, (int)Math.Round(item.Score)));

        return hits;
    }

    private static MaaRect? ExtractBestBox(MaaRecognitionDetail reco)
    {
        if (!string.IsNullOrWhiteSpace(reco.RawDetailJson))
        {
            try
            {
                if (JsonNode.Parse(reco.RawDetailJson) is JsonObject obj &&
                    obj["best"] is JsonObject bestObj)
                {
                    var bestBox = ParseBoxArray(bestObj["box"] as JsonArray);
                    if (bestBox.HasValue)
                        return bestBox.Value;
                }
            }
            catch
            {
                // Ignore malformed JSON.
            }
        }

        if (reco.Box.HasValue)
            return reco.Box.Value;
        if (reco.FilteredResults.Count > 0)
            return reco.FilteredResults[0].Box;
        return null;
    }

    private static JsonObject ParseParamObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new JsonObject();
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
                node = JsonNode.Parse(jv.GetValue<string>());
            return node as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static string? NormalizeCharId(JsonNode? node)
    {
        if (node is null)
            return null;
        if (node is JsonValue jv)
        {
            if (jv.GetValueKind() == JsonValueKind.Number && jv.TryGetValue<int>(out var intVal))
                return intVal.ToString("D2");
            if (jv.GetValueKind() == JsonValueKind.String)
            {
                var s = jv.GetValue<string>();
                if (string.IsNullOrEmpty(s))
                    return null;
                var allDigits = true;
                foreach (var ch in s)
                {
                    if (!char.IsAsciiDigit(ch)) { allDigits = false; break; }
                }
                return allDigits ? s.PadLeft(2, '0') : s;
            }
        }
        return null;
    }

    private static string? ReadOptionalString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>() : null;

    private static bool ReadBool(JsonNode? node)
    {
        if (node is JsonValue jv)
        {
            if (jv.GetValueKind() == JsonValueKind.True) return true;
            if (jv.GetValueKind() == JsonValueKind.False) return false;
            if (jv.TryGetValue<int>(out var iv)) return iv != 0;
        }
        return false;
    }

    private static int ReadInt(JsonNode? node)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var i)) return i;
            if (jv.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        }
        return 0;
    }

    private static MaaRect? ParseRoi(JsonNode? node)
        => ParseBoxArray(node as JsonArray);

    private static MaaRect? ParseBoxArray(JsonArray? arr)
    {
        if (arr is null || arr.Count < 4)
            return null;
        return new MaaRect(ReadInt(arr[0]), ReadInt(arr[1]), ReadInt(arr[2]), ReadInt(arr[3]));
    }

    private static MaaRecognitionResult NoMatch() => new(false, default, "");

    private readonly record struct TemplateHit(string Template, string Skin, MaaRect Box, int Count);
}
