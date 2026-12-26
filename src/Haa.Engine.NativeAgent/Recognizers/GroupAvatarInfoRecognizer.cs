using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Recognizers;

/// <summary>
/// NativeAOT-safe in-process custom recognizer mirroring @AgentServer.custom_recognition("GroupAvatarInfo")
/// in src/agent/custom/reco/recutils.py: groups avatar slots on support screens, invokes AvatarIdentifierV2
/// fast path with TraverseMatch template fallback, extracts Template A/B OCR stats and AR match status,
/// and outputs the exact nested detail JSON expected by pipelines.
/// </summary>
public sealed class GroupAvatarInfoRecognizer : IMaaCustomRecognizer, IMaaCustomHandlerDependencyProvider
{
    public const string HandlerName = "GroupAvatarInfo";
    public string Name => HandlerName;

    public static readonly MaaHandlerDependencyMetadata HandlerDependencies = new(
        DirectRecognitionHandlers: [TraverseMatchRecognizer.HandlerName]);

    public MaaHandlerDependencyMetadata Dependencies => HandlerDependencies;

    public static readonly MaaRect CardRoiOffset = new(456, 21, 965, 155);

    private const string DefaultCharName = "kyouma";
    private const int DefaultCharId = 2;

    private readonly Lazy<AvatarIndexV2?> _avatarIndex;

    public GroupAvatarInfoRecognizer(
        string workspaceRoot,
        Func<AvatarIndexV2?>? avatarIndexProvider = null)
    {
        var root = workspaceRoot ?? "";
        _avatarIndex = avatarIndexProvider is not null
            ? new Lazy<AvatarIndexV2?>(avatarIndexProvider)
            : new Lazy<AvatarIndexV2?>(() =>
            {
                var path = AvatarIndexV2.ResolveIndexPath(root);
                return path is not null ? AvatarIndexV2.TryLoad(path, out _) : null;
            });
    }

    public MaaRecognitionResult Analyze(IMaaActionContext context, MaaRecognitionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        var parsed = ParseParamObject(param.CustomRecognitionParam, out var parseFailed);
        if (parseFailed)
        {
            parsed = BuildDefaultParamA();
        }

        if (parsed is null || (!HasTruthyValue(parsed["name"]) && !HasTruthyValue(parsed["AR"])))
            return NoMatch();

        var templateType = DetermineTemplateType(parsed);

        var charName = ReadNonEmptyString(parsed["name"]);
        var charIdKey = ReadIdKey(parsed["id"], out var charIdInt);
        var charElement = ReadNonEmptyString(parsed["element"])?.ToLowerInvariant();

        // 1. Locate matching avatar slot(s): prefer AvatarIdentifierV2 fast path when explicit slot_boxes
        //    are supplied and v2 index is loaded; otherwise fall back cleanly to TraverseMatch.
        var (avatarBox, detailDict, isMulti) = LocateAvatars(
            context, param.Frame, parsed, charName, charIdInt, charElement);

        if (!avatarBox.HasValue)
            return NoMatch();

        var (outerNameKey, outerIdKey) = ResolveOuterKeys(
            parsed, detailDict, isMulti, charName, charIdKey, charElement);

        // 2. Multi-result mode (box == [0, 0, 1, 1])
        if (isMulti)
        {
            var multiOutput = new JsonObject();
            foreach (var (resKey, resNode) in detailDict)
            {
                if (!resKey.StartsWith("res_", StringComparison.Ordinal) || resNode is not JsonObject resVal)
                    continue;

                var resBox = ParseBoxArray(resVal["box"] as JsonArray) ?? new MaaRect(0, 0, 1, 1);
                var cardRoi = ComputeCardRoi(resBox);
                var entry = CreateEntry(parsed, templateType, resBox, ReadNullableString(resVal["path"]), includeSkin: true, skin: ReadNullableString(resVal["skin"]));

                FillOcr(context, param.Frame, entry, cardRoi, templateType);
                FillAr(context, param.Frame, parsed, entry, resBox, cardRoi);
                multiOutput[resKey] = entry;
            }

            var wrapped = new JsonObject
            {
                [outerNameKey] = new JsonObject
                {
                    [outerIdKey] = multiOutput
                }
            };
            return new MaaRecognitionResult(true, new MaaRect(0, 0, 1, 1), wrapped.ToJsonString());
        }

        // 3. Single-result mode
        var singleBox = avatarBox.Value;
        var singleCardRoi = ComputeCardRoi(singleBox);
        var singleEntry = CreateEntry(
            parsed,
            templateType,
            singleBox,
            ReadNullableString(detailDict["path"]),
            includeSkin: false,
            skin: null);

        FillOcr(context, param.Frame, singleEntry, singleCardRoi, templateType);
        FillAr(context, param.Frame, parsed, singleEntry, singleBox, singleCardRoi);

        var singleOutput = new JsonObject
        {
            [outerNameKey] = new JsonObject
            {
                [outerIdKey] = new JsonObject
                {
                    ["res_0"] = singleEntry
                }
            }
        };
        return new MaaRecognitionResult(true, singleCardRoi, singleOutput.ToJsonString());
    }

