using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Recognizers;

namespace Haa.Engine.NativeAgent.Rules;

public sealed record SupportRuleFilterItem(
    int Indent,
    bool IsOr,
    bool IsNot,
    string Logic,
    string Field,
    string Op,
    string StringValue,
    double NumericValue,
    bool BoolValue,
    int VariantId,
    string Element);

public sealed record SupportRuleSortConfig(
    string Mode,
    string Expression,
    IReadOnlyDictionary<string, double> Weights,
    bool Descending);

public sealed record NormalizedSupportRule(
    string SearchLevel,
    int? SearchLevelCount,
    IReadOnlyList<string> SearchElements,
    int MaxPagesPerTab,
    string FriendMode,
    string MatchLogic,
    bool CustomFilter,
    string FilterExpression,
    IReadOnlyList<SupportRuleFilterItem> Filters,
    SupportRuleSortConfig Sort,
    string Fallback,
    JsonObject? RawRuleJson = null);

public sealed record SupportTargetCharacter(
    string Name,
    int VariantId,
    IReadOnlyList<string> Elements);

public sealed class SupportCandidateCard
{
    public int Level { get; set; }
    public int Skill { get; set; }
    public int SaLv { get; set; }
    public int Hp { get; set; }
    public int Atk { get; set; }
    public int ArLv { get; set; }
    public int SLevel { get; set; }
    public int SSkill { get; set; }
    public int SHp { get; set; }
    public int SAtk { get; set; }
    public string CharacterName { get; set; } = "";
    public int CharacterId { get; set; }
    public string ArName { get; set; } = "";
    public bool ArMatched { get; set; }
    public List<string> ArMatchedNames { get; } = [];
    public string Element { get; set; } = "";
    public bool IsFriend { get; set; }
    public string Tab { get; set; } = "";
    public int ScanPage { get; set; }
    public int Pos { get; set; }
    public int SlotIndex { get; set; }
    public MaaRect Box { get; set; }
    public int BandY0 { get; set; }
    public int BandY1 { get; set; }
    public string PlayerName { get; set; } = "";
    public int? Rank { get; set; }

    public SupportCardStats ToCardStats() => new()
    {
        Hp = Hp,
        Atk = Atk,
        Level = Level,
        Skill = Skill,
        SaLv = SaLv,
        ArLv = ArLv,
        SLevel = SLevel,
        SSkill = SSkill,
        SHp = SHp,
        SAtk = SAtk,
        IsFriend = IsFriend ? 1.0 : 0.0
    };

    public SupportCardCandidate ToRuleCandidate(TraverseMetadataCatalog? metadata = null)
    {
        var arNames = CollectArNames();
        List<string>? arEffects = null;
        if (metadata is not null && arNames.Count > 0)
        {
            arEffects = new List<string>();
            foreach (var arId in arNames)
            {
                foreach (var eff in metadata.GetArEffects(arId))
                {
                    if (!string.IsNullOrEmpty(eff) && !arEffects.Contains(eff, StringComparer.Ordinal))
                        arEffects.Add(eff);
                }
            }
        }

        return new SupportCardCandidate
        {
            Stats = ToCardStats(),
            Character = CharacterName,
            ArNames = arNames,
            ArEffects = arEffects,
            Element = Element
        };
    }

    public List<string> CollectArNames()
    {
        var names = new List<string>();
        if (ArMatched && !string.IsNullOrWhiteSpace(ArName))
            names.Add(ArName.Trim());
        foreach (var n in ArMatchedNames)
        {
            var t = (n ?? "").Trim();
            if (!string.IsNullOrEmpty(t) && !names.Contains(t, StringComparer.Ordinal))
                names.Add(t);
        }
        if (!string.IsNullOrWhiteSpace(ArName))
        {
            var t = ArName.Trim();
            if (!names.Contains(t, StringComparer.Ordinal))
                names.Add(t);
        }
        return names;
    }
}

public sealed record SupportSelectionResult(
    SupportCandidateCard? Best,
    string Reason,
    bool IsFallback,
    double Score,
    int MatchedCount);

