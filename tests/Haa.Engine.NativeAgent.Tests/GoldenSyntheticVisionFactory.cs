using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Tests;

/// <summary>
/// Pure in-memory, deterministic synthetic AvatarIndexV2 and 720p BGR frame factory
/// for Wave 2B and Wave 3 golden replay tests. Zero external files or GPU dependencies.
/// </summary>
internal static class GoldenSyntheticVisionFactory
{
    public const string DefaultV2Preset = "synthetic_v2_default";
    public const string SupportArV2Preset = "synthetic_v2_support_ar";

    public const string FrameKyoumaSlot0 = "v2_kyouma_slot0_720p";
    public const string FrameShivaSlot0 = "v2_shiva_slot0_720p";
    public const string FrameGroupKyoumaArAlpha = "v2_group_kyouma_ar_alpha_720p";
    public const string FrameGroupMobFireWater = "v2_group_mob_fire_water_720p";
    public const string FrameSupportKyoumaCoinAr = "v2_support_kyouma_coin_ar_720p";
    public const string FrameSupportKyoumaWrongAr = "v2_support_kyouma_wrong_ar_720p";

    private sealed record DefaultV2Bundle(
        AvatarIndexV2 Index,
        MaaBgrFrame KyoumaPatch,
        MaaBgrFrame ShivaPatch,
        MaaBgrFrame MobFirePatch,
        MaaBgrFrame MobWaterPatch,
        MaaBgrFrame ArAlphaPatch,
        MaaBgrFrame ArBetaPatch);

    private sealed record SupportArBundle(
        AvatarIndexV2 Index,
        MaaBgrFrame KyoumaPatch,
        MaaBgrFrame ShivaPatch,
        MaaBgrFrame ArCoinMasterPatch,
        MaaBgrFrame ArWrongCardPatch);

    private static readonly Lazy<DefaultV2Bundle> LazyDefaultBundle = new(BuildDefaultBundle);
    private static readonly Lazy<SupportArBundle> LazySupportArBundle = new(BuildSupportArBundle);

