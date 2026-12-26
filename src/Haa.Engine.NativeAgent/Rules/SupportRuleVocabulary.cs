namespace Haa.Engine.NativeAgent.Rules;

/// <summary>
/// Shared, NativeAOT-safe canonical vocabulary for support rule sort modes,
/// element/tab aliases, OCR tab labels, and quest counter element tokens.
/// </summary>
public static class SupportRuleVocabulary
{
    public static readonly string[] AllSupportTabs =
    [
        "default", "fire", "water", "wood", "light", "dark",
        "evil", "hero", "world", "all", "zero", "infinity"
    ];

    public static readonly string[] MajorSupportTabs =
    [
        "default", "fire", "water", "wood", "light", "dark",
        "all", "world", "hero", "evil"
    ];

    public static readonly Dictionary<string, string> SortModeAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["atk"] = "atk",
            ["hp"] = "hp",
            ["level"] = "level",
            ["lv"] = "level",
            ["skill"] = "skill",
            ["skl"] = "skill",
            ["sa_lv"] = "sa_lv",
            ["s.a.lv"] = "sa_lv",
            ["sa"] = "sa_lv",
            ["sal"] = "sa_lv",
            ["salv"] = "sa_lv",
            ["s_a_lv"] = "sa_lv",
            ["ar_lv"] = "ar_lv",
            ["arlv"] = "ar_lv",
            ["hp_plus_atk"] = "hp_plus_atk",
            ["composite"] = "composite",
            ["weighted"] = "weighted",
            ["expression"] = "expression",
            ["formula"] = "expression"
        };

    public static readonly Dictionary<string, string[]> ElementTabLabels =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["default"] = ["free"],
            ["fire"] = ["火", "fire"],
            ["water"] = ["水", "water"],
            ["wood"] = ["木", "wood"],
            ["light"] = ["天", "光", "light", "aether"],
            ["dark"] = ["冥", "暗", "闇", "dark", "nether", "shadow"],
            ["evil"] = ["魔", "evil", "valiant", "infernal"],
            ["hero"] = ["英雄", "hero"],
            ["world"] = ["世界", "world"],
            ["all"] = ["全", "all", "omnipotent"],
            ["zero"] = ["零", "zero"],
            ["infinity"] = ["无限", "無限", "infinity"]
        };

    public static readonly (string[] Tokens, string CounterElement)[] QuestCounterElements =
    [
        (["火", "fire", "炎"], "water"),
        (["水", "water", "氷", "冰"], "wood"),
        (["木", "wood", "草", "森"], "fire"),
        (["天", "光", "light", "aether"], "dark"),
        (["冥", "暗", "闇", "dark", "nether", "shadow"], "light")
    ];

    private static readonly Dictionary<string, string> ElementAliases = BuildElementAliases();

    private static Dictionary<string, string> BuildElementAliases()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["default"] = "default",
            ["free"] = "default",
            ["god"] = "default"
        };

        foreach (var tab in AllSupportTabs)
            map[tab] = tab;

        foreach (var (tab, labels) in ElementTabLabels)
        {
            foreach (var label in labels)
                map[label] = tab;
        }

        return map;
    }

    public static string NormalizeSortMode(string? rawMode)
    {
        if (string.IsNullOrWhiteSpace(rawMode))
            return "atk";

        if (SortModeAliases.TryGetValue(rawMode, out var direct))
            return direct;

        var trimmed = rawMode.Trim();
        if (SortModeAliases.TryGetValue(trimmed, out var canonical))
            return canonical;

        return trimmed.ToLowerInvariant();
    }

    public static bool TryNormalizeElementAlias(string? raw, out string canonical)
    {
        if (string.IsNullOrEmpty(raw))
        {
            canonical = "";
            return false;
        }

        if (ElementAliases.TryGetValue(raw, out canonical!))
            return true;

        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            canonical = "";
            return false;
        }

        if (trimmed.Length != raw.Length && ElementAliases.TryGetValue(trimmed, out canonical!))
            return true;

        canonical = "";
        return false;
    }

    public static string? NormalizeTabKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        if (TryNormalizeElementAlias(raw, out var canonical))
            return canonical;

        return null;
    }

    public static string NormalizeElementValue(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";

        if (ElementAliases.TryGetValue(raw, out var direct))
            return direct;

        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return "";

        if (trimmed.Length != raw.Length && ElementAliases.TryGetValue(trimmed, out var canonical))
            return canonical;

        return trimmed.ToLowerInvariant();
    }
}