    private (MaaRect? Box, JsonObject Detail, bool IsMulti) LocateAvatars(
        IMaaActionContext context,
        MaaBgrFrame frame,
        JsonObject parsed,
        string? charName,
        int? charIdInt,
        string? charElement)
    {
        // Fast path: when charName and slot_boxes are supplied and AvatarIndexV2 is loaded, run pure C# SIMD v2
        // identification directly (zero UtilsFeatureMatch calls), falling back to TraverseMatch if no slot matches.
        if (!string.IsNullOrEmpty(charName) && parsed["slot_boxes"] is JsonArray slotBoxesArr && slotBoxesArr.Count > 0)
        {
            var idx = _avatarIndex.Value;
            if (idx is not null && idx.CharCount > 0)
            {
                var v2Matches = new List<(MaaRect Box, AvatarIdentifyResult Hit)>();
                foreach (var boxNode in slotBoxesArr)
                {
                    var slotBox = ParseBoxArray(boxNode as JsonArray);
                    if (!slotBox.HasValue)
                        continue;

                    var hit = AvatarIdentifierV2.IdentifyAvatarRegion(frame, slotBox.Value, idx, charElement ?? "");
                    if (!hit.Matched || !MatchesTargetCharacter(hit, charName, charIdInt, charElement))
                        continue;

                    v2Matches.Add((slotBox.Value, hit));
                }

                if (v2Matches.Count == 1)
                {
                    var (box, hit) = v2Matches[0];
                    var det = new JsonObject
                    {
                        ["skin"] = hit.Skin ?? "default",
                        ["path"] = hit.Template,
                        ["name"] = charName,
                        ["id"] = charIdInt.HasValue && charIdInt.Value > 0 ? charIdInt.Value.ToString("D2") : null,
                        ["iffriend"] = false
                    };
                    return (box, det, false);
                }

                if (v2Matches.Count > 1)
                {
                    var multi = new JsonObject();
                    for (var i = 0; i < v2Matches.Count; i++)
                    {
                        var (box, hit) = v2Matches[i];
                        multi[$"res_{i}"] = new JsonObject
                        {
                            ["skin"] = hit.Skin ?? "default",
                            ["path"] = hit.Template,
                            ["box"] = new JsonArray(box.X, box.Y, box.Width, box.Height),
                            ["name"] = charName,
                            ["id"] = charIdInt.HasValue && charIdInt.Value > 0 ? charIdInt.Value.ToString("D2") : null,
                            ["iffriend"] = false
                        };
                    }
                    return (new MaaRect(0, 0, 1, 1), multi, true);
                }
            }
        }

        // Template fallback: invoke TraverseMatch through MaaContext forwarding only present query fields
        var traverseParam = new JsonObject();
        if (!string.IsNullOrEmpty(charName))
            traverseParam["name"] = charName;
        if (parsed["id"] is JsonNode idNode && !(idNode is JsonValue idVal && idVal.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(idVal.GetValue<string>())))
            traverseParam["id"] = idNode.DeepClone();
        if (parsed["element"] is JsonNode elemNode)
            traverseParam["element"] = elemNode.DeepClone();
        if (parsed["roi"] is JsonNode roiNode)
            traverseParam["roi"] = roiNode.DeepClone();
        if (parsed["AR"] is JsonNode arNode)
            traverseParam["AR"] = arNode.DeepClone();

        var traverseOverride = new JsonObject
        {
            ["TraverseMatch"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["type"] = "Custom",
                    ["param"] = new JsonObject
                    {
                        ["custom_recognition"] = TraverseMatchRecognizer.HandlerName,
                        ["custom_recognition_param"] = traverseParam
                    }
                }
            }
        };