    /// <summary>
    /// Resolves a named synthetic AvatarIndexV2 preset, or returns null when omitted for backward compatibility.
    /// </summary>
    public static AvatarIndexV2? ResolveAvatarIndex(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset))
            return null;

        return preset.Trim() switch
        {
            DefaultV2Preset => LazyDefaultBundle.Value.Index,
            SupportArV2Preset => LazySupportArBundle.Value.Index,
            _ => throw new ArgumentException($"Unknown avatar_index_preset '{preset}'.", nameof(preset))
        };
    }

    /// <summary>
    /// Resolves synthetic 720p BGR frame presets first, falling back to ScriptedWave2ActionContext.CreateFrame
    /// for existing Wave 2/3 frame presets without modifying Wave2ActionTests.cs.
    /// </summary>
    public static MaaBgrFrame CreateFrame(string preset)
    {
        return preset switch
        {
            FrameKyoumaSlot0 => CreateSinglePortraitFrame(LazyDefaultBundle.Value.KyoumaPatch, 490, 120),
            FrameShivaSlot0 => CreateSinglePortraitFrame(LazyDefaultBundle.Value.ShivaPatch, 490, 120),
            FrameGroupKyoumaArAlpha => CreateGroupAvatarFrame(
                LazyDefaultBundle.Value.KyoumaPatch,
                LazyDefaultBundle.Value.ShivaPatch,
                LazyDefaultBundle.Value.ArAlphaPatch),
            FrameGroupMobFireWater => CreateGroupAvatarFrame(
                LazyDefaultBundle.Value.MobFirePatch,
                LazyDefaultBundle.Value.MobWaterPatch,
                LazyDefaultBundle.Value.ArBetaPatch),
            FrameSupportKyoumaCoinAr => CreateSupportListFrame(
                slot0Char: LazySupportArBundle.Value.KyoumaPatch,
                slot0Ar: LazySupportArBundle.Value.ArCoinMasterPatch,
                slot1Char: LazySupportArBundle.Value.ShivaPatch,
                slot1Ar: LazySupportArBundle.Value.ArWrongCardPatch),
            FrameSupportKyoumaWrongAr => CreateSupportListFrame(
                slot0Char: LazySupportArBundle.Value.KyoumaPatch,
                slot0Ar: LazySupportArBundle.Value.ArWrongCardPatch,
                slot1Char: LazySupportArBundle.Value.ShivaPatch,
                slot1Ar: LazySupportArBundle.Value.ArWrongCardPatch),
            _ => ScriptedWave2ActionContext.CreateFrame(preset)
        };
    }

    /// <summary>
    /// Builds a deterministic AR-only AvatarIndexV2 and per-AR 96x96 patches for end-to-end JSONL replay.
    /// </summary>
    public static (AvatarIndexV2 Index, IReadOnlyDictionary<string, MaaBgrFrame> ArPatches) BuildDynamicArIndex(
        IReadOnlyList<string> arKeys)
    {
        var distinctKeys = arKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        if (distinctKeys.Length == 0)
            distinctKeys = ["ar_default_placeholder"];

        var patches = new Dictionary<string, MaaBgrFrame>(distinctKeys.Length, StringComparer.Ordinal);
        var arY24 = new byte[distinctKeys.Length * 576];
        var arC8 = new sbyte[distinctKeys.Length * 128];
        var arVecs = new float[distinctKeys.Length][];
        var arTemplates = new string[distinctKeys.Length];

        for (var i = 0; i < distinctKeys.Length; i++)
        {
            var patch = CreateIndexedArPatch(96, 96, i);
            patches[distinctKeys[i]] = patch;
            arTemplates[i] = $"ar/{distinctKeys[i]}.png";
            ExtractRawY24C8(patch, arY24.AsSpan(i * 576, 576), arC8.AsSpan(i * 128, 128));
            arVecs[i] = new float[704];
            AvatarIdentifierV2.DecodeY24C8Row(
                arY24.AsSpan(i * 576, 576),
                arC8.AsSpan(i * 128, 128),
                masked: false,
                arVecs[i]);
        }

        var svdDim = Math.Max(2, distinctKeys.Length);
        var svdBasis = new float[704 * svdDim];
        for (var k = 0; k < distinctKeys.Length; k++)
            for (var d = 0; d < 704; d++)
                svdBasis[d * svdDim + k] = arVecs[k][d];

        var (arProj, arProjScale) = QuantizeProjections(arVecs, svdBasis, svdDim);

        var index = new AvatarIndexV2(
            sourcePath: "<synthetic-jsonl-ar>",
            formatVersion: 2,
            charY24: [],
            charC8: [],
            svdBasisRowMajor: svdBasis,
            charSvdDim: svdDim,
            arSvdBasisRowMajor: svdBasis,
            arSvdDim: svdDim,
            charProj: [],
            charProjScale: [],
            arProj: arProj,
            arProjScale: arProjScale,
            charNameVocab: [],
            charNameIdx: [],
            charIds: [],
            charElemVocab: [],
            charElemIdx: [],
            charSkinVocab: [],
            charSkinIdx: [],
            charIsLowstar: [],
            charTemplates: [],
            charGroupIds: [],
            charFamilyIds: [],
            charIdentityIds: [],
            groupMemberOffsets: [],
            groupMemberIndices: [],
            groupKeys: [],
            familyKeys: [],
            bankByGroup: new Dictionary<int, AvatarChromaBank>(),
            colorcheckCharToPos: [],
            colorcheckMaskBits: [],
            colorcheckRefEnergy: [],
            arY24: arY24,
            arC8: arC8,
            arKeys: distinctKeys,
            arTemplates: arTemplates);

        return (index, patches);
    }

    /// <summary>
    /// Creates a non-blank 720p support list frame embedding optional AR patches at each slot's standard BandY.
    /// Slot 0: BandY=[170..304], Slot 1: BandY=[340..474], Slot 2: BandY=[510..644].
    /// </summary>
    public static MaaBgrFrame CreateSupportPageFrameWithArSlots(IReadOnlyList<MaaBgrFrame?> slotArPatches)
    {
        var frame = CreateNonBlankSupportBackground();
        int[] bandY0s = [170, 340, 510];
        int[] bandY1s = [304, 474, 644];

        for (var i = 0; i < Math.Min(slotArPatches.Count, bandY0s.Length); i++)
        {
            var patch = slotArPatches[i];
            if (patch is not null)
                BlitScaledInPlace(frame, patch, dstX: 611, dstY: bandY0s[i], dstW: 104, dstH: bandY1s[i] - bandY0s[i]);
        }

        return frame;
    }

    private static DefaultV2Bundle BuildDefaultBundle()
    {
        var kyouma = CreatePatternFrame(96, 96, mode: 0);
        var shiva = CreatePatternFrame(96, 96, mode: 1);
        var mobFire = CreateLowstarMobFrame(96, 96, isFire: true);
        var mobWater = CreateLowstarMobFrame(96, 96, isFire: false);
        var arAlpha = CreatePatternFrame(96, 96, mode: 2);
        var arBeta = CreatePatternFrame(96, 96, mode: 3);

        var charFrames = new[] { kyouma, shiva, mobFire, mobWater };
        var charY24 = new byte[4 * 576];
        var charC8 = new sbyte[4 * 128];
        var charVecs = new float[4][];

        for (var i = 0; i < 4; i++)
        {
            ExtractRawY24C8(charFrames[i], charY24.AsSpan(i * 576, 576), charC8.AsSpan(i * 128, 128));
            charVecs[i] = new float[704];
            AvatarIdentifierV2.DecodeY24C8Row(
                charY24.AsSpan(i * 576, 576),
                charC8.AsSpan(i * 128, 128),
                masked: true,
                charVecs[i]);
        }

        var arFrames = new[] { arAlpha, arBeta };
        var arY24 = new byte[2 * 576];
        var arC8 = new sbyte[2 * 128];
        var arVecs = new float[2][];
        for (var i = 0; i < 2; i++)
        {
            ExtractRawY24C8(arFrames[i], arY24.AsSpan(i * 576, 576), arC8.AsSpan(i * 128, 128));
            arVecs[i] = new float[704];
            AvatarIdentifierV2.DecodeY24C8Row(
                arY24.AsSpan(i * 576, 576),
                arC8.AsSpan(i * 128, 128),
                masked: false,
                arVecs[i]);
        }

        const int svdDim = 8;
        var svdBasis = new float[704 * svdDim];
        for (var k = 0; k < 4; k++)
            for (var d = 0; d < 704; d++)
                svdBasis[d * svdDim + k] = charVecs[k][d];
        for (var k = 0; k < 2; k++)
            for (var d = 0; d < 704; d++)
                svdBasis[d * svdDim + (4 + k)] = arVecs[k][d];

        var (charProj, charProjScale) = QuantizeProjections(charVecs, svdBasis, svdDim);
        var (arProj, arProjScale) = QuantizeProjections(arVecs, svdBasis, svdDim);

        var bankYs = new byte[] { 6, 6, 7, 7 };
        var bankXs = new byte[] { 9, 10, 9, 10 };
        var fireC16 = ComputeChroma16(mobFire);
        var waterC16 = ComputeChroma16(mobWater);
        var bankProtos = new sbyte[2 * 4 * 2];
        for (var p = 0; p < 4; p++)
        {
            var idx16 = (bankYs[p] * 16 + bankXs[p]) * 2;
            bankProtos[p * 2] = (sbyte)Math.Clamp((int)Math.Round(fireC16[idx16]), -127, 127);
            bankProtos[p * 2 + 1] = (sbyte)Math.Clamp((int)Math.Round(fireC16[idx16 + 1]), -127, 127);
            bankProtos[8 + p * 2] = (sbyte)Math.Clamp((int)Math.Round(waterC16[idx16]), -127, 127);
            bankProtos[8 + p * 2 + 1] = (sbyte)Math.Clamp((int)Math.Round(waterC16[idx16 + 1]), -127, 127);
        }

        var banks = new Dictionary<int, AvatarChromaBank>
        {
            [2] = new AvatarChromaBank(bankYs, bankXs, [2, 3], bankProtos)
        };

        var ccCharToPos = new short[] { -1, -1, 0, 1 };
        var ccMaskBits = new byte[2 * 32];
        var ccRefEnergy = new float[2];
        for (var m = 0; m < 2; m++)
        {
            var c16 = m == 0 ? fireC16 : waterC16;
            var energy = 0.0f;
            for (var p = 0; p < 4; p++)
            {
                var bitIdx = bankYs[p] * 16 + bankXs[p];
                ccMaskBits[m * 32 + (bitIdx >> 3)] |= (byte)(1 << (7 - (bitIdx & 7)));
                var cb = c16[bitIdx * 2];
                var cr = c16[bitIdx * 2 + 1];
                energy += cb * cb + cr * cr;
            }
            ccRefEnergy[m] = energy;
        }

        var index = new AvatarIndexV2(
            sourcePath: "<synthetic-v2-default>",
            formatVersion: 2,
            charY24: charY24,
            charC8: charC8,
            svdBasisRowMajor: svdBasis,
            charSvdDim: svdDim,
            arSvdBasisRowMajor: svdBasis,
            arSvdDim: svdDim,
            charProj: charProj,
            charProjScale: charProjScale,
            arProj: arProj,
            arProjScale: arProjScale,
            charNameVocab: ["kyouma", "shiva", "agent"],
            charNameIdx: [0, 1, 2, 2],
            charIds: [2, 1, 0, 0],
            charElemVocab: ["fire", "water"],
            charElemIdx: [0, 1, 0, 1],
            charSkinVocab: ["default"],
            charSkinIdx: [0, 0, 0, 0],
            charIsLowstar: [false, false, true, true],
            charTemplates:
            [
                "character/kyouma/02/default/icon_kyouma02.png",
                "character/shiva/01/default/icon_shiva01.png",
                "character/agent/fire/default/icon_agentfire01.png",
                "character/agent/water/default/icon_agentwater01.png"
            ],
            charGroupIds: [0, 1, 2, 2],
            charFamilyIds: [0, 1, 2, 2],
            charIdentityIds: [0, 1, 2, 3],
            groupMemberOffsets: [0, 1, 2, 4],
            groupMemberIndices: [0, 1, 2, 3],
            groupKeys: ["kyouma:2", "shiva:1", "agent:default"],
            familyKeys: ["kyouma:2", "shiva:1", "agent"],
            bankByGroup: banks,
            colorcheckCharToPos: ccCharToPos,
            colorcheckMaskBits: ccMaskBits,
            colorcheckRefEnergy: ccRefEnergy,
            arY24: arY24,
            arC8: arC8,
            arKeys: ["ar_alpha", "ar_beta"],
            arTemplates: ["ar/ar_alpha.png", "ar/ar_beta.png"]);

        return new DefaultV2Bundle(index, kyouma, shiva, mobFire, mobWater, arAlpha, arBeta);
    }

    private static SupportArBundle BuildSupportArBundle()
    {
        var kyouma = CreatePatternFrame(96, 96, mode: 0);
        var shiva = CreatePatternFrame(96, 96, mode: 1);
        var arCoin = CreateDistinctArPatch(variant: 0);
        var arWrong = CreateDistinctArPatch(variant: 1);

        var charFrames = new[] { kyouma, shiva };
        var charY24 = new byte[2 * 576];
        var charC8 = new sbyte[2 * 128];
        var charVecs = new float[2][];
        for (var i = 0; i < 2; i++)
        {
            ExtractRawY24C8(charFrames[i], charY24.AsSpan(i * 576, 576), charC8.AsSpan(i * 128, 128));
            charVecs[i] = new float[704];
            AvatarIdentifierV2.DecodeY24C8Row(
                charY24.AsSpan(i * 576, 576),
                charC8.AsSpan(i * 128, 128),
                masked: true,
                charVecs[i]);
        }

        var arFrames = new[] { arCoin, arWrong };
        var arY24 = new byte[2 * 576];
        var arC8 = new sbyte[2 * 128];
        var arVecs = new float[2][];
        for (var i = 0; i < 2; i++)
        {
            ExtractRawY24C8(arFrames[i], arY24.AsSpan(i * 576, 576), arC8.AsSpan(i * 128, 128));
            arVecs[i] = new float[704];
            AvatarIdentifierV2.DecodeY24C8Row(
                arY24.AsSpan(i * 576, 576),
                arC8.AsSpan(i * 128, 128),
                masked: false,
                arVecs[i]);
        }

        const int svdDim = 4;
        var svdBasis = new float[704 * svdDim];
        for (var k = 0; k < 2; k++)
            for (var d = 0; d < 704; d++)
                svdBasis[d * svdDim + k] = charVecs[k][d];
        for (var k = 0; k < 2; k++)
            for (var d = 0; d < 704; d++)
                svdBasis[d * svdDim + (2 + k)] = arVecs[k][d];

        var (charProj, charProjScale) = QuantizeProjections(charVecs, svdBasis, svdDim);
        var (arProj, arProjScale) = QuantizeProjections(arVecs, svdBasis, svdDim);

        var index = new AvatarIndexV2(
            sourcePath: "<synthetic-v2-support-ar>",
            formatVersion: 2,
            charY24: charY24,
            charC8: charC8,
            svdBasisRowMajor: svdBasis,
            charSvdDim: svdDim,
            arSvdBasisRowMajor: svdBasis,
            arSvdDim: svdDim,
            charProj: charProj,
            charProjScale: charProjScale,
            arProj: arProj,
            arProjScale: arProjScale,
            charNameVocab: ["kyouma", "shiva"],
            charNameIdx: [0, 1],
            charIds: [2, 1],
            charElemVocab: ["fire", "water"],
            charElemIdx: [0, 1],
            charSkinVocab: ["default"],
            charSkinIdx: [0, 0],
            charIsLowstar: [false, false],
            charTemplates:
            [
                "character/kyouma/02/default/icon_kyouma02.png",
                "character/shiva/01/default/icon_shiva01.png"
            ],
            charGroupIds: [0, 1],
            charFamilyIds: [0, 1],
            charIdentityIds: [0, 1],
            groupMemberOffsets: [0, 1, 2],
            groupMemberIndices: [0, 1],
            groupKeys: ["kyouma:2", "shiva:1"],
            familyKeys: ["kyouma:2", "shiva:1"],
            bankByGroup: new Dictionary<int, AvatarChromaBank>(),
            colorcheckCharToPos: [-1, -1],
            colorcheckMaskBits: [],
            colorcheckRefEnergy: [],
            arY24: arY24,
            arC8: arC8,
            arKeys: ["ar_coin_master", "ar_wrong_card"],
            arTemplates: ["ar/ar_coin_master.png", "ar/ar_wrong_card.png"]);

        return new SupportArBundle(index, kyouma, shiva, arCoin, arWrong);
    }

    private static MaaBgrFrame CreateSinglePortraitFrame(MaaBgrFrame patch, int dstX, int dstY)
    {
        var frame = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3);
        BlitInPlace(frame, patch, dstX, dstY);
        return frame;
    }

    private static MaaBgrFrame CreateGroupAvatarFrame(MaaBgrFrame slot0Char, MaaBgrFrame slot1Char, MaaBgrFrame slot0Ar)
    {
        var frame = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3);
        BlitInPlace(frame, slot0Char, dstX: 490, dstY: 120);
        BlitInPlace(frame, slot1Char, dstX: 490, dstY: 320);
        // GroupAvatarInfoRecognizer.FillAr uses new MaaRect(characterBox.X + 116, characterBox.Y - 6, 128, 124)
        BlitScaledInPlace(frame, slot0Ar, dstX: 606, dstY: 114, dstW: 128, dstH: 124);
        return frame;
    }

    private static MaaBgrFrame CreateSupportListFrame(
        MaaBgrFrame slot0Char,
        MaaBgrFrame slot0Ar,
        MaaBgrFrame slot1Char,
        MaaBgrFrame slot1Ar)
    {
        var frame = CreateNonBlankSupportBackground();
        // Slot 0: RANK at Y=232 -> BandY=[170..304]
        BlitScaledInPlace(frame, slot0Char, dstX: 488, dstY: 170, dstW: 104, dstH: 134);
        BlitScaledInPlace(frame, slot0Ar, dstX: 611, dstY: 170, dstW: 104, dstH: 134);
        // Slot 1: RANK at Y=402 -> BandY=[340..474]
        BlitScaledInPlace(frame, slot1Char, dstX: 488, dstY: 340, dstW: 104, dstH: 134);
        BlitScaledInPlace(frame, slot1Ar, dstX: 611, dstY: 340, dstW: 104, dstH: 134);
        return frame;
    }

    private static MaaBgrFrame CreateNonBlankSupportBackground()
    {
        var data = new byte[1280 * 720 * 3];
        for (var y = 0; y < 720; y++)
        {
            for (var x = 0; x < 1280; x++)
            {
                var idx = (y * 1280 + x) * 3;
                var v = (byte)(((x + y) & 1) == 0 ? 35 : 65);
                data[idx] = v;
                data[idx + 1] = v;
                data[idx + 2] = v;
            }
        }
        return new MaaBgrFrame(data, 1280, 720, 3);
    }

    private static MaaBgrFrame CreateDistinctArPatch(int variant)
    {
        var data = new byte[96 * 96 * 3];
        for (var y = 0; y < 96; y++)
        {
            for (var x = 0; x < 96; x++)
            {
                var idx = (y * 96 + x) * 3;
                if (variant == 0)
                {
                    var stripe = ((x + y) / 8) % 2 == 0;
                    data[idx] = (byte)(stripe ? 30 : 60);
                    data[idx + 1] = (byte)(stripe ? 210 : 90);
                    data[idx + 2] = (byte)(stripe ? 245 : 220);
                }
                else
                {
                    var top = y < 48;
                    var left = x < 48;
                    data[idx] = (byte)(left ? 235 : 40);
                    data[idx + 1] = (byte)(top ? 55 : 215);
                    data[idx + 2] = (byte)(top ? 190 : 30);
                }
            }
        }
        return new MaaBgrFrame(data, 96, 96, 3);
    }

    private static MaaBgrFrame CreateIndexedArPatch(int w, int h, int index)
    {
        var data = new byte[w * h * 3];
        var freqX = 0.08 + 0.05 * ((index % 4) + 1);
        var freqY = 0.07 + 0.04 * (((index / 2) % 4) + 1);
        var phase = index * 1.15;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = (y * w + x) * 3;
                double r, g, b;
                switch (index % 4)
                {
                    case 0:
                        r = 175 + 75 * Math.Sin(x * freqX + phase);
                        g = 110 + 70 * Math.Cos(y * freqY);
                        b = 40 + 35 * Math.Sin((x + y) * 0.06);
                        break;
                    case 1:
                        r = 45 + 35 * Math.Sin(y * freqY + phase);
                        g = 170 + 70 * Math.Cos(x * freqX);
                        b = 200 + 50 * Math.Sin((x - y) * 0.08);
                        break;
                    case 2:
                        r = 160 + 80 * Math.Cos((x - y) * 0.11 + phase);
                        g = 55 + 45 * Math.Sin(x * freqX);
                        b = 185 + 60 * Math.Sin(y * freqY);
                        break;
                    default:
                        r = 80 + 70 * Math.Sin((x + y) * 0.13 + phase);
                        g = 195 + 50 * Math.Cos((x - y) * 0.09);
                        b = 75 + 65 * Math.Cos(x * freqX);
                        break;
                }
                data[idx] = (byte)Math.Clamp((int)b, 0, 255);
                data[idx + 1] = (byte)Math.Clamp((int)g, 0, 255);
                data[idx + 2] = (byte)Math.Clamp((int)r, 0, 255);
            }
        }
        return new MaaBgrFrame(data, w, h, 3);
    }

    private static MaaBgrFrame CreatePatternFrame(int w, int h, int mode)
    {
        var data = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            var ny = y * 96.0 / h;
            for (var x = 0; x < w; x++)
            {
                var nx = x * 96.0 / w;
                var idx = (y * w + x) * 3;
                double r, g, b;
                switch (mode)
                {
                    case 0: // kyouma
                        r = 160 + 80 * Math.Sin(nx * 0.12 + ny * 0.08);
                        g = 90 + 60 * Math.Cos(nx * 0.07 - ny * 0.11);
                        b = 50 + 40 * Math.Sin((nx + ny) * 0.05);
                        break;
                    case 1: // shiva
                        r = 45 + 35 * Math.Cos(ny * 0.15);
                        g = 130 + 70 * Math.Sin(nx * 0.18);
                        b = 180 + 65 * Math.Cos((nx - ny) * 0.10);
                        break;
                    case 2: // ar_alpha
                        var dx2 = nx - 48.0;
                        var dy2 = ny - 48.0;
                        var rad = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
                        r = 175 + 70 * Math.Sin(rad * 0.25);
                        g = 140 + 70 * Math.Cos(rad * 0.20);
                        b = 60 + 40 * Math.Sin(nx * 0.09);
                        break;
                    default: // ar_beta
                        r = 140 + 80 * Math.Sin(ny * 0.22);
                        g = 50 + 40 * Math.Cos(nx * 0.10);
                        b = 185 + 60 * Math.Cos(ny * 0.14);
                        break;
                }
                data[idx] = (byte)Math.Clamp((int)b, 0, 255);
                data[idx + 1] = (byte)Math.Clamp((int)g, 0, 255);
                data[idx + 2] = (byte)Math.Clamp((int)r, 0, 255);
            }
        }
        return new MaaBgrFrame(data, w, h, 3);
    }

    private static MaaBgrFrame CreateLowstarMobFrame(int w, int h, bool isFire)
    {
        var data = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = (y * w + x) * 3;
                var luma = 128.0 + 95.0 * Math.Sin(x * 0.16) * Math.Cos(y * 0.14) + 35.0 * Math.Cos((x - y) * 0.09);
                var r = Math.Min(255, luma + 8);
                var g = luma;
                var b = Math.Max(0, luma - 8);

                if (x >= 56 && x < 64 && y >= 38 && y < 46)
                {
                    if (isFire)
                    {
                        r = Math.Min(255, luma + 28);
                        g = Math.Max(0, luma - 8);
                        b = Math.Max(0, luma - 18);
                    }
                    else
                    {
                        r = Math.Max(0, luma - 18);
                        g = Math.Max(0, luma - 6);
                        b = Math.Min(255, luma + 28);
                    }
                }

                data[idx] = (byte)Math.Clamp((int)b, 0, 255);
                data[idx + 1] = (byte)Math.Clamp((int)g, 0, 255);
                data[idx + 2] = (byte)Math.Clamp((int)r, 0, 255);
            }
        }
        return new MaaBgrFrame(data, w, h, 3);
    }

    private static (sbyte[] Proj, float[] Scale) QuantizeProjections(float[][] vecs, float[] basis, int svdDim)
    {
        var proj = new sbyte[vecs.Length * svdDim];
        var scale = new float[vecs.Length];
        for (var i = 0; i < vecs.Length; i++)
        {
            var raw = new float[svdDim];
            var maxAbs = 0.0f;
            for (var k = 0; k < svdDim; k++)
            {
                var dot = 0.0f;
                for (var d = 0; d < 704; d++)
                    dot += vecs[i][d] * basis[d * svdDim + k];
                raw[k] = dot;
                maxAbs = MathF.Max(maxAbs, MathF.Abs(dot));
            }
            var s = maxAbs > 1e-6f ? maxAbs / 127.0f : 1.0f;
            scale[i] = s;
            for (var k = 0; k < svdDim; k++)
                proj[i * svdDim + k] = (sbyte)Math.Clamp((int)Math.Round(raw[k] / s), -127, 127);
        }
        return (proj, scale);
    }

    private static void ExtractRawY24C8(MaaBgrFrame frame, Span<byte> y24Out, Span<sbyte> c8Out)
    {
        var w = frame.Width;
        var h = frame.Height;
        var yPlane = new float[w * h];
        var cbPlane = new float[w * h];
        var crPlane = new float[w * h];

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var p = (y * w + x) * 3;
                float b = frame.Data[p], g = frame.Data[p + 1], r = frame.Data[p + 2];
                yPlane[y * w + x] = 0.299000f * r + 0.587000f * g + 0.114000f * b;
                cbPlane[y * w + x] = -0.168736f * r - 0.331264f * g + 0.500000f * b;
                crPlane[y * w + x] = 0.500000f * r - 0.418688f * g - 0.081312f * b;
            }
        }

        var y24f = ResizeSimple(yPlane, h, w, 24, 24);
        var cb8f = ResizeSimple(cbPlane, h, w, 8, 8);
        var cr8f = ResizeSimple(crPlane, h, w, 8, 8);

        for (var i = 0; i < 576; i++)
            y24Out[i] = (byte)Math.Clamp((int)Math.Round(y24f[i]), 0, 255);
        for (var i = 0; i < 64; i++)
            c8Out[i] = (sbyte)Math.Clamp((int)Math.Round(cb8f[i]), -127, 127);
        for (var i = 0; i < 64; i++)
            c8Out[64 + i] = (sbyte)Math.Clamp((int)Math.Round(cr8f[i]), -127, 127);
    }

    private static float[] ComputeChroma16(MaaBgrFrame frame)
    {
        var w = frame.Width;
        var h = frame.Height;
        var rP = new float[w * h];
        var gP = new float[w * h];
        var bP = new float[w * h];
        for (var i = 0; i < w * h; i++)
        {
            bP[i] = frame.Data[i * 3];
            gP[i] = frame.Data[i * 3 + 1];
            rP[i] = frame.Data[i * 3 + 2];
        }
        var r16 = ResizeSimple(rP, h, w, 16, 16);
        var g16 = ResizeSimple(gP, h, w, 16, 16);
        var b16 = ResizeSimple(bP, h, w, 16, 16);
        var c16 = new float[256 * 2];
        for (var i = 0; i < 256; i++)
        {
            c16[i * 2] = -0.168736f * r16[i] - 0.331264f * g16[i] + 0.500000f * b16[i];
            c16[i * 2 + 1] = 0.500000f * r16[i] - 0.418688f * g16[i] - 0.081312f * b16[i];
        }
        return c16;
    }

    private static float[] ResizeSimple(float[] src, int srcH, int srcW, int dstH, int dstW)
    {
        var wy = AvatarIdentifierV2.GetBilinearWeights(srcH, dstH);
        var wx = AvatarIdentifierV2.GetBilinearWeights(srcW, dstW);
        var tmp = new float[dstH * srcW];
        for (var dy = 0; dy < dstH; dy++)
            for (var x = 0; x < srcW; x++)
            {
                var acc = 0.0f;
                for (var sy = 0; sy < srcH; sy++)
                    acc += wy[dy * srcH + sy] * src[sy * srcW + x];
                tmp[dy * srcW + x] = acc;
            }
        var dst = new float[dstH * dstW];
        for (var dy = 0; dy < dstH; dy++)
            for (var dx = 0; dx < dstW; dx++)
            {
                var acc = 0.0f;
                for (var sx = 0; sx < srcW; sx++)
                    acc += tmp[dy * srcW + sx] * wx[dx * srcW + sx];
                dst[dy * dstW + dx] = acc;
            }
        return dst;
    }

    private static void BlitInPlace(MaaBgrFrame target, MaaBgrFrame patch, int dstX, int dstY)
    {
        for (var y = 0; y < patch.Height && dstY + y < target.Height; y++)
        {
            for (var x = 0; x < patch.Width && dstX + x < target.Width; x++)
            {
                var srcIdx = (y * patch.Width + x) * 3;
                var dstIdx = ((dstY + y) * target.Width + (dstX + x)) * 3;
                target.Data[dstIdx] = patch.Data[srcIdx];
                target.Data[dstIdx + 1] = patch.Data[srcIdx + 1];
                target.Data[dstIdx + 2] = patch.Data[srcIdx + 2];
            }
        }
    }

    private static void BlitScaledInPlace(MaaBgrFrame target, MaaBgrFrame patch, int dstX, int dstY, int dstW, int dstH)
    {
        var h = Math.Max(1, dstH);
        var w = Math.Max(1, dstW);
        for (var dy = 0; dy < h && dstY + dy < target.Height; dy++)
        {
            var sy = Math.Clamp(dy * patch.Height / h, 0, patch.Height - 1);
            for (var dx = 0; dx < w && dstX + dx < target.Width; dx++)
            {
                var sx = Math.Clamp(dx * patch.Width / w, 0, patch.Width - 1);
                var dstOff = ((dstY + dy) * target.Width + (dstX + dx)) * 3;
                var srcOff = (sy * patch.Width + sx) * 3;
                target.Data[dstOff] = patch.Data[srcOff];
                target.Data[dstOff + 1] = patch.Data[srcOff + 1];
                target.Data[dstOff + 2] = patch.Data[srcOff + 2];
            }
        }
    }
}