/// <summary>
/// Wave 3B structured support rule engine with full behavioral parity to Python
/// src/agent/utils/support_rules.py, delegating custom expression/formula evaluation
/// to the zero-allocation SupportRuleVm (`rule_bc.v1`).
/// </summary>
public static class SupportRuleEngine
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

    private static readonly HashSet<string> AllSupportTabSet = new(AllSupportTabs, StringComparer.Ordinal);

    private static readonly HashSet<string> NumericFields = new(StringComparer.Ordinal)
    {
        "Level", "Skill", "S.A.Lv", "HP", "ATK", "AR_Lv", "SLevel", "SSkill", "SHP", "SATK"
    };

    private static readonly HashSet<string> Info1OnlyFields = new(StringComparer.Ordinal)
    {
        "AR_Lv"
    };

    private static readonly HashSet<string> Info2Fields = new(StringComparer.Ordinal)
    {
        "HP", "ATK", "SHP", "SATK", "SLevel", "SSkill"
    };

    private static readonly HashSet<string> SeedFields = new(StringComparer.Ordinal)
    {
        "SLevel", "SSkill", "SHP", "SATK"
    };

    public static readonly HashSet<string> ArDropEffectKeys = new(StringComparer.Ordinal)
    {
        "coin", "flower", "seed", "ar", "point",
        "character_exp", "user_exp", "community_change", "community_update"
    };

    private static readonly Dictionary<string, string> FieldAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["character"] = "character",
        ["char"] = "character",
        ["name"] = "character",
        ["ar"] = "ar",
        ["ar_card"] = "ar",
        ["ar_name"] = "ar",
        ["ar_effect"] = "ar_effect",
        ["ar_tag"] = "ar_effect",
        ["element"] = "element",
        ["attr"] = "element",
        ["attribute"] = "element",
        ["is_friend"] = "is_friend",
        ["isfriend"] = "is_friend",
        ["friend"] = "is_friend",
        ["frd"] = "is_friend",
        ["hp"] = "HP",
        ["atk"] = "ATK",
        ["lv"] = "Level",
        ["level"] = "Level",
        ["skl"] = "Skill",
        ["skill"] = "Skill",
        ["sa"] = "S.A.Lv",
        ["sal"] = "S.A.Lv",
        ["salv"] = "S.A.Lv",
        ["sa_lv"] = "S.A.Lv",
        ["s_a_lv"] = "S.A.Lv",
        ["arlv"] = "AR_Lv",
        ["ar_lv"] = "AR_Lv",
        ["slv"] = "SLevel",
        ["slevel"] = "SLevel",
        ["sskl"] = "SSkill",
        ["sskill"] = "SSkill",
        ["shp"] = "SHP",
        ["satk"] = "SATK"
    };

    private sealed class FilterTreeNode(SupportRuleFilterItem item)
    {
        public SupportRuleFilterItem Item { get; } = item;
        public List<FilterTreeNode> Children { get; } = [];
    }

    private static readonly Dictionary<string, string> SortModeAliases = new(StringComparer.OrdinalIgnoreCase)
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
        ["expression"] = "expression"
    };

    private static bool IsNegatedOp(string? op)
        => string.Equals(op, "ne", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(op, "!=", StringComparison.Ordinal);

    public static string NormalizeSortMode(string? rawMode)
    {
        var text = (rawMode ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text))
            return "atk";
        return SortModeAliases.TryGetValue(text, out var canonical) ? canonical : text;
    }

    public static string NormalizeFieldName(string? rawField)
    {
        var text = (rawField ?? "").Trim();
        if (string.IsNullOrEmpty(text))
            return "";
        var low = text.ToLowerInvariant().Replace('.', '_');
        return FieldAliases.TryGetValue(low, out var canonical) ? canonical : text;
    }

    public static double ToNumber(JsonNode? node, double defaultValue = 0.0)
    {
        if (node is not JsonValue jv)
            return defaultValue;
        var kind = jv.GetValueKind();
        if (kind == JsonValueKind.Null) return defaultValue;
        if (kind == JsonValueKind.False) return defaultValue;
        if (kind == JsonValueKind.True) return 1.0;
        if (kind == JsonValueKind.Number)
        {
            if (jv.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (jv.TryGetValue<int>(out var i)) return i;
            return defaultValue;
        }
        if (kind == JsonValueKind.String)
        {
            var s = jv.GetValue<string>().Trim();
            if (string.IsNullOrEmpty(s)) return defaultValue;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                return parsed;
        }
        return defaultValue;
    }

    public static NormalizedSupportRule? NormalizeSupportRule(JsonObject? rawSupport)
    {
        if (rawSupport?["rule"] is not JsonObject rawRule)
            return null;

        // 1. search_level (string mode or integer tab count 1..12)
        var searchLevel = "preferred";
        int? searchLevelCount = null;
        if (rawRule["search_level"] is JsonValue levelVal)
        {
            var kind = levelVal.GetValueKind();
            if (kind is JsonValueKind.True or JsonValueKind.False)
            {
                searchLevelCount = 1;
                searchLevel = "1";
            }
            else if (kind == JsonValueKind.Number && levelVal.TryGetValue<int>(out var lvlInt))
            {
                var clamped = Math.Clamp(lvlInt, 1, AllSupportTabs.Length);
                searchLevelCount = clamped;
                searchLevel = clamped.ToString(CultureInfo.InvariantCulture);
            }
            else if (kind == JsonValueKind.String)
            {
                var sLevel = levelVal.GetValue<string>().Trim().ToLowerInvariant();
                if (int.TryParse(sLevel, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt))
                {
                    var clamped = Math.Clamp(parsedInt, 1, AllSupportTabs.Length);
                    searchLevelCount = clamped;
                    searchLevel = clamped.ToString(CultureInfo.InvariantCulture);
                }
                else if (sLevel is "free" or "preferred" or "major" or "all" or "custom")
                {
                    searchLevel = sLevel;
                }
            }
        }

        // 2. search_elements
        var searchElements = new List<string>();
        if (rawRule["search_elements"] is JsonArray elemArr)
        {
            foreach (var el in elemArr)
            {
                var e = ReadString(el).ToLowerInvariant();
                if (AllSupportTabSet.Contains(e))
                    searchElements.Add(e);
            }
        }

        // 3. max_pages_per_tab (default 4, clamped 1..11)
        var rawPages = (int)Math.Round(ToNumber(rawRule["max_pages_per_tab"], 4.0));
        if (rawPages == 0) rawPages = 4;
        var maxPages = Math.Clamp(rawPages, 1, 11);

        // 4. friend_mode
        var friendMode = ReadString(rawRule["friend_mode"]).ToLowerInvariant();
        if (friendMode is not ("prefer_friend" or "only_friend" or "any"))
            friendMode = "prefer_friend";

        // 5. match_logic
        var matchLogic = ReadString(rawRule["match_logic"]).ToUpperInvariant();
        if (matchLogic is not ("AND" or "OR"))
            matchLogic = "AND";

        // 6. filters
        var filters = new List<SupportRuleFilterItem>();
        var defaultOr = matchLogic == "OR";
        if (rawRule["filters"] is JsonArray filterArr)
        {
            for (var idx = 0; idx < filterArr.Count; idx++)
            {
                if (filterArr[idx] is not JsonObject item)
                    continue;

                var field = NormalizeFieldName(ReadString(item["field"]));
                var indent = Math.Clamp((int)Math.Round(ToNumber(item["indent"], 0.0)), 0, 6);
                var rawLogic = ReadString(item["logic"]).ToLowerInvariant();

                bool isOr;
                bool isNot;
                if (item.ContainsKey("or") || item.ContainsKey("not"))
                {
                    isOr = ReadTruthy(item["or"]);
                    isNot = ReadTruthy(item["not"]);
                }
                else if (rawLogic is "is" or "and" or "or" or "not")
                {
                    isOr = rawLogic == "or";
                    isNot = rawLogic == "not";
                }
                else
                {
                    isOr = idx > 0 && defaultOr;
                    isNot = false;
                }

                if (string.IsNullOrEmpty(field))
                {
                    if (isOr || isNot)
                    {
                        var groupLogic = isNot ? "not" : (isOr ? "or" : "and");
                        filters.Add(new SupportRuleFilterItem(indent, isOr, isNot, groupLogic, "", "", "", 0.0, false, 0, ""));
                    }
                    continue;
                }

                var op = ReadString(item["op"]).ToLowerInvariant();
                if (string.IsNullOrEmpty(op))
                    op = "gte";
                var logic = isNot ? "not" : (isOr ? "or" : (idx == 0 ? "is" : "and"));
                var valNode = item["value"];

                if (field == "character")
                {
                    var cname = ReadString(valNode).ToLowerInvariant();
                    if (string.IsNullOrEmpty(cname))
                        continue;
                    var vid = Math.Max(0, (int)Math.Round(ToNumber(item["variant_id"], 0.0)));
                    var celem = ReadString(item["element"]).ToLowerInvariant();
                    filters.Add(new SupportRuleFilterItem(indent, isOr, isNot, logic, field, op, cname, 0.0, false, vid, celem));
                }
                else if (field == "ar")
                {
                    var arVal = ReadString(valNode);
                    if (string.IsNullOrEmpty(arVal))
                        continue;
                    filters.Add(new SupportRuleFilterItem(indent, isOr, isNot, logic, field, op, arVal, 0.0, false, 0, ""));
                }
                else if (field is "ar_effect" or "element")
                {
                    var sVal = ReadString(valNode).ToLowerInvariant();
                    if (string.IsNullOrEmpty(sVal))
                        continue;
                    filters.Add(new SupportRuleFilterItem(indent, isOr, isNot, logic, field, op, sVal, 0.0, false, 0, ""));
                }
                else if (field == "is_friend")
                {
                    var bVal = valNode is null || (valNode is JsonValue sv && sv.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(sv.GetValue<string>()))
                        ? true
                        : ReadTruthy(valNode);
                    filters.Add(new SupportRuleFilterItem(indent, isOr, isNot, logic, field, op, "", bVal ? 1.0 : 0.0, bVal, 0, ""));
                }
                else
                {
                    if (valNode is null || (valNode is JsonValue sv && sv.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(sv.GetValue<string>())))
                        continue;
                    var numVal = ToNumber(valNode, 0.0);
                    filters.Add(new SupportRuleFilterItem(indent, isOr, isNot, logic, field, op, "", numVal, false, 0, ""));
                }
            }
        }

        var customFilter = ReadTruthy(rawRule["custom_filter"]);
        var filterExpression = ReadString(rawRule["filter_expression"]);
        if ((customFilter && !string.IsNullOrEmpty(filterExpression)) ||
            filters.Any(f => f.IsOr || f.IsNot))
        {
            matchLogic = "OR";
        }

        // 7. sort
        var rawSort = rawRule["sort"] as JsonObject;
        var rawSortMode = ReadString(rawSort?["mode"]);
        if (string.IsNullOrEmpty(rawSortMode))
            rawSortMode = ReadString(rawSort?["preset"]);
        var sortMode = NormalizeSortMode(rawSortMode);
        var sortExpr = ReadString(rawSort?["expression"]);
        if (string.IsNullOrEmpty(sortExpr))
            sortExpr = ReadString(rawSort?["formula"]);
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        if (rawSort?["weights"] is JsonObject wObj)
        {
            foreach (var (k, v) in wObj)
            {
                var nf = NormalizeFieldName(k);
                if (!string.IsNullOrEmpty(nf))
                    weights[nf] = ToNumber(v, 0.0);
            }
        }
        var descending = rawSort is null || !rawSort.ContainsKey("descending") || ReadTruthy(rawSort["descending"]);

        // 8. fallback
        var fallback = ReadString(rawRule["fallback"]).ToLowerInvariant();
        if (fallback is not ("best_score" or "highest_atk" or "best_partial" or "first" or "fail"))
            fallback = "highest_atk";

        return new NormalizedSupportRule(
            SearchLevel: searchLevel,
            SearchLevelCount: searchLevelCount,
            SearchElements: searchElements,
            MaxPagesPerTab: maxPages,
            FriendMode: friendMode,
            MatchLogic: matchLogic,
            CustomFilter: customFilter,
            FilterExpression: filterExpression,
            Filters: filters,
            Sort: new SupportRuleSortConfig(sortMode, sortExpr, weights, descending),
            Fallback: fallback,
            RawRuleJson: rawRule.DeepClone() as JsonObject);
    }

    public static HashSet<string> ExtractReferencedFields(NormalizedSupportRule? rule)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        if (rule is null)
            return referenced;

        if (string.Equals(rule.FriendMode, "only_friend", StringComparison.Ordinal))
            referenced.Add("is_friend");

        if (rule.CustomFilter && !string.IsNullOrEmpty(rule.FilterExpression))
        {
            var compiled = SupportRuleVm.CompileFilterExpression(rule.FilterExpression);
            if (compiled.IsValid)
            {
                foreach (var v in compiled.UsedVariables)
                    referenced.Add(v);
            }
        }
        else
        {
            foreach (var f in rule.Filters)
            {
                if (!string.IsNullOrEmpty(f.Field))
                    referenced.Add(f.Field);
            }
        }

        var mode = NormalizeSortMode(rule.Sort.Mode);
        switch (mode)
        {
            case "atk": referenced.Add("ATK"); break;
            case "hp": referenced.Add("HP"); break;
            case "level": referenced.Add("Level"); break;
            case "skill": referenced.Add("Skill"); break;
            case "sa_lv": referenced.Add("S.A.Lv"); break;
            case "ar_lv": referenced.Add("AR_Lv"); break;
            case "hp_plus_atk":
                referenced.Add("HP");
                referenced.Add("ATK");
                break;
            case "composite":
                referenced.Add("Level");
                referenced.Add("Skill");
                referenced.Add("S.A.Lv");
                referenced.Add("HP");
                referenced.Add("ATK");
                break;
            case "weighted":
                foreach (var (k, w) in rule.Sort.Weights)
                {
                    if (w != 0.0 && !string.IsNullOrEmpty(k))
                        referenced.Add(k);
                }
                break;
            case "expression":
                if (!string.IsNullOrEmpty(rule.Sort.Expression))
                {
                    var sc = SupportRuleVm.CompileScoreFormula(rule.Sort.Expression);
                    if (sc.IsValid)
                    {
                        foreach (var v in sc.UsedVariables)
                            referenced.Add(v);
                    }
                    else
                    {
                        referenced.Add("ATK");
                    }
                }
                break;
        }

        if (string.Equals(rule.Fallback, "highest_atk", StringComparison.Ordinal))
            referenced.Add("ATK");

        return referenced;
    }

    public static (bool NeedsInfo1, bool NeedsInfo2, bool NeedsSeed) RequiredInfoViews(NormalizedSupportRule rule)
    {
        var referenced = ExtractReferencedFields(rule);
        var needsInfo1 = referenced.Overlaps(Info1OnlyFields);
        var needsInfo2 = referenced.Overlaps(Info2Fields) || !needsInfo1;
        var needsSeed = referenced.Overlaps(SeedFields);
        return (needsInfo1, needsInfo2, needsSeed);
    }

    public static List<SupportTargetCharacter> ExtractTargetCharacters(
        NormalizedSupportRule rule,
        TraverseMetadataCatalog? metadata = null)
        => ExtractCharactersCore(rule, metadata, includeNegated: false);

    public static List<SupportTargetCharacter> ExtractIdentificationCharacters(
        NormalizedSupportRule rule,
        TraverseMetadataCatalog? metadata = null)
        => ExtractCharactersCore(rule, metadata, includeNegated: true);

    private static List<SupportTargetCharacter> ExtractCharactersCore(
        NormalizedSupportRule rule,
        TraverseMetadataCatalog? metadata,
        bool includeNegated)
    {
        var targets = new List<SupportTargetCharacter>();
        var seen = new HashSet<(string Name, int VariantId)>();

        void AppendChar(string name, int variantId = 0, string elem = "")
        {
            var clean = (name ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(clean) || !seen.Add((clean, variantId)))
                return;

            var elems = new List<string>();
            if (!string.IsNullOrWhiteSpace(elem))
                elems.Add(elem.Trim().ToLowerInvariant());
            else if (metadata is not null)
                elems.AddRange(metadata.GetCharacterElements(clean, variantId));

            targets.Add(new SupportTargetCharacter(clean, variantId, elems));
        }

        if (rule.CustomFilter && !string.IsNullOrEmpty(rule.FilterExpression))
        {
            var compiled = SupportRuleVm.CompileFilterExpression(rule.FilterExpression);
            if (compiled.IsValid && compiled.Program is not null)
            {
                var prog = compiled.Program;
                foreach (var (instIndex, isNegated) in CollectCustomCharacterInstructions(prog))
                {
                    if (!includeNegated && isNegated)
                        continue;

                    var inst = prog.Instructions[instIndex];
                    if (inst.Opcode == FilterOpcode.PushStrEq)
                    {
                        AppendChar(prog.StringPool[inst.SubOp]);
                    }
                    else if (inst.Opcode == FilterOpcode.PushStrRegex && metadata is not null)
                    {
                        var rx = prog.RegexPool[inst.SubOp];
                        foreach (var cname in metadata.CharacterEntries.Keys)
                        {
                            if (SafeRegexMatch(rx, cname))
                                AppendChar(cname);
                        }
                    }
                }
            }
            return targets;
        }

        foreach (var f in rule.Filters)
        {
            if (f.Field != "character")
                continue;
            if (!includeNegated && (f.IsNot || f.Logic == "not" || IsNegatedOp(f.Op)))
                continue;
            AppendChar(f.StringValue, f.VariantId, f.Element);
        }

        return targets;
    }

    private static List<(int InstIndex, bool IsNegated)> CollectCustomCharacterInstructions(CompiledFilterExpression prog)
    {
        var stack = new Stack<List<(int InstIndex, bool IsNegated)>>();
        var code = prog.Instructions;

        for (var ip = 0; ip < code.Length; ip++)
        {
            var inst = code[ip];
            switch (inst.Opcode)
            {
                case FilterOpcode.PushStrEq:
                case FilterOpcode.PushStrRegex:
                    if ((StringFieldSlot)inst.Slot == StringFieldSlot.Character)
                        stack.Push([(ip, inst.Negate)]);
                    else
                        stack.Push([]);
                    break;
                case FilterOpcode.PushTrue:
                case FilterOpcode.PushFriendTruthy:
                case FilterOpcode.PushNumCmp:
                    stack.Push([]);
                    break;
                case FilterOpcode.Not:
                    if (stack.Count > 0)
                    {
                        var top = stack.Peek();
                        for (var i = 0; i < top.Count; i++)
                            top[i] = (top[i].InstIndex, !top[i].IsNegated);
                    }
                    break;
                case FilterOpcode.And:
                case FilterOpcode.Or:
                    if (stack.Count >= 2)
                    {
                        var right = stack.Pop();
                        var left = stack.Pop();
                        if (left.Count == 0)
                        {
                            stack.Push(right);
                        }
                        else if (right.Count == 0)
                        {
                            stack.Push(left);
                        }
                        else
                        {
                            left.AddRange(right);
                            stack.Push(left);
                        }
                    }
                    break;
            }
        }

        if (stack.Count == 0)
            return [];

        var result = new List<(int InstIndex, bool IsNegated)>();
        foreach (var item in stack)
            result.AddRange(item);
        result.Sort((a, b) => a.InstIndex.CompareTo(b.InstIndex));
        return result;
    }

    public static HashSet<string> ResolveArFilterNames(
        NormalizedSupportRule rule,
        TraverseMetadataCatalog? metadata = null)
    {
        var arNames = new HashSet<string>(StringComparer.Ordinal);
        var entries = metadata?.ArEntries;

        if (rule.CustomFilter && !string.IsNullOrEmpty(rule.FilterExpression))
        {
            var compiled = SupportRuleVm.CompileFilterExpression(rule.FilterExpression);
            if (compiled.IsValid && compiled.Program is not null)
            {
                var prog = compiled.Program;
                foreach (var inst in prog.Instructions)
                {
                    var slot = (StringFieldSlot)inst.Slot;
                    if (slot == StringFieldSlot.Ar)
                    {
                        if (inst.Opcode == FilterOpcode.PushStrEq)
                        {
                            var val = prog.StringPool[inst.SubOp].Trim();
                            if (!string.IsNullOrEmpty(val))
                            {
                                // Preserve exact casing from catalog when available.
                                var exact = FindCatalogArKey(entries, val) ?? val;
                                arNames.Add(exact);
                            }
                        }
                        else if (inst.Opcode == FilterOpcode.PushStrRegex && entries is not null)
                        {
                            var rx = prog.RegexPool[inst.SubOp];
                            foreach (var arKey in entries.Keys)
                            {
                                if (SafeRegexMatch(rx, arKey))
                                    arNames.Add(arKey);
                            }
                        }
                    }
                    else if (slot == StringFieldSlot.ArEffect && entries is not null)
                    {
                        if (inst.Opcode == FilterOpcode.PushStrEq)
                        {
                            var wanted = prog.StringPool[inst.SubOp].Trim().ToLowerInvariant();
                            foreach (var (arKey, entry) in entries)
                            {
                                if (entry.Effects.Any(e => string.Equals(e, wanted, StringComparison.OrdinalIgnoreCase)))
                                    arNames.Add(arKey);
                            }
                        }
                        else if (inst.Opcode == FilterOpcode.PushStrRegex)
                        {
                            var rx = prog.RegexPool[inst.SubOp];
                            foreach (var (arKey, entry) in entries)
                            {
                                if (entry.Effects.Any(e => SafeRegexMatch(rx, e)))
                                    arNames.Add(arKey);
                            }
                        }
                    }
                }
            }
            return arNames;
        }

        foreach (var f in rule.Filters)
        {
            if (f.Field == "ar" && !string.IsNullOrWhiteSpace(f.StringValue))
            {
                arNames.Add(f.StringValue.Trim());
            }
            else if (f.Field == "ar_effect" && entries is not null)
            {
                var effKey = f.StringValue.Trim().ToLowerInvariant();
                var anyDrop = effKey is "any" or "any_drop" or "drop";
                foreach (var (arKey, entry) in entries)
                {
                    if (entry.Effects.Count == 0)
                        continue;
                    if (anyDrop)
                    {
                        if (entry.Effects.Any(e => ArDropEffectKeys.Contains(e)))
                            arNames.Add(arKey);
                    }
                    else if (entry.Effects.Any(e => string.Equals(e, effKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        arNames.Add(arKey);
                    }
                }
            }
        }

        return arNames;
    }

    public static List<string> PlanSearchTabs(
        NormalizedSupportRule rule,
        TraverseMetadataCatalog? metadata = null,
        string? preferredElement = null)
    {
        var targetElems = new List<string>();
        foreach (var t in ExtractTargetCharacters(rule, metadata))
        {
            foreach (var e in t.Elements)
            {
                var tab = NormalizeTabKey(e);
                if (tab is not null && !targetElems.Contains(tab, StringComparer.Ordinal))
                    targetElems.Add(tab);
            }
        }
        foreach (var f in rule.Filters)
        {
            if (f.Field == "element" && !f.IsNot && f.Logic != "not" && !IsNegatedOp(f.Op))
            {
                var tab = NormalizeTabKey(f.StringValue);
                if (tab is not null && !targetElems.Contains(tab, StringComparer.Ordinal))
                    targetElems.Add(tab);
            }
        }

        var pref = NormalizeTabKey(preferredElement);
        var tabs = new List<string>();

        void AddTab(string? tab)
        {
            var norm = NormalizeTabKey(tab);
            if (norm is not null && !tabs.Contains(norm, StringComparer.Ordinal))
                tabs.Add(norm);
        }

        if (rule.SearchLevelCount.HasValue)
        {
            var count = Math.Clamp(rule.SearchLevelCount.Value, 1, AllSupportTabs.Length);
            for (var i = 0; i < count; i++)
                AddTab(AllSupportTabs[i]);
        }
        else if (rule.SearchLevel == "free")
        {
            AddTab("default");
        }
        else if (rule.SearchLevel == "custom")
        {
            foreach (var e in rule.SearchElements)
                AddTab(e);
            if (tabs.Count == 0)
                AddTab("default");
        }
        else if (rule.SearchLevel == "preferred")
        {
            if (targetElems.Count > 0)
            {
                AddTab("default");
                foreach (var e in targetElems)
                    AddTab(e);
            }
            else
            {
                if (pref is not null)
                    AddTab(pref);
                AddTab("default");
            }
        }
        else if (rule.SearchLevel == "major")
        {
            AddTab("default");
            foreach (var e in targetElems) AddTab(e);
            if (pref is not null) AddTab(pref);
            foreach (var e in MajorSupportTabs) AddTab(e);
        }
        else // "all"
        {
            AddTab("default");
            foreach (var e in targetElems) AddTab(e);
            if (pref is not null) AddTab(pref);
            foreach (var e in AllSupportTabs) AddTab(e);
        }

        return tabs;
    }

    /// <summary>
    /// Extracts a single mandatory element tab constraint from a rule (if unambiguous) so
    /// search tabs can be pruned to ["default", targetElement].
    /// </summary>
    public static string? ExtractRuleTargetElement(
        NormalizedSupportRule rule,
        JsonObject? rawSupport = null,
        TraverseMetadataCatalog? metadata = null)
    {
        var constrained = new List<string>();

        void AddElem(string? raw)
        {
            var tab = NormalizeTabKey(raw);
            if (tab is not null && !constrained.Contains(tab, StringComparer.Ordinal))
                constrained.Add(tab);
        }

        string? CharSingleElement(string name, int variantId = 0)
        {
            if (metadata is null || string.IsNullOrWhiteSpace(name))
                return null;
            var elems = metadata.GetCharacterElements(name, variantId);
            var distinct = new List<string>();
            foreach (var e in elems)
            {
                var tab = NormalizeTabKey(e);
                if (tab is not null && !distinct.Contains(tab, StringComparer.Ordinal))
                    distinct.Add(tab);
            }
            return distinct.Count == 1 ? distinct[0] : null;
        }

        if (rawSupport is not null)
            AddElem(ReadString(rawSupport["element"]));

        if (rule.CustomFilter && !string.IsNullOrEmpty(rule.FilterExpression))
        {
            var compiled = SupportRuleVm.CompileFilterExpression(rule.FilterExpression);
            if (compiled.IsValid && compiled.Program is not null)
            {
                // Only prune when expression contains no OR or NOT operators (pure conjunction).
                var hasOrOrNot = false;
                foreach (var inst in compiled.Program.Instructions)
                {
                    if (inst.Opcode is FilterOpcode.Or or FilterOpcode.Not)
                    {
                        hasOrOrNot = true;
                        break;
                    }
                }
                if (!hasOrOrNot)
                {
                    foreach (var inst in compiled.Program.Instructions)
                    {
                        if (inst.Opcode != FilterOpcode.PushStrEq || inst.Negate)
                            continue;
                        var val = compiled.Program.StringPool[inst.SubOp];
                        if ((StringFieldSlot)inst.Slot == StringFieldSlot.Element)
                            AddElem(val);
                        else if ((StringFieldSlot)inst.Slot == StringFieldSlot.Character)
                            AddElem(CharSingleElement(val));
                    }
                }
            }
        }
        else
        {
            var roots = BuildFilterTree(rule.Filters);
            for (var i = 0; i < roots.Count; i++)
            {
                var item = roots[i].Item;
                var nextIsOr = i + 1 < roots.Count && roots[i + 1].Item.IsOr;
                if (item.IsOr || item.IsNot || nextIsOr)
                    continue;
                if (item.Field == "element" && !IsNegatedOp(item.Op))
                    AddElem(item.StringValue);
                else if (item.Field == "character" && !IsNegatedOp(item.Op))
                {
                    if (!string.IsNullOrEmpty(item.Element))
                        AddElem(item.Element);
                    else
                        AddElem(CharSingleElement(item.StringValue, item.VariantId));
                }
            }
        }

        return constrained.Count == 1 ? constrained[0] : null;
    }

    public static bool EvaluateFilter(
        SupportCandidateCard candidate,
        SupportRuleFilterItem flt,
        TraverseMetadataCatalog? metadata = null)
    {
        var field = flt.Field;
        var negate = IsNegatedOp(flt.Op);
        if (field == "character")
        {
            var cname = (candidate.CharacterName ?? "").Trim().ToLowerInvariant();
            var matched = !string.IsNullOrEmpty(cname) &&
                          string.Equals(cname, flt.StringValue, StringComparison.Ordinal) &&
                          !(flt.VariantId > 0 && candidate.CharacterId > 0 && candidate.CharacterId != flt.VariantId);
            return negate ? !matched : matched;
        }

        if (field == "ar")
        {
            var wantAr = flt.StringValue;
            var matched = (candidate.ArMatched && string.Equals(candidate.ArName, wantAr, StringComparison.Ordinal)) ||
                          candidate.ArMatchedNames.Contains(wantAr, StringComparer.Ordinal) ||
                          string.Equals(candidate.ArName, wantAr, StringComparison.Ordinal);
            return negate ? !matched : matched;
        }

        if (field == "ar_effect")
        {
            var effKey = flt.StringValue.ToLowerInvariant();
            var anyDrop = effKey is "any" or "any_drop" or "drop";
            var arNames = candidate.CollectArNames();
            var matched = false;
            if (metadata is not null && arNames.Count > 0)
            {
                foreach (var arId in arNames)
                {
                    var effects = metadata.GetArEffects(arId);
                    if (effects.Count == 0)
                        continue;
                    if (anyDrop)
                    {
                        if (effects.Any(e => ArDropEffectKeys.Contains(e)))
                        {
                            matched = true;
                            break;
                        }
                    }
                    else if (effects.Any(e => string.Equals(e, effKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        matched = true;
                        break;
                    }
                }
            }
            return negate ? !matched : matched;
        }

        if (field == "element")
        {
            var ce = NormalizeElementValue(candidate.Element);
            var we = NormalizeElementValue(flt.StringValue);
            var matched = string.Equals(ce, we, StringComparison.Ordinal);
            return negate ? !matched : matched;
        }

        if (field == "is_friend")
        {
            var matched = candidate.IsFriend == flt.BoolValue;
            return negate ? !matched : matched;
        }

        if (NumericFields.Contains(field))
        {
            var actual = ReadCandidateNumeric(candidate, field);
            return CompareNumeric(actual, flt.Op, flt.NumericValue);
        }

        return true;
    }

    public static (bool Matched, int PassedCount) EvaluateFilterTree(
        SupportCandidateCard candidate,
        IReadOnlyList<SupportRuleFilterItem> filters,
        TraverseMetadataCatalog? metadata = null)
    {
        if (filters.Count == 0)
            return (true, 0);
        var roots = BuildFilterTree(filters);
        return EvalFilterBlock(roots, candidate, metadata);
    }

    public static double ScoreCandidate(SupportCandidateCard candidate, NormalizedSupportRule rule)
    {
        var atk = candidate.Atk != 0 ? (double)candidate.Atk : candidate.SAtk;
        var hp = candidate.Hp != 0 ? (double)candidate.Hp : candidate.SHp;
        var lv = candidate.Level != 0 ? (double)candidate.Level : candidate.SLevel;
        var skill = candidate.Skill != 0 ? (double)candidate.Skill : candidate.SSkill;
        var sa = (double)candidate.SaLv;
        var arLv = (double)candidate.ArLv;

        double val;
        switch (NormalizeSortMode(rule.Sort.Mode))
        {
            case "atk": val = atk; break;
            case "hp": val = hp; break;
            case "level": val = lv; break;
            case "skill": val = skill; break;
            case "sa_lv": val = sa; break;
            case "ar_lv": val = arLv; break;
            case "hp_plus_atk": val = hp + atk; break;
            case "weighted":
            {
                var w = rule.Sort.Weights;
                double GetW(string k) => w.TryGetValue(k, out var v) ? v : 0.0;
                val = GetW("ATK") * atk
                    + GetW("HP") * hp
                    + GetW("Level") * lv
                    + GetW("Skill") * skill
                    + GetW("S.A.Lv") * sa
                    + GetW("AR_Lv") * arLv
                    + GetW("SLevel") * candidate.SLevel
                    + GetW("SSkill") * candidate.SSkill
                    + GetW("SHP") * candidate.SHp
                    + GetW("SATK") * candidate.SAtk
                    + GetW("is_friend") * (candidate.IsFriend ? 1.0 : 0.0);
                break;
            }
            case "expression":
                if (!string.IsNullOrEmpty(rule.Sort.Expression))
                {
                    var eval = SupportRuleVm.EvaluateScore(rule.Sort.Expression, candidate.ToCardStats());
                    val = eval.Ok ? eval.Score : atk;
                }
                else
                {
                    val = atk;
                }
                break;
            default: // composite
                val = lv * 100.0 + atk + skill * 10.0 + sa * 200.0 + hp * 0.2;
                break;
        }

        return rule.Sort.Descending ? val : -val;
    }

    public static SupportSelectionResult SelectBestByRule(
        IReadOnlyList<SupportCandidateCard> candidates,
        NormalizedSupportRule rule,
        TraverseMetadataCatalog? metadata = null)
    {
        if (candidates.Count == 0)
            return new SupportSelectionResult(null, "无可用助战候选", false, 0.0, 0);

        var useCustom = rule.CustomFilter && !string.IsNullOrEmpty(rule.FilterExpression);
        CompiledFilterExpression? compiledFilter = null;
        var customFilterValid = false;
        if (useCustom)
        {
            var fc = SupportRuleVm.CompileFilterExpression(rule.FilterExpression);
            customFilterValid = fc.IsValid && fc.Program is not null;
            compiledFilter = fc.Program;
        }

        List<FilterTreeNode>? filterRoots = null;
        if (!useCustom && rule.Filters.Count > 0)
            filterRoots = BuildFilterTree(rule.Filters);

        CompiledScoreFormula? compiledScore = null;
        if (rule.Sort.Mode == "expression" && !string.IsNullOrEmpty(rule.Sort.Expression))
        {
            var sc = SupportRuleVm.CompileScoreFormula(rule.Sort.Expression);
            if (sc.IsValid)
                compiledScore = sc.Program;
        }

        var evaluated = new List<(SupportCandidateCard Card, bool Matched, int Passed, double Score, int FriendTie)>(candidates.Count);
        var matchedCount = 0;

        foreach (var cand in candidates)
        {
            var friendOk = !(rule.FriendMode == "only_friend" && !cand.IsFriend);
            bool filtersOk;
            int passedCount;

            if (useCustom)
            {
                if (customFilterValid && compiledFilter is not null)
                    filtersOk = compiledFilter.Evaluate(cand.ToRuleCandidate(metadata));
                else
                    filtersOk = false;
                passedCount = filtersOk ? 1 : 0;
            }
            else if (filterRoots is not null)
            {
                (filtersOk, passedCount) = EvalFilterBlock(filterRoots, cand, metadata);
            }
            else
            {
                filtersOk = true;
                passedCount = 0;
            }

            var matched = friendOk && filtersOk;
            if (matched)
                matchedCount++;

            double score;
            if (compiledScore is not null)
            {
                var eval = compiledScore.Evaluate(cand.ToCardStats());
                var rawScore = eval.Ok ? eval.Score : (cand.Atk != 0 ? cand.Atk : cand.SAtk);
                score = rule.Sort.Descending ? rawScore : -rawScore;
            }
            else
            {
                score = ScoreCandidate(cand, rule);
            }

            var friendTie = rule.FriendMode == "prefer_friend" && cand.IsFriend ? 1 : 0;
            evaluated.Add((cand, matched, passedCount + (friendOk ? 1 : 0), score, friendTie));
        }

        if (matchedCount > 0)
        {
            var best = evaluated[0];
            var found = false;
            foreach (var row in evaluated)
            {
                if (!row.Matched)
                    continue;
                if (!found ||
                    row.Score > best.Score ||
                    (row.Score == best.Score && row.FriendTie > best.FriendTie))
                {
                    best = row;
                    found = true;
                }
            }
            return new SupportSelectionResult(
                best.Card,
                $"命中规则（评分={best.Score:F1}，共 {matchedCount}/{candidates.Count} 个符合）",
                IsFallback: false,
                Score: best.Score,
                MatchedCount: matchedCount);
        }

        if (rule.Fallback == "fail")
        {
            return new SupportSelectionResult(
                null,
                $"未找到符合助战规则的候选（共扫描 {candidates.Count} 个）",
                IsFallback: false,
                Score: 0.0,
                MatchedCount: 0);
        }

        if (rule.Fallback == "first")
        {
            return new SupportSelectionResult(
                candidates[0],
                "无完全匹配，已兜底选取首位助战",
                IsFallback: true,
                Score: evaluated[0].Score,
                MatchedCount: 0);
        }

        if (rule.Fallback == "best_score")
        {
            var best = evaluated[0];
            for (var i = 1; i < evaluated.Count; i++)
            {
                var r = evaluated[i];
                if (r.Score > best.Score || (r.Score == best.Score && r.FriendTie > best.FriendTie))
                    best = r;
            }
            return new SupportSelectionResult(
                best.Card,
                $"无完全匹配，已按排序规则兜底选取最优（评分={best.Score:F1}）",
                IsFallback: true,
                Score: best.Score,
                MatchedCount: 0);
        }

        if (rule.Fallback == "best_partial")
        {
            var best = evaluated[0];
            for (var i = 1; i < evaluated.Count; i++)
            {
                var r = evaluated[i];
                if (r.Passed > best.Passed ||
                    (r.Passed == best.Passed && r.Score > best.Score) ||
                    (r.Passed == best.Passed && r.Score == best.Score && r.FriendTie > best.FriendTie))
                {
                    best = r;
                }
            }
            return new SupportSelectionResult(
                best.Card,
                $"无完全匹配，按最接近条件兜底（满足 {best.Passed} 项，评分={best.Score:F1}）",
                IsFallback: true,
                Score: best.Score,
                MatchedCount: 0);
        }

        // fallback == "highest_atk"
        var bestAtkCard = candidates[0];
        var bestAtk = EffectiveAtk(bestAtkCard);
        var bestLv = EffectiveLevel(bestAtkCard);
        for (var i = 1; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var ca = EffectiveAtk(c);
            var cl = EffectiveLevel(c);
            if (ca > bestAtk || (ca == bestAtk && cl > bestLv))
            {
                bestAtkCard = c;
                bestAtk = ca;
                bestLv = cl;
            }
        }
        return new SupportSelectionResult(
            bestAtkCard,
            "无完全匹配，已兜底选取最高 ATK 助战",
            IsFallback: true,
            Score: bestAtk,
            MatchedCount: 0);
    }

    private static List<FilterTreeNode> BuildFilterTree(IReadOnlyList<SupportRuleFilterItem> filters)
    {
        var roots = new List<FilterTreeNode>();
        var stack = new List<(int Indent, FilterTreeNode Node)>();
        foreach (var item in filters)
        {
            var indent = Math.Max(0, item.Indent);
            var node = new FilterTreeNode(item);
            while (stack.Count > 0 && stack[^1].Indent >= indent)
                stack.RemoveAt(stack.Count - 1);
            if (stack.Count > 0)
                stack[^1].Node.Children.Add(node);
            else
                roots.Add(node);
            stack.Add((indent, node));
        }
        return roots;
    }

    private static (bool Matched, int Passed) EvalFilterNode(
        FilterTreeNode node,
        SupportCandidateCard candidate,
        TraverseMetadataCatalog? metadata)
    {
        var item = node.Item;
        var children = node.Children;
        var hasCond = !string.IsNullOrEmpty(item.Field);

        if (hasCond)
        {
            var rawOk = EvaluateFilter(candidate, item, metadata);
            var selfVal = item.IsNot ? !rawOk : rawOk;
            var passed = selfVal ? 1 : 0;
            if (children.Count == 0)
                return (selfVal, passed);
            if (children[0].Item.IsOr)
            {
                var combined = selfVal;
                foreach (var ch in children)
                {
                    var (cv, cp) = EvalFilterNode(ch, candidate, metadata);
                    passed += cp;
                    combined = ch.Item.IsOr ? (combined || cv) : (combined && cv);
                }
                return (combined, passed);
            }
            var (childOk, childPassed) = EvalFilterBlock(children, candidate, metadata);
            return (selfVal && childOk, passed + childPassed);
        }

        if (children.Count == 0)
            return (true, 0);
        var (grpOk, grpPassed) = EvalFilterBlock(children, candidate, metadata);
        return (item.IsNot ? !grpOk : grpOk, grpPassed);
    }

    private static (bool Matched, int Passed) EvalFilterBlock(
        List<FilterTreeNode> nodes,
        SupportCandidateCard candidate,
        TraverseMetadataCatalog? metadata)
    {
        bool? acc = null;
        var totalPassed = 0;
        foreach (var node in nodes)
        {
            var (val, passed) = EvalFilterNode(node, candidate, metadata);
            totalPassed += passed;
            if (!acc.HasValue)
                acc = val;
            else if (node.Item.IsOr)
                acc = acc.Value || val;
            else
                acc = acc.Value && val;
        }
        return (acc ?? true, totalPassed);
    }

    private static double ReadCandidateNumeric(SupportCandidateCard c, string field) => field switch
    {
        "ATK" => c.Atk != 0 ? c.Atk : c.SAtk,
        "HP" => c.Hp != 0 ? c.Hp : c.SHp,
        "Level" => c.Level != 0 ? c.Level : c.SLevel,
        "Skill" => c.Skill != 0 ? c.Skill : c.SSkill,
        "S.A.Lv" => c.SaLv,
        "AR_Lv" => c.ArLv,
        "SLevel" => c.SLevel,
        "SSkill" => c.SSkill,
        "SHP" => c.SHp,
        "SATK" => c.SAtk,
        _ => 0.0
    };

    private static bool CompareNumeric(double actual, string op, double target) => op switch
    {
        "gte" or ">=" => actual >= target,
        "gt" or ">" => actual > target,
        "lte" or "<=" => actual <= target,
        "lt" or "<" => actual < target,
        "eq" or "==" or "=" => Math.Abs(actual - target) < 1e-9,
        "ne" or "!=" => Math.Abs(actual - target) >= 1e-9,
        _ => actual >= target
    };

    private static double EffectiveAtk(SupportCandidateCard c) => c.Atk != 0 ? c.Atk : c.SAtk;
    private static double EffectiveLevel(SupportCandidateCard c) => c.Level != 0 ? c.Level : c.SLevel;

    private static string NormalizeElementValue(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        return s == "god" ? "default" : s;
    }

    private static string? NormalizeTabKey(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(s))
            return null;
        if (s is "god" or "free")
            s = "default";
        return AllSupportTabSet.Contains(s) ? s : null;
    }

    private static string? FindCatalogArKey(IReadOnlyDictionary<string, TraverseArEntry>? entries, string key)
    {
        if (entries is null)
            return null;
        if (entries.ContainsKey(key))
            return key;
        foreach (var k in entries.Keys)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                return k;
        }
        return null;
    }

    private static bool SafeRegexMatch(Regex rx, string text)
    {
        try
        {
            return rx.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string ReadString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
            ? jv.GetValue<string>().Trim()
            : "";

    private static bool ReadTruthy(JsonNode? node)
    {
        if (node is not JsonValue jv)
            return false;
        return jv.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.Number => jv.TryGetValue<double>(out var d) && d != 0.0,
            JsonValueKind.String => jv.GetValue<string>().Trim().ToLowerInvariant() is "1" or "true" or "yes",
            _ => false
        };
    }
}