        var avatar = context.RunRecognition("TraverseMatch", frame, traverseOverride.ToJsonString());
        if (avatar is null || !avatar.Hit || !avatar.Box.HasValue)
            return (null, new JsonObject(), false);

        var avatarBox = avatar.Box.Value;
        var detailDict = ExtractCustomDetailObject(avatar.RawDetailJson);
        var isMulti = avatarBox.X == 0 && avatarBox.Y == 0 && avatarBox.Width == 1 && avatarBox.Height == 1;
        return (avatarBox, detailDict, isMulti);
    }

    private static bool MatchesTargetCharacter(
        AvatarIdentifyResult hit,
        string targetName,
        int? targetId,
        string? targetElement)
    {
        if (!string.Equals(hit.CharacterName, targetName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (targetId.HasValue && targetId.Value > 0)
            return hit.CharacterId == targetId.Value;
        if (!string.IsNullOrEmpty(targetElement))
            return string.Equals(hit.Element, targetElement, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private void FillOcr(
        IMaaActionContext context,
        MaaBgrFrame frame,
        JsonObject entry,
        MaaRect cardRoi,
        string templateType)
    {
        if (templateType == "A")
        {
            var overrideJson = BuildUtilsOcrOverride(cardRoi, "\\d+");
            var res = context.RunRecognition("UtilsOCR", frame, overrideJson);
            if (res is null)
                return;

            var texts = res.AllResults;
            var nums = res.FilteredResults;

            foreach (var text in texts)
            {
                var rawText = text.Text ?? "";
                var lowTxt = rawText.ToLowerInvariant();

                if (lowTxt.Contains("level", StringComparison.Ordinal) ||
                    FuzzyMatch(rawText, "Level", 0.8))
                {
                    foreach (var num in nums)
                    {
                        if (IsAdjacentStatNumber(text.Box, num.Box))
                        {
                            var parts = (num.Text ?? "").Split('/');
                            if (parts.Length > 0 && TryParseInt(parts[0], out var lv))
                                entry["Level"] = lv;
                            break;
                        }
                    }
                    continue;
                }

                if (lowTxt.Contains("skil", StringComparison.Ordinal) ||
                    lowTxt.Contains(".a.lv", StringComparison.Ordinal) ||
                    lowTxt.Contains("s.a", StringComparison.Ordinal) ||
                    FuzzyMatch(rawText, "Skill/S.A.Lv", 0.8) ||
                    FuzzyMatch(rawText, "SkilI/S.A.Lv", 0.8))
                {
                    foreach (var num in nums)
                    {
                        if (IsAdjacentStatNumber(text.Box, num.Box))
                        {
                            var parts = (num.Text ?? "").Split('/');
                            if (parts.Length >= 2 &&
                                TryParseInt(parts[0], out var sk) &&
                                TryParseInt(parts[1], out var sa))
                            {
                                entry["Skill"] = sk;
                                entry["S.A.Lv"] = sa;
                            }
                            break;
                        }
                    }
                    continue;
                }

                if (lowTxt.Contains("hp", StringComparison.Ordinal) ||
                    FuzzyMatch(rawText, "HP", 0.8))
                {
                    foreach (var num in nums)
                    {
                        if (IsAdjacentStatNumber(text.Box, num.Box))
                        {
                            if (TryParseInt(num.Text, out var hp))
                                entry["HP"] = hp;
                            break;
                        }
                    }
                    continue;
                }

                if (lowTxt.Contains("atk", StringComparison.Ordinal) ||
                    FuzzyMatch(rawText, "ATK", 0.8))
                {
                    foreach (var num in nums)
                    {
                        if (IsAdjacentStatNumber(text.Box, num.Box))
                        {
                            if (TryParseInt(num.Text, out var atk))
                                entry["ATK"] = atk;
                            break;
                        }
                    }
                }
            }
        }
        else if (templateType == "B")
        {
            var seedRoi = new MaaRect(
                cardRoi.X + 895,
                cardRoi.Y + 15,
                cardRoi.Width - 895,
                cardRoi.Height - 15);

            var overrideJson = BuildUtilsOcrOverride(seedRoi, "\\d+");
            var res = context.RunRecognition("UtilsOCR", frame, overrideJson);
            if (res is null || res.FilteredResults.Count == 0)
                return;

            var sorted = res.FilteredResults.OrderBy(x => x.Box.Y).ToList();
            if (sorted.Count >= 1 && TryParseInt(sorted[0].Text, out var sLevel))
                entry["SLevel"] = sLevel;
            if (sorted.Count >= 2 && TryParseInt(sorted[1].Text, out var sSkill))
                entry["SSkill"] = sSkill;
            if (sorted.Count >= 3 && TryParseInt(sorted[2].Text, out var sHp))
                entry["SHP"] = sHp;
            if (sorted.Count >= 4 && TryParseInt(sorted[3].Text, out var sAtk))
                entry["SATK"] = sAtk;
        }
    }

    private void FillAr(
        IMaaActionContext context,
        MaaBgrFrame frame,
        JsonObject parsed,
        JsonObject entry,
        MaaRect characterBox,
        MaaRect cardRoi)
    {
        var arRaw = parsed["AR"];
        if (!HasTruthyValue(arRaw))
            return;

        string? arName;
        if (arRaw is JsonObject arObj)
            arName = ReadNullableString(arObj["name"]);
        else
            arName = ReadNullableString(arRaw);

        var targetRoi = characterBox.Width > 1
            ? new MaaRect(characterBox.X + 116, characterBox.Y - 6, 128, 124)
            : cardRoi;

        var rx = Math.Max(0, targetRoi.X);
        var ry = Math.Max(0, targetRoi.Y);
        var rw = Math.Max(1, Math.Min(1280 - rx, targetRoi.Width));
        var rh = Math.Max(1, Math.Min(720 - ry, targetRoi.Height));
        var clampedRoi = new MaaRect(rx, ry, rw, rh);

        // Try AvatarIdentifierV2 AR fast path first when index is loaded and slot_boxes/real frame contains AR
        var matched = false;
        var idx = _avatarIndex.Value;
        if (idx is not null && idx.ArCount > 0 && !string.IsNullOrEmpty(arName) &&
            frame.Width >= clampedRoi.X + clampedRoi.Width &&
            frame.Height >= clampedRoi.Y + clampedRoi.Height &&
            clampedRoi.Width >= 16 && clampedRoi.Height >= 16)
        {
            var arHit = AvatarIdentifierV2.IdentifyArRegion(frame, clampedRoi, idx);
            if (arHit.Matched && string.Equals(arHit.ArKey, arName, StringComparison.OrdinalIgnoreCase))
                matched = true;
        }

        if (!matched)
        {
            var arParam = new JsonObject
            {
                ["AR"] = new JsonObject { ["name"] = arName },
                ["roi"] = new JsonArray(rx, ry, rw, rh)
            };
            var arOverride = new JsonObject
            {
                ["TraverseMatch"] = new JsonObject
                {
                    ["recognition"] = new JsonObject
                    {
                        ["type"] = "Custom",
                        ["param"] = new JsonObject
                        {
                            ["custom_recognition"] = TraverseMatchRecognizer.HandlerName,
                            ["custom_recognition_param"] = arParam
                        }
                    }
                }
            };

            var arResult = context.RunRecognition("TraverseMatch", frame, arOverride.ToJsonString());
            matched = arResult is not null && arResult.Hit && arResult.Box.HasValue;
        }

        entry["AR"] = new JsonObject
        {
            ["name"] = arName,
            ["matched"] = matched
        };
    }

    private static JsonObject CreateEntry(
        JsonObject parsed,
        string templateType,
        MaaRect box,
        string? path,
        bool includeSkin,
        string? skin)
    {
        var isA = templateType == "A";
        var isB = templateType == "B";

        var entry = new JsonObject
        {
            ["Level"] = ReadOptionalNodeOrIntDefault(parsed["Level"], isA ? 70 : null),
            ["SLevel"] = ReadOptionalNodeOrIntDefault(parsed["SLevel"], isB ? 0 : null),
            ["Skill"] = ReadOptionalNodeOrIntDefault(parsed["Skill"], isA ? 100 : null),
            ["SSkill"] = ReadOptionalNodeOrIntDefault(parsed["SSkill"], isB ? 0 : null),
            ["S.A.Lv"] = ReadOptionalNodeOrIntDefault(parsed["S.A.Lv"], 1),
            ["ATK"] = ReadOptionalNodeOrIntDefault(parsed["ATK"], isA ? 0 : null),
            ["SATK"] = ReadOptionalNodeOrIntDefault(parsed["SATK"], isB ? 0 : null),
            ["HP"] = ReadOptionalNodeOrIntDefault(parsed["HP"], isA ? 0 : null),
            ["SHP"] = ReadOptionalNodeOrIntDefault(parsed["SHP"], isB ? 0 : null),
            ["AR"] = new JsonObject
            {
                ["name"] = parsed["AR"]?.DeepClone(),
                ["matched"] = true
            },
            ["iffriend"] = true,
            ["path"] = path
        };

        if (includeSkin)
            entry["skin"] = skin;

        entry["box"] = new JsonArray(box.X, box.Y, box.Width, box.Height);
        return entry;
    }

    public static MaaRect ComputeCardRoi(MaaRect avatarBox)
        => new(
            avatarBox.X - CardRoiOffset.X,
            avatarBox.Y - CardRoiOffset.Y,
            CardRoiOffset.Width,
            CardRoiOffset.Height);

    private static bool IsAdjacentStatNumber(MaaRect labelBox, MaaRect numBox)
    {
        var dx = numBox.X - labelBox.X;
        var dy = numBox.Y - labelBox.Y;
        return dx >= 65 && dx < 165 && dy >= -12 && dy < 12;
    }

    /// <summary>
    /// Ratcliff/Obershelp similarity ratio matching Python difflib.SequenceMatcher(None, a, b).ratio().
    /// </summary>
    public static double SequenceMatcherRatio(string a, string b)
    {
        a ??= "";
        b ??= "";
        var total = a.Length + b.Length;
        if (total == 0)
            return 1.0;

        var matched = CountMatchingChars(a.AsSpan(), b.AsSpan());
        return 2.0 * matched / total;
    }

    public static bool FuzzyMatch(string text, string keyword, double threshold = 0.8)
        => SequenceMatcherRatio(text, keyword) >= threshold;

    private static int CountMatchingChars(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.IsEmpty || b.IsEmpty)
            return 0;

        var bestI = 0;
        var bestJ = 0;
        var bestLen = 0;

        for (var i = 0; i < a.Length; i++)
        {
            for (var j = 0; j < b.Length; j++)
            {
                var k = 0;
                while (i + k < a.Length && j + k < b.Length && a[i + k] == b[j + k])
                    k++;
                if (k > bestLen)
                {
                    bestLen = k;
                    bestI = i;
                    bestJ = j;
                }
            }
        }

        if (bestLen == 0)
            return 0;

        return bestLen
               + CountMatchingChars(a[..bestI], b[..bestJ])
               + CountMatchingChars(a[(bestI + bestLen)..], b[(bestJ + bestLen)..]);
    }

    private static string DetermineTemplateType(JsonObject parsed)
    {
        if (HasTruthyValue(parsed["Level"]) ||
            HasTruthyValue(parsed["ATK"]) ||
            HasTruthyValue(parsed["HP"]) ||
            HasTruthyValue(parsed["Skill"]))
        {
            return "A";
        }
        if (HasTruthyValue(parsed["SLevel"]) ||
            HasTruthyValue(parsed["SATK"]) ||
            HasTruthyValue(parsed["SHP"]) ||
            HasTruthyValue(parsed["SSkill"]))
        {
            return "B";
        }
        return "A";
    }

    private static JsonObject BuildDefaultParamA() => new()
    {
        ["name"] = DefaultCharName,
        ["id"] = DefaultCharId,
        ["Level"] = 70,
        ["S.A.Lv"] = 1,
        ["Skill"] = 100,
        ["ATK"] = 0,
        ["HP"] = 0,
        ["AR"] = null,
        ["iffriend"] = true
    };

    private static JsonObject? ParseParamObject(string? raw, out bool parseFailed)
    {
        parseFailed = false;
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            var node = JsonNode.Parse(raw);
            if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
            {
                try
                {
                    node = JsonNode.Parse(jv.GetValue<string>());
                }
                catch
                {
                    parseFailed = true;
                    return null;
                }
            }

            if (node is null)
                return null;
            if (node is JsonObject obj)
                return obj;

            parseFailed = true;
            return null;
        }
        catch
        {
            parseFailed = true;
            return null;
        }
    }

    private static JsonObject ExtractCustomDetailObject(string? rawDetailJson)
    {
        if (string.IsNullOrWhiteSpace(rawDetailJson))
            return new JsonObject();

        try
        {
            if (JsonNode.Parse(rawDetailJson) is not JsonObject root)
                return new JsonObject();

            if (root["best"] is JsonObject bestObj && bestObj["detail"] is JsonNode bestDetail)
            {
                if (bestDetail is JsonObject detObj)
                    return detObj;
                if (bestDetail is JsonValue dv && dv.GetValueKind() == JsonValueKind.String)
                {
                    if (JsonNode.Parse(dv.GetValue<string>()) is JsonObject parsedStr)
                        return parsedStr;
                }
            }

            if (root["detail"] is JsonObject topDetail)
                return topDetail;

            return root;
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static string BuildUtilsOcrOverride(MaaRect roi, string expected)
    {
        var root = new JsonObject
        {
            ["UtilsOCR"] = new JsonObject
            {
                ["recognition"] = new JsonObject
                {
                    ["param"] = new JsonObject
                    {
                        ["roi"] = new JsonArray(roi.X, roi.Y, roi.Width, roi.Height),
                        ["expected"] = expected
                    }
                }
            }
        };
        return root.ToJsonString();
    }

    private static JsonNode? ReadOptionalNodeOrIntDefault(JsonNode? node, int? defaultValue)
    {
        if (node is not null)
            return node.DeepClone();
        return defaultValue.HasValue ? JsonValue.Create(defaultValue.Value) : null;
    }

    private static bool HasTruthyValue(JsonNode? node)
    {
        if (node is null)
            return false;
        if (node is JsonValue jv)
        {
            return jv.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => false,
                JsonValueKind.String => !string.IsNullOrEmpty(jv.GetValue<string>()),
                JsonValueKind.Number => jv.TryGetValue<double>(out var d) && d != 0.0,
                _ => true
            };
        }
        if (node is JsonObject obj)
            return obj.Count > 0;
        if (node is JsonArray arr)
            return arr.Count > 0;
        return false;
    }

    private static (string NameKey, string IdKey) ResolveOuterKeys(
        JsonObject parsed,
        JsonObject detailDict,
        bool isMulti,
        string? charName,
        string? charIdKey,
        string? charElement)
    {
        JsonObject? firstEntry = null;
        if (isMulti)
        {
            foreach (var (resKey, resNode) in detailDict)
            {
                if (resKey.StartsWith("res_", StringComparison.Ordinal) && resNode is JsonObject resObj)
                {
                    firstEntry = resObj;
                    break;
                }
            }
        }

        var detailName = ReadNonEmptyString(detailDict["name"])
            ?? (firstEntry is not null ? ReadNonEmptyString(firstEntry["name"]) : null);
        var arName = parsed["AR"] is JsonObject arObj
            ? ReadNonEmptyString(arObj["name"])
            : ReadNonEmptyString(parsed["AR"]);
        var nameKey = !string.IsNullOrEmpty(charName)
            ? charName
            : detailName ?? arName ?? "unknown";

        var detailId = ReadIdKey(detailDict["id"], out _)
            ?? (firstEntry is not null ? ReadIdKey(firstEntry["id"], out _) : null);
        var idKey = !string.IsNullOrEmpty(charIdKey)
            ? charIdKey
            : detailId ?? (!string.IsNullOrEmpty(charElement) ? charElement : "0");

        return (nameKey, idKey);
    }

    private static string? ReadIdKey(JsonNode? node, out int? idInt)
    {
        idInt = null;
        if (node is null)
            return null;

        if (node is JsonValue jv)
        {
            if (jv.GetValueKind() == JsonValueKind.Number && jv.TryGetValue<int>(out var iv))
            {
                idInt = iv;
                return iv.ToString();
            }
            if (jv.GetValueKind() == JsonValueKind.String)
            {
                var s = jv.GetValue<string>();
                if (string.IsNullOrWhiteSpace(s))
                    return null;
                if (int.TryParse(s.Trim(), out var parsed))
                    idInt = parsed;
                return s;
            }
        }
        return null;
    }

    private static string? ReadNonEmptyString(JsonNode? node)
    {
        var s = ReadNullableString(node);
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static string? ReadNullableString(JsonNode? node)
        => node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>() : null;

    private static bool TryParseInt(string? text, out int value)
        => int.TryParse((text ?? "").Trim(), out value);

    private static MaaRect? ParseBoxArray(JsonArray? arr)
    {
        if (arr is null || arr.Count < 4)
            return null;
        return new MaaRect(ReadInt(arr[0]), ReadInt(arr[1]), ReadInt(arr[2]), ReadInt(arr[3]));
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

    private static MaaRecognitionResult NoMatch() => new(false, default, "");
}
