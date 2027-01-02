using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent.Tests;

internal static class VisionAndRecognizerTests
{
    public static Task TestAvatarIndexV2ErrorHandlingAsync()
    {
        using var tmp = new TempDir();

        // 1. Missing file fails closed cleanly
        var missing = AvatarIndexV2.TryLoad(Path.Combine(tmp.Root, "missing.npz"), out var errMissing);
        Assert.True(missing is null);
        Assert.NotNull(errMissing);
        Assert.Contains("not found", errMissing!);

        // 2. Corrupt non-ZIP bytes fail closed cleanly
        var corruptPath = Path.Combine(tmp.Root, "corrupt.npz");
        File.WriteAllBytes(corruptPath, [0x01, 0x02, 0x03, 0x04, 0x05]);
        var corrupt = AvatarIndexV2.TryLoad(corruptPath, out var errCorrupt);
        Assert.True(corrupt is null);
        Assert.NotNull(errCorrupt);

        // 3. Empty ZIP archive fails closed cleanly
        var emptyZipPath = Path.Combine(tmp.Root, "empty.npz");
        using (var zip = ZipFile.Open(emptyZipPath, ZipArchiveMode.Create)) { }
        var emptyZip = AvatarIndexV2.TryLoad(emptyZipPath, out var errEmpty);
        Assert.True(emptyZip is null);
        Assert.Contains("no .npy", errEmpty!);

        // 4. Object dtype (pickle) NPY is strictly rejected
        var objNpy = BuildNpyBytes("|O", [1], new byte[8]);
        var threwPickle = false;
        try { _ = AvatarIndexV2.ParseNpy(objNpy, "evil.npy"); }
        catch (InvalidDataException) { threwPickle = true; }
        Assert.True(threwPickle, "Object dtype NPY must be rejected (allow_pickle=False).");

        // 5. Truncated NPY data is strictly rejected
        var truncNpy = BuildNpyBytes("|u1", [10], new byte[4]);
        var threwTrunc = false;
        try { _ = AvatarIndexV2.ParseNpy(truncNpy, "trunc.npy"); }
        catch (InvalidDataException) { threwTrunc = true; }
        Assert.True(threwTrunc, "Truncated NPY payload must be rejected.");

        // 6. Round-trip synthetic NPZ file via ZipArchive loads cleanly
        var npzPath = Path.Combine(tmp.Root, "synthetic_v2.npz");
        WriteSyntheticNpz(npzPath);
        var loaded = AvatarIndexV2.TryLoad(npzPath, out var loadErr);
        Assert.True(loaded is not null, $"Synthetic NPZ failed to load: {loadErr}");
        Assert.Equal(2, loaded!.FormatVersion);
        Assert.Equal(2, loaded.CharCount);
        Assert.Equal(1, loaded.ArCount);
        Assert.Equal("kyouma", loaded.GetCharName(0));
        Assert.Equal("fire", loaded.GetCharElement(0));
        Assert.Equal("ar_test", loaded.ArKeys[0]);

        // 7. Malformed NPZ cross-array / bounds invariants must throw InvalidDataException and fail closed in TryLoad
        void AssertMalformedNpz(string caseName, Action<Dictionary<string, (string Descr, int[] Shape, byte[] Payload)>> mutate)
        {
            var badPath = Path.Combine(tmp.Root, $"bad_{caseName}.npz");
            WriteSyntheticNpz(badPath, mutate);
            var threwInvalidData = false;
            try { _ = AvatarIndexV2.Load(badPath); }
            catch (InvalidDataException) { threwInvalidData = true; }
            Assert.True(threwInvalidData, $"Expected InvalidDataException from AvatarIndexV2.Load for malformed case '{caseName}'.");
            var tryRes = AvatarIndexV2.TryLoad(badPath, out var tryErr);
            Assert.True(tryRes is null, $"Expected TryLoad null for malformed case '{caseName}'.");
            Assert.NotNull(tryErr);
        }

        // 7a. Out-of-range bank_yx coordinate (y >= 16)
        AssertMalformedNpz("bank_y_oob", arrs =>
        {
            arrs["bank_group_ids"] = ("<i4", [1], Int32Bytes(0));
            arrs["bank_yx"] = ("|u1", [1, 2, 2], [16, 4, 5, 5]);
            arrs["bank_n_pts"] = ("|u1", [1], [2]);
            arrs["bank_member_offsets"] = ("<i4", [2], Int32Bytes(0, 2));
            arrs["bank_member_char_idx"] = ("<i4", [2], Int32Bytes(0, 1));
            arrs["bank_member_protos"] = ("|i1", [2, 2, 2], new byte[2 * 2 * 2]);
        });

        // 7b. Out-of-range bank_yx coordinate (x >= 16)
        AssertMalformedNpz("bank_x_oob", arrs =>
        {
            arrs["bank_group_ids"] = ("<i4", [1], Int32Bytes(0));
            arrs["bank_yx"] = ("|u1", [1, 2, 2], [4, 16, 5, 5]);
            arrs["bank_n_pts"] = ("|u1", [1], [2]);
            arrs["bank_member_offsets"] = ("<i4", [2], Int32Bytes(0, 2));
            arrs["bank_member_char_idx"] = ("<i4", [2], Int32Bytes(0, 1));
            arrs["bank_member_protos"] = ("|i1", [2, 2, 2], new byte[2 * 2 * 2]);
        });

        // 7c. nPts > maxPts
        AssertMalformedNpz("npts_gt_maxpts", arrs =>
        {
            arrs["bank_group_ids"] = ("<i4", [1], Int32Bytes(0));
            arrs["bank_yx"] = ("|u1", [1, 2, 2], [1, 2, 3, 4]);
            arrs["bank_n_pts"] = ("|u1", [1], [3]);
            arrs["bank_member_offsets"] = ("<i4", [2], Int32Bytes(0, 2));
            arrs["bank_member_char_idx"] = ("<i4", [2], Int32Bytes(0, 1));
            arrs["bank_member_protos"] = ("|i1", [2, 4, 2], new byte[2 * 4 * 2]);
        });

        // 7d. nPts > protoMaxPts
        AssertMalformedNpz("npts_gt_protomaxpts", arrs =>
        {
            arrs["bank_group_ids"] = ("<i4", [1], Int32Bytes(0));
            arrs["bank_yx"] = ("|u1", [1, 4, 2], [1, 2, 3, 4, 5, 6, 7, 8]);
            arrs["bank_n_pts"] = ("|u1", [1], [3]);
            arrs["bank_member_offsets"] = ("<i4", [2], Int32Bytes(0, 2));
            arrs["bank_member_char_idx"] = ("<i4", [2], Int32Bytes(0, 1));
            arrs["bank_member_protos"] = ("|i1", [2, 2, 2], new byte[2 * 2 * 2]);
        });

        // 7e. nPts > 256
        AssertMalformedNpz("npts_gt_256", arrs =>
        {
            arrs["bank_group_ids"] = ("<i4", [1], Int32Bytes(0));
            arrs["bank_yx"] = ("|u1", [1, 260, 2], new byte[260 * 2]);
            arrs["bank_n_pts"] = ("<i4", [1], Int32Bytes(257));
            arrs["bank_member_offsets"] = ("<i4", [2], Int32Bytes(0, 2));
            arrs["bank_member_char_idx"] = ("<i4", [2], Int32Bytes(0, 1));
            arrs["bank_member_protos"] = ("|i1", [2, 260, 2], new byte[2 * 260 * 2]);
        });

        // 7f. Truncated bank_member_offsets
        AssertMalformedNpz("bank_offsets_trunc", arrs =>
        {
            arrs["bank_group_ids"] = ("<i4", [1], Int32Bytes(0));
            arrs["bank_yx"] = ("|u1", [1, 2, 2], [1, 2, 3, 4]);
            arrs["bank_n_pts"] = ("|u1", [1], [2]);
            arrs["bank_member_offsets"] = ("<i4", [1], Int32Bytes(0));
            arrs["bank_member_char_idx"] = ("<i4", [2], Int32Bytes(0, 1));
            arrs["bank_member_protos"] = ("|i1", [2, 2, 2], new byte[2 * 2 * 2]);
        });

        // 7g. Out-of-range vocab indices (char_name_idx, char_elem_idx, char_skin_idx)
        AssertMalformedNpz("name_idx_oob", arrs => arrs["char_name_idx"] = ("<u2", [2], UInt16Bytes(0, 99)));
        AssertMalformedNpz("elem_idx_oob", arrs => arrs["char_elem_idx"] = ("|u1", [2], [0, 5]));
        AssertMalformedNpz("skin_idx_oob", arrs => arrs["char_skin_idx"] = ("|u1", [2], [0, 2]));

        // 7h. Out-of-range member indices (group_member_indices, bank_member_char_idx, colorcheck_char_idx)
        AssertMalformedNpz("group_member_oob", arrs => arrs["group_member_indices"] = ("<i4", [2], Int32Bytes(0, 9)));
        AssertMalformedNpz("bank_member_char_oob", arrs =>
        {
            arrs["bank_group_ids"] = ("<i4", [1], Int32Bytes(0));
            arrs["bank_yx"] = ("|u1", [1, 2, 2], [1, 2, 3, 4]);
            arrs["bank_n_pts"] = ("|u1", [1], [2]);
            arrs["bank_member_offsets"] = ("<i4", [2], Int32Bytes(0, 2));
            arrs["bank_member_char_idx"] = ("<i4", [2], Int32Bytes(0, 7));
            arrs["bank_member_protos"] = ("|i1", [2, 2, 2], new byte[2 * 2 * 2]);
        });
        AssertMalformedNpz("colorcheck_char_oob", arrs =>
        {
            arrs["colorcheck_char_idx"] = ("<i4", [1], Int32Bytes(5));
            arrs["colorcheck_mask_bits"] = ("|u1", [1, 32], new byte[32]);
            arrs["colorcheck_ref_energy"] = ("<f4", [1], Float32Bytes(10.0f));
        });

        // 8. Extended NumPy integer dtypes (<i8, >i8, <u4, <u2, |u1) load identically to <i4
        var widePath = Path.Combine(tmp.Root, "wide_dtypes.npz");
        WriteSyntheticNpz(widePath, arrs =>
        {
            arrs["format_version"] = ("<u4", [1], UInt32Bytes(2));
            arrs["char_name_idx"] = ("<i8", [2], Int64Bytes(0, 1));
            arrs["char_ids"] = (">i8", [2], Int64BigEndianBytes(2, 1));
            arrs["char_group_ids"] = ("<u2", [2], UInt16Bytes(0, 1));
            arrs["char_family_ids"] = ("|u1", [2], [0, 1]);
            arrs["char_identity_ids"] = ("<u4", [2], UInt32Bytes(0, 1));
            arrs["group_member_offsets"] = ("<i8", [3], Int64Bytes(0, 1, 2));
            arrs["group_member_indices"] = (">i8", [2], Int64BigEndianBytes(0, 1));
            arrs["bank_member_offsets"] = ("|u1", [1], [0]);
            arrs["bank_group_ids"] = ("<u4", [0], []);
            arrs["bank_member_char_idx"] = ("<u2", [0], []);
        });
        var wideLoaded = AvatarIndexV2.Load(widePath);
        Assert.Equal((short)2, wideLoaded.FormatVersion);
        Assert.Equal("kyouma", wideLoaded.GetCharName(0));
        Assert.Equal("shiva", wideLoaded.GetCharName(1));
        Assert.Equal((short)2, wideLoaded.CharIds[0]);
        Assert.Equal((short)1, wideLoaded.CharIds[1]);
        Assert.Equal(2, wideLoaded.GroupMemberOffsets[2]);
        Assert.Equal(1, wideLoaded.GroupMemberIndices[1]);

        // 8b. Narrowing overflow throws InvalidDataException
        AssertMalformedNpz("i8_to_i32_overflow", arrs =>
            arrs["group_member_offsets"] = ("<i8", [3], Int64Bytes(0, 1, (long)int.MaxValue + 10L)));
        AssertMalformedNpz("u4_to_i32_overflow", arrs =>
            arrs["group_member_indices"] = ("<u4", [2], UInt32Bytes(0, uint.MaxValue)));
        AssertMalformedNpz("i4_neg_to_u16_overflow", arrs =>
            arrs["char_name_idx"] = ("<i4", [2], Int32Bytes(0, -1)));
        AssertMalformedNpz("u2_to_i16_overflow", arrs =>
            arrs["char_ids"] = ("<u2", [2], UInt16Bytes(2, 40000)));

        // 8c. AvatarChromaBank constructor rejects out-of-range coordinates directly
        var threwBankCoord = false;
        try { _ = new AvatarChromaBank([16], [0], [0], new sbyte[2]); }
        catch (ArgumentOutOfRangeException) { threwBankCoord = true; }
        Assert.True(threwBankCoord, "AvatarChromaBank must reject coordinates >= 16.");

        return Task.CompletedTask;
    }

    public static Task TestAvatarIdentifierV2SyntheticParityAsync()
    {
        var (index, kyoumaFrame, shivaFrame, mobFireFrame, mobWaterFrame, arAlphaFrame) = BuildSyntheticIndexAndFrames();

        // 1. High-star direct fast path
        var resKyouma = AvatarIdentifierV2.IdentifyAvatar(kyoumaFrame, index);
        Assert.True(resKyouma.Matched, $"Expected kyouma match, got reason={resKyouma.Reason} score={resKyouma.Score}");
        Assert.Equal("kyouma", resKyouma.CharacterName);
        Assert.Equal(2, resKyouma.CharacterId);
        Assert.Equal("fire", resKyouma.Element);
        Assert.Equal("direct", resKyouma.MatchMode);
        Assert.False(resKyouma.IsLowstar);
        Assert.False(resKyouma.ElementUnknown);
        Assert.True(resKyouma.Score >= 0.99f, $"Expected score >= 0.99, got {resKyouma.Score}");

        // 2. 2px shifted portrait still matches via 11 alignment variants
        var shiftedKyouma = ShiftFrame(kyoumaFrame, dx: 2, dy: -2);
        var resShifted = AvatarIdentifierV2.IdentifyAvatar(shiftedKyouma, index);
        Assert.True(resShifted.Matched, $"Shifted portrait failed: {resShifted.Reason} score={resShifted.Score}");
        Assert.Equal("kyouma", resShifted.CharacterName);
        Assert.True(resShifted.Score >= 0.95f);

        // 3. Second high-star family
        var resShiva = AvatarIdentifierV2.IdentifyAvatar(shivaFrame, index);
        Assert.True(resShiva.Matched);
        Assert.Equal("shiva", resShiva.CharacterName);
        Assert.Equal("water", resShiva.Element);

        // 4. Low-star mob: Stage 3 local chroma patch RMS disambiguation selects fire vs water!
        var resMobFire = AvatarIdentifierV2.IdentifyAvatar(mobFireFrame, index);
        Assert.True(resMobFire.Matched, $"Mob fire failed: {resMobFire.Reason}");
        Assert.Equal("agent", resMobFire.CharacterName);
        Assert.Equal("fire", resMobFire.Element);
        Assert.True(resMobFire.IsLowstar);
        Assert.False(resMobFire.ElementUnknown);
        Assert.Equal("chroma_patch", resMobFire.MatchMode);

        var resMobWater = AvatarIdentifierV2.IdentifyAvatar(mobWaterFrame, index);
        Assert.True(resMobWater.Matched, $"Mob water failed: {resMobWater.Reason}");
        Assert.Equal("agent", resMobWater.CharacterName);
        Assert.Equal("water", resMobWater.Element);
        Assert.Equal("chroma_patch", resMobWater.MatchMode);

        // 5. Low-star desaturated grayscale crop -> safe family_only degradation (low_chroma)
        var grayMob = DesaturateFrame(mobFireFrame);
        var resGray = AvatarIdentifierV2.IdentifyAvatar(grayMob, index);
        Assert.True(resGray.Matched);
        Assert.Equal("agent", resGray.CharacterName);
        Assert.True(resGray.ElementUnknown);
        Assert.True(resGray.Element is null);
        Assert.Equal("family_only", resGray.MatchMode);

        // 5b. Low-star extreme over-saturated chroma -> safe family_only degradation (color_gain)
        var overSatMob = ScaleChromaFrame(mobFireFrame, 2.5f);
        var resOverSat = AvatarIdentifierV2.IdentifyAvatar(overSatMob, index);
        Assert.True(resOverSat.Matched);
        Assert.Equal("agent", resOverSat.CharacterName);
        Assert.True(resOverSat.ElementUnknown);
        Assert.Equal("family_only", resOverSat.MatchMode);
        Assert.Equal("color_gain", resOverSat.Reason);

        // 6. Low-star weak/ambiguous midpoint chroma -> safe family_only degradation (chroma_weak)
        var midMob = BlendFrames(mobFireFrame, mobWaterFrame, 0.5f);
        var resMid = AvatarIdentifierV2.IdentifyAvatar(midMob, index);
        Assert.True(resMid.Matched);
        Assert.Equal("agent", resMid.CharacterName);
        Assert.True(resMid.ElementUnknown);
        Assert.Equal("family_only", resMid.MatchMode);
        Assert.Equal("chroma_weak", resMid.Reason);

        // 7. Invalid tiny crop & blank/unrelated noise rejected cleanly
        var tiny = new MaaBgrFrame(new byte[4 * 4 * 3], 4, 4, 3);
        var resTiny = AvatarIdentifierV2.IdentifyAvatar(tiny, index);
        Assert.False(resTiny.Matched);
        Assert.Equal("invalid_crop", resTiny.Reason);

        var noise = CreateNoiseFrame(96, 96, seed: 42);
        var resNoise = AvatarIdentifierV2.IdentifyAvatar(noise, index);
        Assert.False(resNoise.Matched);
        Assert.Equal("rejected", resNoise.MatchMode);

        // 8. AR identification
        var resAr = AvatarIdentifierV2.IdentifyAr(arAlphaFrame, index);
        Assert.True(resAr.Matched, $"AR match failed: score={resAr.Score} margin={resAr.Margin}");
        Assert.Equal("ar_alpha", resAr.ArKey);
        Assert.True(resAr.Score >= 0.99f);

        var resArNoise = AvatarIdentifierV2.IdentifyAr(noise, index);
        Assert.False(resArNoise.Matched);

        // 9. VerifyCharacterPortrait: accepts matching portrait, rejects mismatched portrait, fails open on blank/null
        Assert.True(AvatarIdentifierV2.VerifyCharacterPortrait(kyoumaFrame, new MaaRect(0, 0, 96, 96), "kyouma", 2, "fire", index));
        Assert.False(AvatarIdentifierV2.VerifyCharacterPortrait(shivaFrame, new MaaRect(0, 0, 96, 96), "kyouma", 2, "fire", index));
        Assert.True(AvatarIdentifierV2.VerifyCharacterPortrait(new MaaBgrFrame(new byte[96 * 96 * 3], 96, 96, 3), new MaaRect(0, 0, 96, 96), "kyouma", 2, "fire", index));
        Assert.True(AvatarIdentifierV2.VerifyCharacterPortrait(shivaFrame, new MaaRect(0, 0, 96, 96), "kyouma", 2, "fire", index: null));

        // 10. Stage 3 chroma disambiguation with > 256 points (in-memory bank) uses ArrayPool fallback safely
        const int largePts = 300;
        var largeYs = new byte[largePts];
        var largeXs = new byte[largePts];
        var fireC16 = ComputeChroma16(mobFireFrame);
        var waterC16 = ComputeChroma16(mobWaterFrame);
        var largeProtos = new sbyte[2 * largePts * 2];
        for (var p = 0; p < largePts; p++)
        {
            var y = (byte)(6 + (p % 2));
            var x = (byte)(9 + ((p / 2) % 2));
            largeYs[p] = y;
            largeXs[p] = x;
            var idx16 = (y * 16 + x) * 2;
            largeProtos[p * 2] = (sbyte)Math.Clamp((int)Math.Round(fireC16[idx16]), -127, 127);
            largeProtos[p * 2 + 1] = (sbyte)Math.Clamp((int)Math.Round(fireC16[idx16 + 1]), -127, 127);
            largeProtos[largePts * 2 + p * 2] = (sbyte)Math.Clamp((int)Math.Round(waterC16[idx16]), -127, 127);
            largeProtos[largePts * 2 + p * 2 + 1] = (sbyte)Math.Clamp((int)Math.Round(waterC16[idx16 + 1]), -127, 127);
        }
        var largeBankIdx = new AvatarIndexV2(
            sourcePath: "<large-bank>",
            formatVersion: 2,
            charY24: index.CharY24,
            charC8: index.CharC8,
            svdBasisRowMajor: TransposeBack(index.SvdBasisT, AvatarIndexV2.FeatureDim, index.CharSvdDim),
            charSvdDim: index.CharSvdDim,
            arSvdBasisRowMajor: TransposeBack(index.ArSvdBasisT, AvatarIndexV2.FeatureDim, index.ArSvdDim),
            arSvdDim: index.ArSvdDim,
            charProj: index.CharProj,
            charProjScale: index.CharProjScale,
            arProj: index.ArProj,
            arProjScale: index.ArProjScale,
            charNameVocab: index.CharNameVocab,
            charNameIdx: index.CharNameIdx,
            charIds: index.CharIds,
            charElemVocab: index.CharElemVocab,
            charElemIdx: index.CharElemIdx,
            charSkinVocab: index.CharSkinVocab,
            charSkinIdx: index.CharSkinIdx,
            charIsLowstar: index.CharIsLowstar,
            charTemplates: index.CharTemplates,
            charGroupIds: index.CharGroupIds,
            charFamilyIds: index.CharFamilyIds,
            charIdentityIds: index.CharIdentityIds,
            groupMemberOffsets: index.GroupMemberOffsets,
            groupMemberIndices: index.GroupMemberIndices,
            groupKeys: index.GroupKeys,
            familyKeys: index.FamilyKeys,
            bankByGroup: new Dictionary<int, AvatarChromaBank>
            {
                [2] = new AvatarChromaBank(largeYs, largeXs, [2, 3], largeProtos)
            },
            colorcheckCharToPos: index.ColorcheckCharToPos,
            colorcheckMaskBits: index.ColorcheckMaskBits,
            colorcheckRefEnergy: index.ColorcheckRefEnergy,
            arY24: index.ArY24,
            arC8: index.ArC8,
            arKeys: index.ArKeys,
            arTemplates: index.ArTemplates);

        var resLargeBank = AvatarIdentifierV2.IdentifyAvatar(mobFireFrame, largeBankIdx);
        Assert.True(resLargeBank.Matched);
        Assert.Equal("fire", resLargeBank.Element);
        Assert.Equal("chroma_patch", resLargeBank.MatchMode);

        // 11. Bounded BilinearKernelCache enforces cap <= 256 and preserves exact outputs across eviction
        var baselineW = AvatarIdentifierV2.GetBilinearWeights(96, 24);
        var baselineFeat = AvatarIdentifierV2.ExtractY24C8(kyoumaFrame, bgrOrder: true, masked: true);
        for (var s = 40; s < 40 + AvatarIdentifierV2.BilinearKernelCacheCapacity + 64; s++)
        {
            _ = AvatarIdentifierV2.GetBilinearWeights(s, 24);
            Assert.True(
                AvatarIdentifierV2.BilinearKernelCacheCount <= AvatarIdentifierV2.BilinearKernelCacheCapacity,
                $"BilinearKernelCacheCount {AvatarIdentifierV2.BilinearKernelCacheCount} exceeded cap {AvatarIdentifierV2.BilinearKernelCacheCapacity}.");
        }
        var afterEvictW = AvatarIdentifierV2.GetBilinearWeights(96, 24);
        Assert.Equal(baselineW.Length, afterEvictW.Length);
        for (var i = 0; i < baselineW.Length; i++)
            Assert.Close(baselineW[i], afterEvictW[i], 1e-7);
        var afterEvictFeat = AvatarIdentifierV2.ExtractY24C8(kyoumaFrame, bgrOrder: true, masked: true);
        for (var i = 0; i < baselineFeat.Length; i++)
            Assert.Close(baselineFeat[i], afterEvictFeat[i], 1e-7);

        return Task.CompletedTask;
    }

    public static Task TestAvatarIdentifierV2AllocationRegressionAsync()
    {
        var (index, kyoumaFrame, _, mobFireFrame, _, arAlphaFrame) = BuildSyntheticIndexAndFrames();

        // Embed 104x124 crops into a full 1280x720 BGR24 support-screen frame to exercise real 720p stride slicing
        static MaaBgrFrame EmbedInto720p(MaaBgrFrame patch, int rx, int ry, int rw, int rh)
        {
            var buf = new byte[1280 * 720 * 3];
            for (var dy = 0; dy < rh; dy++)
            {
                var sy = Math.Clamp(dy * patch.Height / rh, 0, patch.Height - 1);
                for (var dx = 0; dx < rw; dx++)
                {
                    var sx = Math.Clamp(dx * patch.Width / rw, 0, patch.Width - 1);
                    var dstOff = ((ry + dy) * 1280 + (rx + dx)) * 3;
                    var srcOff = (sy * patch.Width + sx) * 3;
                    buf[dstOff] = patch.Data[srcOff];
                    buf[dstOff + 1] = patch.Data[srcOff + 1];
                    buf[dstOff + 2] = patch.Data[srcOff + 2];
                }
            }
            return new MaaBgrFrame(buf, 1280, 720, 3);
        }

        var avRoi = new MaaRect(488, 178, 104, 124);
        var arRoi = new MaaRect(611, 178, 104, 124);
        var highStar720p = EmbedInto720p(kyoumaFrame, avRoi.X, avRoi.Y, avRoi.Width, avRoi.Height);
        // Shift mobFireFrame by (2, -2) so Stage 3 chroma bank exercises BOTH ExtractRgbFloatRegion AND ApplyAlignmentRgbPooled!
        var shiftedMob720p = EmbedInto720p(ShiftFrame(mobFireFrame, dx: 2, dy: -2), avRoi.X, avRoi.Y, avRoi.Width, avRoi.Height);
        var ar720p = EmbedInto720p(arAlphaFrame, arRoi.X, arRoi.Y, arRoi.Width, arRoi.Height);

        // Warm up ArrayPool buckets & BilinearKernelCache
        for (var w = 0; w < 3; w++)
        {
            var r1 = AvatarIdentifierV2.IdentifyAvatarRegion(highStar720p, avRoi, index);
            Assert.True(r1.Matched && r1.CharacterName == "kyouma", $"Warmup high-star failed: {r1.Reason}");
            var r2 = AvatarIdentifierV2.IdentifyAvatarRegion(shiftedMob720p, avRoi, index);
            Assert.True(r2.Matched && r2.CharacterName == "agent" && r2.Element == "fire", $"Warmup low-star failed: {r2.Reason} elem={r2.Element}");
            var r3 = AvatarIdentifierV2.IdentifyArRegion(ar720p, arRoi, index);
            Assert.True(r3.Matched && r3.ArKey == "ar_alpha", $"Warmup AR failed: {r3.ArKey} score={r3.Score}");
            _ = Haa.Engine.NativeAgent.Actions.SelectSupportAction.IsEmptyArSlot(ar720p, 178, 302);
        }

        const int iterations = 20;

        var highStart = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            var hit = AvatarIdentifierV2.IdentifyAvatarRegion(highStar720p, avRoi, index);
            Assert.True(hit.Matched);
        }
        var highBytesPerCall = (GC.GetAllocatedBytesForCurrentThread() - highStart) / (double)iterations;
        Assert.True(highBytesPerCall < 2048, $"Expected high-star IdentifyAvatarRegion < 2048 B/call, got {highBytesPerCall:F1} B/call.");

        var lowStart = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            var hit = AvatarIdentifierV2.IdentifyAvatarRegion(shiftedMob720p, avRoi, index);
            Assert.True(hit.Matched && hit.Element == "fire");
        }
        var lowBytesPerCall = (GC.GetAllocatedBytesForCurrentThread() - lowStart) / (double)iterations;
        // Prior to pooling, 104x124 low-star chroma + alignment allocated ~310 KiB LOH per call!
        Assert.True(lowBytesPerCall < 2048, $"Expected low-star Stage 3 IdentifyAvatarRegion < 2048 B/call, got {lowBytesPerCall:F1} B/call.");

        var arStart = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            var hit = AvatarIdentifierV2.IdentifyArRegion(ar720p, arRoi, index);
            Assert.True(hit.Matched);
        }
        var arBytesPerCall = (GC.GetAllocatedBytesForCurrentThread() - arStart) / (double)iterations;
        Assert.True(arBytesPerCall < 2048, $"Expected IdentifyArRegion < 2048 B/call, got {arBytesPerCall:F1} B/call.");

        var emptySlotStart = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            Assert.False(Haa.Engine.NativeAgent.Actions.SelectSupportAction.IsEmptyArSlot(ar720p, 178, 302));
        }
        var emptySlotBytesPerCall = (GC.GetAllocatedBytesForCurrentThread() - emptySlotStart) / (double)iterations;
        Assert.True(emptySlotBytesPerCall < 256, $"Expected IsEmptyArSlot < 256 B/call, got {emptySlotBytesPerCall:F1} B/call.");

        Console.WriteLine(
            $"  [PERF] Vision 720p 104x124 hot-path allocs: high_star={highBytesPerCall:F1} B/call, " +
            $"low_star_stage3={lowBytesPerCall:F1} B/call, ar={arBytesPerCall:F1} B/call, empty_ar_slot={emptySlotBytesPerCall:F1} B/call");

        return Task.CompletedTask;
    }

    public static Task TestAvatarIdentifierV2RealIndexAndBenchmarkAsync()
    {
        // Unconditional CI parity against committed compact mini-NPZ fixture (< 200 KiB)
        var miniNpzPath = ResolveMiniFixturePath();
        Assert.True(File.Exists(miniNpzPath), $"Committed mini-NPZ fixture not found at '{miniNpzPath}'.");
        var miniSize = new FileInfo(miniNpzPath).Length;
        Assert.True(miniSize > 0 && miniSize < 200 * 1024, $"Mini-NPZ fixture must be < 200 KiB, got {miniSize} bytes.");

        var miniIdx = AvatarIndexV2.Load(miniNpzPath);
        Assert.Equal(2, miniIdx.FormatVersion);
        Assert.Equal(4, miniIdx.CharCount);
        Assert.Equal(2, miniIdx.ArCount);
        Assert.Equal(1, miniIdx.BankByGroup.Count);

        var kyoumaFrame = CreatePatternFrame(96, 96, mode: 0);
        var shivaFrame = CreatePatternFrame(96, 96, mode: 1);
        var mobFireFrame = CreateLowstarMobFrame(96, 96, isFire: true);
        var mobWaterFrame = CreateLowstarMobFrame(96, 96, isFire: false);
        var arAlphaFrame = CreatePatternFrame(96, 96, mode: 2);
        var arBetaFrame = CreatePatternFrame(96, 96, mode: 3);

        // Mini-NPZ: High-star direct match
        var miniKyouma = AvatarIdentifierV2.IdentifyAvatar(kyoumaFrame, miniIdx);
        Assert.True(miniKyouma.Matched, $"Mini-NPZ kyouma failed: {miniKyouma.Reason}");
        Assert.Equal("kyouma", miniKyouma.CharacterName);
        Assert.Equal(2, miniKyouma.CharacterId);
        Assert.Equal("direct", miniKyouma.MatchMode);
        Assert.True(miniKyouma.Score >= 0.99f);

        var miniShiva = AvatarIdentifierV2.IdentifyAvatar(shivaFrame, miniIdx);
        Assert.True(miniShiva.Matched, $"Mini-NPZ shiva failed: {miniShiva.Reason}");
        Assert.Equal("shiva", miniShiva.CharacterName);
        Assert.Equal("water", miniShiva.Element);

        // Mini-NPZ: Shifted alignment
        var miniShifted = AvatarIdentifierV2.IdentifyAvatar(ShiftFrame(kyoumaFrame, dx: 2, dy: -2), miniIdx);
        Assert.True(miniShifted.Matched, $"Mini-NPZ shifted kyouma failed: {miniShifted.Reason}");
        Assert.Equal("kyouma", miniShifted.CharacterName);
        Assert.True(miniShifted.Score >= 0.95f);

        // Mini-NPZ: Low-star Stage 3 chroma disambiguation
        var miniMobFire = AvatarIdentifierV2.IdentifyAvatar(mobFireFrame, miniIdx);
        Assert.True(miniMobFire.Matched && !miniMobFire.ElementUnknown);
        Assert.Equal("agent", miniMobFire.CharacterName);
        Assert.Equal("fire", miniMobFire.Element);
        Assert.Equal("chroma_patch", miniMobFire.MatchMode);

        var miniMobWater = AvatarIdentifierV2.IdentifyAvatar(mobWaterFrame, miniIdx);
        Assert.True(miniMobWater.Matched && !miniMobWater.ElementUnknown);
        Assert.Equal("agent", miniMobWater.CharacterName);
        Assert.Equal("water", miniMobWater.Element);
        Assert.Equal("chroma_patch", miniMobWater.MatchMode);

        // Mini-NPZ: Colorcheck trust degradation (low_chroma, color_gain, chroma_weak)
        var miniGray = AvatarIdentifierV2.IdentifyAvatar(DesaturateFrame(mobFireFrame), miniIdx);
        Assert.True(miniGray.Matched && miniGray.ElementUnknown);
        Assert.Equal("family_only", miniGray.MatchMode);
        Assert.Equal("low_chroma", miniGray.Reason);

        var miniOverSat = AvatarIdentifierV2.IdentifyAvatar(ScaleChromaFrame(mobFireFrame, 2.5f), miniIdx);
        Assert.True(miniOverSat.Matched && miniOverSat.ElementUnknown);
        Assert.Equal("family_only", miniOverSat.MatchMode);
        Assert.Equal("color_gain", miniOverSat.Reason);

        var miniMid = AvatarIdentifierV2.IdentifyAvatar(BlendFrames(mobFireFrame, mobWaterFrame, 0.5f), miniIdx);
        Assert.True(miniMid.Matched && miniMid.ElementUnknown);
        Assert.Equal("family_only", miniMid.MatchMode);
        Assert.Equal("chroma_weak", miniMid.Reason);

        // Mini-NPZ: AR card parity
        var miniArAlpha = AvatarIdentifierV2.IdentifyAr(arAlphaFrame, miniIdx);
        Assert.True(miniArAlpha.Matched);
        Assert.Equal("ar_alpha", miniArAlpha.ArKey);
        Assert.True(miniArAlpha.Score >= 0.99f);

        var miniArBeta = AvatarIdentifierV2.IdentifyAr(arBetaFrame, miniIdx);
        Assert.True(miniArBeta.Matched);
        Assert.Equal("ar_beta", miniArBeta.ArKey);

        // Optional local 4,091-entry full-index benchmark
        var npzPath = ResolveLocalRealIndexPath();
        if (npzPath is null)
        {
            Console.WriteLine("  [SKIP] Real avatar_descriptors_v2.npz not found (sibling repo absent on CI); mini-NPZ parity passed.");
            return Task.CompletedTask;
        }

        var loadSw = Stopwatch.StartNew();
        var index = AvatarIndexV2.Load(npzPath);
        loadSw.Stop();

        Assert.Equal(4091, index.CharCount);
        Assert.Equal(294, index.ArCount);
        Assert.Equal(48, index.CharSvdDim);
        Assert.Equal(32, index.ArSvdDim);
        Assert.Equal(89, index.BankByGroup.Count);

        // Reconstruct a real high-star portrait (index 0: aegipan #01) and a real AR card (index 0)
        // from the stored Y24/C8 planes to verify full-bank 4,091-entry search + exact top-1 recall!
        var highIdx = 0;
        for (var i = 0; i < index.CharCount; i++)
        {
            if (!index.CharIsLowstar[i]) { highIdx = i; break; }
        }
        var highCrop = ReconstructBgrFromY24C8(
            index.CharY24.AsSpan(highIdx * 576, 576),
            index.CharC8.AsSpan(highIdx * 128, 128),
            96, 96);

        var highHit = AvatarIdentifierV2.IdentifyAvatar(highCrop, index);
        Assert.True(highHit.Matched, $"Real index high-star match failed: reason={highHit.Reason} score={highHit.Score}");
        Assert.Equal(index.GetCharName(highIdx), highHit.CharacterName);
        Assert.Equal(index.CharIds[highIdx], highHit.CharacterId);
        Assert.Equal("direct", highHit.MatchMode);
        Assert.True(highHit.Score >= 0.96f, $"Expected real high-star score >= 0.96, got {highHit.Score}");

        // Verify a second high-star portrait further down the bank
        var midHighIdx = 1500;
        while (midHighIdx < index.CharCount && index.CharIsLowstar[midHighIdx])
            midHighIdx++;
        var midHighCrop = ReconstructBgrFromY24C8(
            index.CharY24.AsSpan(midHighIdx * 576, 576),
            index.CharC8.AsSpan(midHighIdx * 128, 128),
            96, 96);
        var midHit = AvatarIdentifierV2.IdentifyAvatar(midHighCrop, index);
        Assert.True(midHit.Matched, $"Real index mid high-star match failed: reason={midHit.Reason}");
        Assert.Equal(index.GetCharName(midHighIdx), midHit.CharacterName);
        Assert.Equal(index.CharIds[midHighIdx], midHit.CharacterId);

        // Verify AR identification against real 294-entry AR bank
        var arCrop = ReconstructBgrFromY24C8(
            index.ArY24.AsSpan(0, 576),
            index.ArC8.AsSpan(0, 128),
            96, 96);
        var arHit = AvatarIdentifierV2.IdentifyAr(arCrop, index);
        Assert.True(arHit.Matched, $"Real index AR match failed: score={arHit.Score} margin={arHit.Margin}");
        Assert.Equal(index.ArKeys[0], arHit.ArKey);

        // Benchmark real matching latency (50 warmup calls so Tier 1 JIT SIMD is active + 100 timed calls against 4,091 chars)
        for (var w = 0; w < 50; w++)
            _ = AvatarIdentifierV2.IdentifyAvatar(w % 2 == 0 ? highCrop : midHighCrop, index);

        const int runs = 100;
        var latenciesMs = new double[runs];
        var sw = new Stopwatch();
        for (var r = 0; r < runs; r++)
        {
            sw.Restart();
            var res = AvatarIdentifierV2.IdentifyAvatar(r % 2 == 0 ? highCrop : midHighCrop, index);
            sw.Stop();
            Assert.True(res.Matched);
            latenciesMs[r] = sw.Elapsed.TotalMilliseconds;
        }

        Array.Sort(latenciesMs);
        var p50 = latenciesMs[runs / 2];
        var p95 = latenciesMs[(int)(runs * 0.95)];
        var mean = latenciesMs.Average();
        Console.WriteLine(
            $"  [BENCH] AvatarIdentifierV2 real index (4,091 chars, 294 ARs, load={loadSw.Elapsed.TotalMilliseconds:F1}ms): " +
            $"p50={p50:F3}ms, mean={mean:F3}ms, p95={p95:F3}ms");
        Assert.True(p50 < 15.0, $"Expected AvatarIdentifierV2 p50 < 15ms, got {p50:F3}ms");

        return Task.CompletedTask;
    }

    public static Task TestTraverseMatchRecognizerUnitAsync()
    {
        // 1. Skin extraction parity
        Assert.Equal("skin2", TraverseMatchRecognizer.ExtractSkinFromTemplate("character/kyouma/02/skin2/icon_kyouma02_skin2.png"));
        Assert.Equal("default", TraverseMatchRecognizer.ExtractSkinFromTemplate("character/kyouma/02/default/icon_kyouma02_default.png"));
        Assert.Equal("skin1", TraverseMatchRecognizer.ExtractSkinFromTemplate("character/kyouma/02/icon_skin1_extra.png"));
        Assert.Equal("icon_plain", TraverseMatchRecognizer.ExtractSkinFromTemplate("character/kyouma/02/icon_plain.png"));

        // 2. Single-target early stop (count >= 40 skips remaining templates) & dominance pass
        var meta = new TraverseMetadataCatalog(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
            {
                ["kyouma"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["02"] = "character/kyouma/02" }
            },
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["ar_x"] = "ar/ar_x.png" });

        var callCount = 0;
        var ctx = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (_, _, overrideJson) =>
            {
                callCount++;
                if (overrideJson.Contains("t1.png", StringComparison.Ordinal))
                {
                    return new MaaRecognitionDetail(1, "UtilsFeatureMatch", "FeatureMatch", true,
                        new MaaRect(480, 150, 96, 96),
                        """{"filtered":[{"box":[480,150,96,96],"count":45}]}""", [], []);
                }
                return new MaaRecognitionDetail(2, "UtilsFeatureMatch", "FeatureMatch", false, null, "{}", [], []);
            }
        };

        var reco = new TraverseMatchRecognizer(
            workspaceRoot: "",
            metadata: meta,
            imageBaseDir: "",
            templateEnumerator: _ => ["character/kyouma/02/default/t1.png", "character/kyouma/02/skin1/t2.png"],
            pathExistsOverride: _ => true);

        var frame = ScriptedWave2ActionContext.CreateFrame("blank_720p");
        var res = reco.Analyze(ctx, new MaaRecognitionParam(1, "TraverseMatch", "TraverseMatch",
            """{"name":"kyouma","id":2,"single_target":true}""", frame, default));
        Assert.True(res.Matched);
        Assert.Equal(1, callCount, "single_target with count >= 40 must early-stop after first template.");
        Assert.Equal(new MaaRect(480, 150, 96, 96), res.Box);

        // 3. Single-target weak hit (count < 32) rejected by AvatarIdentifierV2 portrait verification
        var (index, _, shivaFrame, _, _, _) = BuildSyntheticIndexAndFrames();
        var ctxWeak = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (_, _, _) => new MaaRecognitionDetail(1, "UtilsFeatureMatch", "FeatureMatch", true,
                new MaaRect(10, 10, 96, 96),
                """{"filtered":[{"box":[10,10,96,96],"count":22}]}""", [], [])
        };
        var bigWithShiva = BlitIntoFrame(1280, 720, shivaFrame, 10, 10);
        var recoWithV2 = new TraverseMatchRecognizer(
            workspaceRoot: "",
            metadata: meta,
            avatarIndexProvider: () => index,
            imageBaseDir: "",
            templateEnumerator: _ => ["character/kyouma/02/default/t1.png"],
            pathExistsOverride: _ => true);

        var rejectedWeak = recoWithV2.Analyze(ctxWeak, new MaaRecognitionParam(2, "TraverseMatch", "TraverseMatch",
            """{"name":"kyouma","id":2,"single_target":true}""", bigWithShiva, default));
        Assert.False(rejectedWeak.Matched, "Weak border-only FeatureMatch on wrong portrait must be rejected by AvatarIdentifierV2.");

        // 4. .png -> .jpg fallback on disk
        using var tmp = new TempDir();
        var imgRoot = Path.Combine(tmp.Root, "assets", "resource", "base", "image");
        Directory.CreateDirectory(Path.Combine(imgRoot, "ar"));
        var jpgFile = Path.Combine(imgRoot, "ar", "ar_x.jpg");
        File.WriteAllBytes(jpgFile, [0xFF, 0xD8, 0xFF]);

        var recoDisk = new TraverseMatchRecognizer(tmp.Root, metadata: meta);
        var resolved = recoDisk.ResolveImagePath("assets/resource/base/image/ar/ar_x.png", imgRoot);
        Assert.Equal(jpgFile, resolved);

        // 5. Invalid lowstar element rejected fail-closed
        var badLow = reco.Analyze(ctx, new MaaRecognitionParam(3, "TraverseMatch", "TraverseMatch",
            """{"name":"agent","element":"invalid_elem"}""", frame, default));
        Assert.False(badLow.Matched);

        return Task.CompletedTask;
    }

    public static Task TestZeroLooseFileAtlasFallbackAsync()
    {
        var (index, kyoumaFrame, _, _, _, arAlphaFrame) = BuildSyntheticIndexAndFrames();

        // 1. Descriptor key normalization used by the atlas fallback
        Assert.Equal("icon_kyouma02", AvatarIdentifierV2.TrimImageExtension("character/kyouma/02/default/icon_kyouma02.png"));
        Assert.Equal("ar_alpha", AvatarIdentifierV2.TrimImageExtension("ar/ar_alpha.png"));
        Assert.Equal("ar_alpha", AvatarIdentifierV2.TrimImageExtension("ar_alpha"));

        // 2. Fail-closed guards
        Assert.Equal(0, AvatarIdentifierV2.LocateCharacterInRegion(null, null, index, "kyouma", 2, "fire", true).Count);
        Assert.Equal(0, AvatarIdentifierV2.LocateCharacterInRegion(kyoumaFrame, null, null, "kyouma", 2, "fire", true).Count);
        Assert.Equal((MaaRect?)null, AvatarIdentifierV2.LocateArInRegion(kyoumaFrame, null, null, "ar_alpha"));

        // 3. Direct small-ROI locate (no loose image files anywhere)
        var screen = BlitIntoFrame(1280, 720, kyoumaFrame, 490, 120);
        var directHits = AvatarIdentifierV2.LocateCharacterInRegion(
            screen, new MaaRect(490, 120, 96, 96), index, "kyouma", 2, "fire", singleTarget: true);
        Assert.Equal(1, directHits.Count);
        Assert.Equal(new MaaRect(490, 120, 96, 96), directHits[0].Box);
        Assert.True(directHits[0].PseudoCount >= 25);
        Assert.Equal("default", directHits[0].Skin);

        // 4. CharacterGridRoi coarse scan + refine + verify finds the aligned tile
        var gridRoi = new MaaRect(20, 110, 1020, 580);
        var gridScreen = BlitIntoFrame(1280, 720, kyoumaFrame, 500, 126);
        var gridHits = AvatarIdentifierV2.LocateCharacterInRegion(gridScreen, gridRoi, index, "kyouma", 2, "fire", singleTarget: true);
        Assert.True(gridHits.Count >= 1, "Expected the grid scan to locate the aligned character tile.");
        Assert.Equal(500, gridHits[0].Box.X);
        Assert.Equal(126, gridHits[0].Box.Y);

        // 5. AR locate inside the clamped card ROI
        var arScreen = BlitIntoFrame(1280, 720, arAlphaFrame, 606, 114);
        var arBox = AvatarIdentifierV2.LocateArInRegion(arScreen, new MaaRect(606, 114, 96, 96), index, "ar/ar_alpha.png");
        Assert.True(arBox.HasValue, "Expected the AR descriptor scan to locate ar_alpha.");
        Assert.Equal(606, arBox!.Value.X);

        // 6. TraverseMatch resolves character, multi-target, and AR hits with zero FeatureMatch calls
        var meta = new TraverseMetadataCatalog(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
            {
                ["kyouma"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["02"] = "character/kyouma/02/default/icon_kyouma02.png" }
            },
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal) { ["ar_alpha"] = "ar/ar_alpha.png" });

        var featureCalls = 0;
        var featureCtx = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entry, _, _) =>
            {
                if (entry == "UtilsFeatureMatch")
                    featureCalls++;
                return null;
            }
        };

        var atlasReco = new TraverseMatchRecognizer(
            workspaceRoot: "",
            metadata: meta,
            avatarIndexProvider: () => index,
            imageBaseDir: "",
            pathExistsOverride: _ => false);

        var single = atlasReco.Analyze(featureCtx, new MaaRecognitionParam(
            1, "TraverseMatch", "TraverseMatch",
            """{"name":"kyouma","id":2,"single_target":true}""", screen, new MaaRect(490, 120, 96, 96)));
        Assert.True(single.Matched, "Expected the zero-loose-file character fallback to match.");
        Assert.Equal(0, featureCalls);
        var singleDetail = JsonNode.Parse(single.DetailJson)!.AsObject();
        Assert.Equal("character/kyouma/02/default/icon_kyouma02.png", singleDetail["path"]!.GetValue<string>());
        Assert.Equal("default", singleDetail["skin"]!.GetValue<string>());

        var multiScreen = BlitIntoFrame(1280, 720, kyoumaFrame, 216, 216);
        BlitInPlace(multiScreen, kyoumaFrame, 648, 424);
        var multi = atlasReco.Analyze(featureCtx, new MaaRecognitionParam(
            2, "TraverseMatch", "TraverseMatch",
            """{"name":"kyouma","id":2}""", multiScreen, new MaaRect(200, 200, 640, 320)));
        Assert.True(multi.Matched, "Expected the zero-loose-file multi-target fallback to match.");
        Assert.Equal(0, featureCalls);
        var multiDetail = JsonNode.Parse(multi.DetailJson)!.AsObject();
        Assert.True(multiDetail.ContainsKey("res_0"));
        Assert.True(multiDetail.ContainsKey("res_1"));

        var arRes = atlasReco.Analyze(featureCtx, new MaaRecognitionParam(
            3, "TraverseMatch", "TraverseMatch",
            """{"AR":{"name":"ar_alpha"}}""", arScreen, new MaaRect(606, 114, 96, 96)));
        Assert.True(arRes.Matched, "Expected the zero-loose-file AR fallback to match.");
        Assert.Equal(0, featureCalls);

        // 7. Large 176x176 bordered roster card inside CharacterGridRoi & ArGridRoi (v0.5.0 fix)
        var kyouma160 = CreatePatternFrame(160, 160, mode: 0);
        var card176 = new MaaBgrFrame(new byte[176 * 176 * 3], 176, 176, 3);
        BlitInPlace(card176, kyouma160, 8, 8);
        var rosterScreen = BlitIntoFrame(1280, 720, card176, 42, 155);
        var rosterHits = AvatarIdentifierV2.LocateCharacterInRegion(
            rosterScreen, Actions.FormationAction.CharacterGridRoi, index, "kyouma", 2, "fire", singleTarget: true);
        Assert.True(rosterHits.Count == 1, $"Expected 1 hit on 176x176 roster card, got {rosterHits.Count}.");
        Assert.True(Math.Abs(rosterHits[0].Box.X - 50) <= 8 && Math.Abs(rosterHits[0].Box.Y - 163) <= 8,
            $"Expected hit near inner portrait (50,163), got ({rosterHits[0].Box.X},{rosterHits[0].Box.Y},{rosterHits[0].Box.Width}x{rosterHits[0].Box.Height}).");
        Assert.Equal(0, AvatarIdentifierV2.LocateCharacterInRegion(
            rosterScreen, Actions.FormationAction.CharacterGridRoi, index, "shiva", 1, "water", singleTarget: true).Count);

        var ar160 = CreatePatternFrame(160, 160, mode: 2);
        var arCard176 = new MaaBgrFrame(new byte[176 * 176 * 3], 176, 176, 3);
        BlitInPlace(arCard176, ar160, 8, 8);
        var arRosterScreen = BlitIntoFrame(1280, 720, arCard176, 195, 165);
        var arRosterBox = AvatarIdentifierV2.LocateArInRegion(arRosterScreen, Actions.FormationAction.ArGridRoi, index, "ar_alpha");
        Assert.True(arRosterBox.HasValue, "Expected AR locate on 176x176 card inside ArGridRoi.");

        return Task.CompletedTask;
    }

    public static Task TestSupportScrollStreamUnitAsync()
    {
        // 1. EstimateScrollDy recovers exact pixel shift on synthetic shifted 1280x720 frames
        MaaBgrFrame BuildScrollScene(int offsetY)
        {
            var data = new byte[1280 * 720 * 3];
            for (var y = 170; y < 710; y++)
            {
                var wy = y + offsetY;
                var rowOff = y * 1280 * 3;
                var stripe = (byte)(60 + 55 * Math.Sin(wy * 0.045) + 40 * Math.Cos(wy * 0.11));
                for (var x = 100; x < 920; x++)
                {
                    var off = rowOff + x * 3;
                    data[off] = stripe;
                    data[off + 1] = (byte)Math.Clamp(stripe + ((x / 70) % 3) * 15, 0, 255);
                    data[off + 2] = stripe;
                }
            }
            return new MaaBgrFrame(data, 1280, 720, 3);
        }

        var f0 = BuildScrollScene(0);
        var fDown = BuildScrollScene(120); // scrolled down 120px -> features moved up 120px
        var fUp = BuildScrollScene(30);    // scrolled up 90px relative to fDown

        var (dyStatic, corrStatic) = SupportScrollStream.EstimateScrollDy(f0, f0);
        Assert.Close(0.0, dyStatic, 0.5);
        Assert.Close(1.0, corrStatic, 0.01);

        var (dyDown, corrDown) = SupportScrollStream.EstimateScrollDy(f0, fDown);
        Assert.Close(120.0, dyDown, 2.0, $"Expected +120px down shift, got {dyDown}");
        Assert.True(corrDown >= 0.95f, $"Expected high NCC corr, got {corrDown}");

        var (dyUp, corrUp) = SupportScrollStream.EstimateScrollDy(fDown, fUp);
        Assert.Close(-90.0, dyUp, 2.0, $"Expected -90px up shift, got {dyUp}");
        Assert.True(corrUp >= 0.95f, $"Expected high NCC corr, got {corrUp}");

        // P1-3: Full-page swipe shift (470px) recovered accurately when maxDy=520
        var fFullSwipe = BuildScrollScene(470);
        var (dyFull, corrFull) = SupportScrollStream.EstimateScrollDy(f0, fFullSwipe, maxDy: 520);
        Assert.Close(470.0, dyFull, 3.0, $"Expected +470px full-page shift with maxDy=520, got {dyFull}");
        Assert.True(corrFull >= 0.85f, $"Expected high NCC corr for 470px shift, got {corrFull}");

        // P2-3: Defensive guards for narrow frames, null/invalid BuildSig inputs, and maxDy <= 0 clamping
        var narrowFrame = new MaaBgrFrame(new byte[8 * 120 * 3], 8, 120, 3);
        var (dyNarrow, corrNarrow) = SupportScrollStream.EstimateScrollDy(narrowFrame, narrowFrame);
        Assert.Equal(0f, dyNarrow);
        Assert.Equal(0f, corrNarrow);

        var threwNull = false;
        try { _ = SupportScrollStream.BuildSig(null!); } catch (ArgumentNullException) { threwNull = true; }
        Assert.True(threwNull, "BuildSig must throw ArgumentNullException on null frame.");

        var threwNarrow = false;
        try { _ = SupportScrollStream.BuildSig(narrowFrame); } catch (ArgumentOutOfRangeException) { threwNarrow = true; }
        Assert.True(threwNarrow, "BuildSig must reject Width < 10.");

        var lowChFrame = new MaaBgrFrame(new byte[20 * 120 * 1], 20, 120, 1);
        var threwCh = false;
        try { _ = SupportScrollStream.BuildSig(lowChFrame); } catch (ArgumentException) { threwCh = true; }
        Assert.True(threwCh, "BuildSig must reject Channels < 3.");

        var clampedSig = SupportScrollStream.BuildSig(f0, maxDy: 0);
        Assert.True(clampedSig.MaxS >= 1, "BuildSig must clamp maxDy <= 0 to >= 1.");

        // 2. ScrollStreamCollector deduplicates overlapping rows, tracks ScrollY, triggers early brake, and fails closed
        var avatarA = CreatePatternFrame(88, 88, mode: 0);
        var avatarB = CreatePatternFrame(88, 88, mode: 1);
        var avatarC = CreatePatternFrame(88, 88, mode: 2);

        MaaBgrFrame BuildStreamFrame(int offsetY, (int BandY0, MaaBgrFrame Avatar, string Name)[] slots)
        {
            var frame = BuildScrollScene(offsetY);
            foreach (var (bandY0, av, _) in slots)
                BlitInPlace(frame, av, 496, bandY0 + 18);
            return frame;
        }

        var rowMap = new Dictionary<MaaBgrFrame, List<Actions.FastLocatedSupportRow>>(ReferenceEqualityComparer.Instance);
        Actions.FastLocatedSupportRow MakeRow(int bandY0) => new(
            bandY0, bandY0 + 130,
            new MaaRect(812, bandY0 + 12, 75, 20),
            new MaaRect(812, bandY0 + 68, 75, 20),
            new MaaRect(812, bandY0 + 96, 75, 20),
            new MaaRect(730, bandY0 + 28, 220, 74),
            new MaaRect(488, bandY0, 104, 130),
            new MaaRect(611, bandY0, 104, 130));

        var sf0 = BuildStreamFrame(0, [(180, avatarA, "A"), (350, avatarB, "B")]);
        var sf1 = BuildStreamFrame(170, [(180, avatarB, "B"), (350, avatarC, "C")]); // B overlaps from sf0!
        rowMap[sf0] = [MakeRow(180), MakeRow(350)];
        rowMap[sf1] = [MakeRow(180), MakeRow(350)];

        var collector = new ScrollStreamCollector(rowLocator: f => rowMap[f]);
        var r0 = collector.Ingest(sf0, 0.0, (_, row) => new Rules.SupportCandidateCard { PlayerName = row.BandY0 == 180 ? "A" : "B", Atk = row.BandY0 == 180 ? 5000 : 6000 });
        Assert.Equal(2, r0.NewCards.Count);
        Assert.False(r0.ShouldBrake);

        var r1 = collector.Ingest(sf1, 100.0,
            (_, row) => new Rules.SupportCandidateCard { PlayerName = row.BandY0 == 180 ? "B" : "C", Atk = row.BandY0 == 180 ? 6000 : 9000 },
            brakePredicate: c => c.Atk >= 8500);
        Assert.Equal(1, r1.NewCards.Count); // B was deduplicated!
        Assert.Equal("C", r1.NewCards[0].PlayerName);
        Assert.True(r1.ShouldBrake);
        Assert.Equal(3, collector.Cards.Count);

        // Fail-closed sentinel on blank/uncorrelated frame and excessive dt
        var blank = new MaaBgrFrame(new byte[1280 * 720 * 3], 1280, 720, 3);
        rowMap[blank] = [];
        var rBlank = collector.Ingest(blank, 500.0);
        Assert.True(rBlank.NeedsFallback);
        Assert.Contains("low_corr", rBlank.FallbackReason ?? "");

        return Task.CompletedTask;
    }

    public static Task TestGroupAvatarInfoRecognizerUnitAsync()
    {
        // 1. SequenceMatcher fuzzy ratio parity
        Assert.True(GroupAvatarInfoRecognizer.FuzzyMatch("SkilI/S.A.Lv", "Skill/S.A.Lv", 0.8));
        Assert.True(GroupAvatarInfoRecognizer.FuzzyMatch("Level", "Level", 0.8));
        Assert.False(GroupAvatarInfoRecognizer.FuzzyMatch("Random", "Level", 0.8));

        // 2. AvatarIdentifierV2 fast path via slot_boxes (0 TraverseMatch calls for BOTH character and AR!)
        var (index, kyoumaFrame, _, _, _, _) = BuildSyntheticIndexAndFrames();
        var screen = BlitIntoFrame(1280, 720, kyoumaFrame, 490, 120);
        // Place AR card matching exact clamped AR ROI (x=606, y=114, w=128, h=124)
        var arAlphaRoiFrame = CreatePatternFrame(128, 124, mode: 2);
        BlitInPlace(screen, arAlphaRoiFrame, 606, 114);

        var traverseCalls = 0;
        var ctx = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entry, _, _) =>
            {
                if (entry == "TraverseMatch")
                {
                    traverseCalls++;
                    return new MaaRecognitionDetail(1, entry, "Custom", false, null, "{}", [], []);
                }
                if (entry == "UtilsOCR")
                {
                    return new MaaRecognitionDetail(2, entry, "OCR", true, null, "{}",
                        FilteredResults:
                        [
                            new MaaOcrItem("75/80", new MaaRect(860, 112, 60, 20), 0.96),
                            new MaaOcrItem("90/4", new MaaRect(860, 142, 60, 20), 0.95),
                            new MaaOcrItem("5400", new MaaRect(860, 172, 60, 20), 0.97),
                            new MaaOcrItem("3900", new MaaRect(860, 202, 60, 20), 0.97)
                        ],
                        AllResults:
                        [
                            new MaaOcrItem("Level", new MaaRect(760, 110, 60, 22), 0.98),
                            new MaaOcrItem("SkilI/S.A.Lv", new MaaRect(760, 140, 100, 22), 0.96),
                            new MaaOcrItem("HP", new MaaRect(760, 170, 40, 22), 0.98),
                            new MaaOcrItem("ATK", new MaaRect(760, 200, 48, 22), 0.98)
                        ]);
                }
                return null;
            }
        };

        var reco = new GroupAvatarInfoRecognizer(workspaceRoot: "", avatarIndexProvider: () => index);
        var res = reco.Analyze(ctx, new MaaRecognitionParam(1, "GroupAvatarInfo", "GroupAvatarInfo",
            """{"name":"kyouma","id":2,"Level":70,"AR":{"name":"ar_alpha"},"slot_boxes":[[490,120,96,96]]}""",
            screen, default));

        Assert.True(res.Matched);
        Assert.Equal(0, traverseCalls, "AvatarIdentifierV2 fast path should identify both avatar and AR with 0 TraverseMatch calls.");
        Assert.Equal(new MaaRect(34, 99, 965, 155), res.Box);

        var detail = JsonNode.Parse(res.DetailJson)!.AsObject();
        var entry = detail["kyouma"]!["2"]!["res_0"]!.AsObject();
        Assert.Equal(75, entry["Level"]!.GetValue<int>());
        Assert.Equal(90, entry["Skill"]!.GetValue<int>());
        Assert.Equal(4, entry["S.A.Lv"]!.GetValue<int>());
        Assert.Equal(5400, entry["HP"]!.GetValue<int>());
        Assert.Equal(3900, entry["ATK"]!.GetValue<int>());
        Assert.True(entry["AR"]!["matched"]!.GetValue<bool>());
        Assert.Equal("ar_alpha", entry["AR"]!["name"]!.GetValue<string>());

        // 3. Template B partial OCR (< 4 items) never throws
        var ctxPartialB = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entryName, _, _) =>
            {
                if (entryName == "TraverseMatch")
                {
                    return new MaaRecognitionDetail(1, entryName, "Custom", true, new MaaRect(490, 120, 96, 96),
                        """{"best":{"box":[490,120,96,96],"detail":{"path":"character/kyouma/02/default/a.png"}}}""", [], []);
                }
                return new MaaRecognitionDetail(2, entryName, "OCR", true, null, "{}",
                    [new MaaOcrItem("12", new MaaRect(950, 120, 40, 20), 0.96)], []);
            }
        };
        var recoFallback = new GroupAvatarInfoRecognizer(workspaceRoot: "", avatarIndexProvider: () => null);
        var resB = recoFallback.Analyze(ctxPartialB, new MaaRecognitionParam(2, "GroupAvatarInfo", "GroupAvatarInfo",
            """{"name":"kyouma","id":2,"SLevel":1}""",
            ScriptedWave2ActionContext.CreateFrame("blank_720p"), default));
        Assert.True(resB.Matched);
        var entryB = JsonNode.Parse(resB.DetailJson)!["kyouma"]!["2"]!["res_0"]!.AsObject();
        Assert.Equal(12, entryB["SLevel"]!.GetValue<int>());
        Assert.Equal(0, entryB["SSkill"]!.GetValue<int>());

        // 4. Low-star element query on AvatarIdentifierV2 fast path (omitted id reaches element matching)
        var (_, _, _, mobFireFrame, mobWaterFrame, _) = BuildSyntheticIndexAndFrames();
        var mobScreen = BlitIntoFrame(1280, 720, mobFireFrame, 490, 120);
        BlitInPlace(mobScreen, mobWaterFrame, 490, 320);

        var lowstarFastTraverseCalls = 0;
        var ctxLowFast = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entryName, _, _) =>
            {
                if (entryName == "TraverseMatch")
                {
                    lowstarFastTraverseCalls++;
                    return new MaaRecognitionDetail(1, entryName, "Custom", false, null, "{}", [], []);
                }
                return null;
            }
        };
        var resLowFast = reco.Analyze(ctxLowFast, new MaaRecognitionParam(3, "GroupAvatarInfo", "GroupAvatarInfo",
            """{"name":"agent","element":"fire","slot_boxes":[[490,120,96,96],[490,320,96,96]]}""",
            mobScreen, default));
        Assert.True(resLowFast.Matched, "Low-star fast-path query with omitted id must match by element.");
        Assert.Equal(0, lowstarFastTraverseCalls, "Low-star fast-path query should not fall back to TraverseMatch.");
        var lowFastDetail = JsonNode.Parse(resLowFast.DetailJson)!.AsObject();
        var lowFastEntry = lowFastDetail["agent"]!["fire"]!["res_0"]!.AsObject();
        Assert.Equal(120, lowFastEntry["box"]!.AsArray()[1]!.GetValue<int>());

        // 5. Low-star + custom ROI fallback forwards name, element, roi without injecting default id: 2
        JsonObject? capturedLowParam = null;
        var ctxLowFallback = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entryName, _, overrideJson) =>
            {
                if (entryName == "TraverseMatch")
                {
                    var ov = JsonNode.Parse(overrideJson)!.AsObject();
                    capturedLowParam = ov["TraverseMatch"]!["recognition"]!["param"]!["custom_recognition_param"]!.AsObject();
                    return new MaaRecognitionDetail(1, entryName, "Custom", true, new MaaRect(490, 120, 96, 96),
                        """{"best":{"box":[490,120,96,96],"detail":{"path":"character/agent/fire/default/icon.png","name":"agent"}}}""", [], []);
                }
                return null;
            }
        };
        var resLowFallback = recoFallback.Analyze(ctxLowFallback, new MaaRecognitionParam(4, "GroupAvatarInfo", "GroupAvatarInfo",
            """{"name":"agent","element":"fire","roi":[100,120,400,300]}""",
            ScriptedWave2ActionContext.CreateFrame("blank_720p"), default));
        Assert.True(resLowFallback.Matched);
        Assert.NotNull(capturedLowParam);
        Assert.Equal("agent", capturedLowParam!["name"]!.GetValue<string>());
        Assert.Equal("fire", capturedLowParam["element"]!.GetValue<string>());
        Assert.False(capturedLowParam.ContainsKey("id"), "Low-star fallback must NOT inject default id: 2.");
        Assert.Equal(4, capturedLowParam["roi"]!.AsArray().Count);
        Assert.Equal(100, capturedLowParam["roi"]!.AsArray()[0]!.GetValue<int>());

        // 6. AR-only query skips AvatarIdentifierV2 character loop and forwards AR + roi without name/id
        JsonObject? capturedArParam = null;
        var ctxArOnly = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entryName, _, overrideJson) =>
            {
                if (entryName == "TraverseMatch")
                {
                    var ov = JsonNode.Parse(overrideJson)!.AsObject();
                    var p = ov["TraverseMatch"]!["recognition"]!["param"]!["custom_recognition_param"]!.AsObject();
                    if (capturedArParam is null)
                    {
                        capturedArParam = p;
                        return new MaaRecognitionDetail(1, entryName, "Custom", true, new MaaRect(490, 120, 96, 96),
                            """{"best":{"box":[490,120,96,96],"detail":{"path":"ar/ar_alpha.png","name":"ar_alpha"}}}""", [], []);
                    }
                    return new MaaRecognitionDetail(2, entryName, "Custom", true, new MaaRect(606, 114, 128, 124), "{}", [], []);
                }
                return null;
            }
        };
        var resArOnly = reco.Analyze(ctxArOnly, new MaaRecognitionParam(5, "GroupAvatarInfo", "GroupAvatarInfo",
            """{"AR":{"name":"ar_alpha"},"roi":[50,60,300,200],"slot_boxes":[[490,120,96,96]]}""",
            screen, default));
        Assert.True(resArOnly.Matched, "AR-only query must succeed via TraverseMatch without defaulting to kyouma/2.");
        Assert.NotNull(capturedArParam);
        Assert.False(capturedArParam!.ContainsKey("name"), "AR-only fallback must NOT inject default name.");
        Assert.False(capturedArParam.ContainsKey("id"), "AR-only fallback must NOT inject default id.");
        Assert.Equal("ar_alpha", capturedArParam["AR"]!["name"]!.GetValue<string>());
        Assert.Equal(50, capturedArParam["roi"]!.AsArray()[0]!.GetValue<int>());
        var arOnlyDetail = JsonNode.Parse(resArOnly.DetailJson)!.AsObject();
        Assert.True(arOnlyDetail.ContainsKey("ar_alpha"));

        // 7. String id "02" parses to 2 on fast path while preserving "02" key in output
        var resStrId = reco.Analyze(ctx, new MaaRecognitionParam(6, "GroupAvatarInfo", "GroupAvatarInfo",
            """{"name":"kyouma","id":"02","Level":70,"slot_boxes":[[490,120,96,96]]}""",
            screen, default));
        Assert.True(resStrId.Matched);
        var strIdDetail = JsonNode.Parse(resStrId.DetailJson)!.AsObject();
        Assert.True(strIdDetail["kyouma"]!.AsObject().ContainsKey("02"), "String id key '02' must be preserved in output.");

        // 8. Malformed JSON still falls back to BuildDefaultParamA (kyouma / 2)
        JsonObject? capturedMalformedParam = null;
        var ctxMalformed = new ScriptedWave2ActionContext
        {
            OnRunRecognition = (entryName, _, overrideJson) =>
            {
                if (entryName == "TraverseMatch")
                {
                    var ov = JsonNode.Parse(overrideJson)!.AsObject();
                    capturedMalformedParam = ov["TraverseMatch"]!["recognition"]!["param"]!["custom_recognition_param"]!.AsObject();
                    return new MaaRecognitionDetail(1, entryName, "Custom", true, new MaaRect(490, 120, 96, 96),
                        """{"best":{"box":[490,120,96,96],"detail":{"path":"character/kyouma/02/default/a.png"}}}""", [], []);
                }
                return null;
            }
        };
        var resMalformed = recoFallback.Analyze(ctxMalformed, new MaaRecognitionParam(7, "GroupAvatarInfo", "GroupAvatarInfo",
            "{bad json", ScriptedWave2ActionContext.CreateFrame("blank_720p"), default));
        Assert.True(resMalformed.Matched);
        Assert.NotNull(capturedMalformedParam);
        Assert.Equal("kyouma", capturedMalformedParam!["name"]!.GetValue<string>());
        Assert.Equal(2, capturedMalformedParam["id"]!.GetValue<int>());

        return Task.CompletedTask;
    }

    public static Task TestWave2BModuleAnd13HandlerCatalogAsync()
    {
        using var tmp = new TempDir();

        var (autoMode, autoSelected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("auto");
        Assert.Equal("auto", autoMode);
        Assert.Equal(17, autoSelected.Count);

        var (_, wave2bSelected) = NativeAgentCatalog.Default.ParseNativeHandlersMode("wave2b");
        Assert.Equal(2, wave2bSelected.Count);
        Assert.Equal("GroupAvatarInfo", wave2bSelected[0]);
        Assert.Equal("TraverseMatch", wave2bSelected[1]);

        var reg = NativeAgentCatalog.Default.CreateRegistry(tmp.Root, "auto");
        Assert.Equal(17, reg.Count);
        Assert.Equal(15, reg.RegisteredActionNames.Count);
        Assert.Equal(2, reg.RegisteredRecognitionNames.Count);
        Assert.True(reg.TryGetRecognition("TraverseMatch", out _));
        Assert.True(reg.TryGetRecognition("GroupAvatarInfo", out _));
        Assert.Contains("GroupAvatarInfo", reg.BuildSkipHandlersEnvValue());
        Assert.Contains("TraverseMatch", reg.BuildSkipHandlersEnvValue());

        var diag = NativeAgentCatalog.Default.BuildDiagnosticCheck(reg, "auto", tmp.Root);
        Assert.Equal("ok", diag.Status);
        Assert.Contains("actions=15, recognizers=2", diag.Message);
        Assert.Contains("modules=wave1,wave2,wave2b,wave3", diag.Message);

        // Verify C-ABI attachment & cleanup covers all 15 actions + 2 recognizers = 17 pins
        var regActions = new List<string>();
        var regRecos = new List<string>();
        var unregActions = new List<string>();
        var unregRecos = new List<string>();

        var binding = reg.AttachToResource(
            resourceHandle: new nint(0x2B2B),
            registerAction: (_, name, cb, arg) => { Assert.True(cb != nint.Zero && arg != nint.Zero); regActions.Add(name); return true; },
            unregisterAction: (_, name) => { unregActions.Add(name); return true; },
            registerRecognition: (_, name, cb, arg) => { Assert.True(cb != nint.Zero && arg != nint.Zero); regRecos.Add(name); return true; },
            unregisterRecognition: (_, name) => { unregRecos.Add(name); return true; });

        Assert.Equal(15, binding.RegisteredActionCount);
        Assert.Equal(2, binding.RegisteredRecognitionCount);
        Assert.Equal(17, binding.ActivePinCount);
        Assert.Equal(15, regActions.Count);
        Assert.Equal(2, regRecos.Count);

        binding.Dispose();
        Assert.Equal(0, binding.ActivePinCount);
        Assert.Equal(15, unregActions.Count);
        Assert.Equal(2, unregRecos.Count);

        return Task.CompletedTask;
    }

    // -----------------------------------------------------------------------
    // Synthetic test builders & helpers
    // -----------------------------------------------------------------------

    private static string ResolveMiniFixturePath()
    {
        var roots = new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        foreach (var start in roots)
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var candidate = Path.Combine(
                    dir.FullName, "tests", "Haa.Engine.NativeAgent.Tests", "Fixtures", "mini_avatar_descriptors_v2.npz");
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
        }
        return Path.Combine("tests", "Haa.Engine.NativeAgent.Tests", "Fixtures", "mini_avatar_descriptors_v2.npz");
    }

    private static float[] TransposeBack(float[] transposed, int rows, int cols)
    {
        var dst = new float[rows * cols];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < cols; c++)
                dst[r * cols + c] = transposed[c * rows + r];
        return dst;
    }

    private static string? ResolveLocalRealIndexPath()
    {
        var fromEnv = AvatarIndexV2.ResolveIndexPath();
        if (fromEnv is not null)
            return fromEnv;

        const string defaultSibling = @"D:\agywork\HAA-wt-exp-lite\assets\index\avatar_descriptors_v2.npz";
        return File.Exists(defaultSibling) ? defaultSibling : null;
    }

    private static (
        AvatarIndexV2 Index,
        MaaBgrFrame KyoumaFrame,
        MaaBgrFrame ShivaFrame,
        MaaBgrFrame MobFireFrame,
        MaaBgrFrame MobWaterFrame,
        MaaBgrFrame ArAlphaFrame) BuildSyntheticIndexAndFrames()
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

        // Build an orthonormal-like 8-D SVD basis directly from the 4 character vectors + 2 AR vectors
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

        // Chroma bank for group 2 (mobFire idx=2, mobWater idx=3) sampling 2x2 points inside the colored badge region (y=6..7, x=9..10)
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

        // Colorcheck masks for mobFire (idx 2) and mobWater (idx 3) on the 4 badge points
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
            sourcePath: "<synthetic>",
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

        return (index, kyouma, shiva, mobFire, mobWater, arAlpha);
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
                    case 0: // kyouma: warm diagonal stripes + bright center blob
                        r = 160 + 80 * Math.Sin(nx * 0.12 + ny * 0.08);
                        g = 90 + 60 * Math.Cos(nx * 0.07 - ny * 0.11);
                        b = 50 + 40 * Math.Sin((nx + ny) * 0.05);
                        break;
                    case 1: // shiva: cool checkerboard-wave
                        r = 45 + 35 * Math.Cos(ny * 0.15);
                        g = 130 + 70 * Math.Sin(nx * 0.18);
                        b = 180 + 65 * Math.Cos((nx - ny) * 0.10);
                        break;
                    case 2: // ar_alpha: concentric golden rings (scale-invariant normalized coords)
                        var dx2 = nx - 48.0;
                        var dy2 = ny - 48.0;
                        var rad = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
                        r = 175 + 70 * Math.Sin(rad * 0.25);
                        g = 140 + 70 * Math.Cos(rad * 0.20);
                        b = 60 + 40 * Math.Sin(nx * 0.09);
                        break;
                    default: // ar_beta: purple vertical gradient + horizontal bands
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
        // Shared high-contrast luminance + warm background so Y24+C8 cosine between fire and water is > 0.995
        // (id_margin < 0.01 -> forces Stage 3 local chroma patch RMS disambiguation!), while a small
        // localized colored emblem at x=[56..64], y=[38..46] (16x16 coords y=6..7, x=9..10) cleanly separates elements.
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

    private static MaaBgrFrame ScaleChromaFrame(MaaBgrFrame src, float gain)
    {
        var dst = new byte[src.Data.Length];
        for (var i = 0; i < src.Data.Length; i += 3)
        {
            double b = src.Data[i], g = src.Data[i + 1], r = src.Data[i + 2];
            var luma = 0.299 * r + 0.587 * g + 0.114 * b;
            dst[i] = (byte)Math.Clamp((int)Math.Round(luma + (b - luma) * gain), 0, 255);
            dst[i + 1] = (byte)Math.Clamp((int)Math.Round(luma + (g - luma) * gain), 0, 255);
            dst[i + 2] = (byte)Math.Clamp((int)Math.Round(luma + (r - luma) * gain), 0, 255);
        }
        return new MaaBgrFrame(dst, src.Width, src.Height, 3);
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

    private static MaaBgrFrame ReconstructBgrFromY24C8(ReadOnlySpan<byte> y24, ReadOnlySpan<sbyte> c8, int w, int h)
    {
        var data = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            var yy = Math.Min(23, y * 24 / h);
            var cy = Math.Min(7, y * 8 / h);
            for (var x = 0; x < w; x++)
            {
                var yx = Math.Min(23, x * 24 / w);
                var cx = Math.Min(7, x * 8 / w);
                float yv = y24[yy * 24 + yx];
                float cb = c8[cy * 8 + cx];
                float cr = c8[64 + cy * 8 + cx];

                var r = yv + 1.402f * cr;
                var g = yv - 0.344136f * cb - 0.714136f * cr;
                var b = yv + 1.772f * cb;

                var idx = (y * w + x) * 3;
                data[idx] = (byte)Math.Clamp((int)Math.Round(b), 0, 255);
                data[idx + 1] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
                data[idx + 2] = (byte)Math.Clamp((int)Math.Round(r), 0, 255);
            }
        }
        return new MaaBgrFrame(data, w, h, 3);
    }

    private static MaaBgrFrame ShiftFrame(MaaBgrFrame src, int dx, int dy)
    {
        var dst = new byte[src.Width * src.Height * 3];
        for (var y = 0; y < src.Height; y++)
        {
            var sy = Math.Clamp(y - dy, 0, src.Height - 1);
            for (var x = 0; x < src.Width; x++)
            {
                var sx = Math.Clamp(x - dx, 0, src.Width - 1);
                var s = (sy * src.Width + sx) * 3;
                var d = (y * src.Width + x) * 3;
                dst[d] = src.Data[s];
                dst[d + 1] = src.Data[s + 1];
                dst[d + 2] = src.Data[s + 2];
            }
        }
        return new MaaBgrFrame(dst, src.Width, src.Height, 3);
    }

    private static MaaBgrFrame DesaturateFrame(MaaBgrFrame src)
    {
        var dst = new byte[src.Data.Length];
        for (var i = 0; i < src.Data.Length; i += 3)
        {
            var gray = (byte)Math.Clamp((int)Math.Round(0.114 * src.Data[i] + 0.587 * src.Data[i + 1] + 0.299 * src.Data[i + 2]), 0, 255);
            dst[i] = gray;
            dst[i + 1] = gray;
            dst[i + 2] = gray;
        }
        return new MaaBgrFrame(dst, src.Width, src.Height, 3);
    }

    private static MaaBgrFrame BlendFrames(MaaBgrFrame a, MaaBgrFrame b, float alpha)
    {
        var dst = new byte[a.Data.Length];
        for (var i = 0; i < dst.Length; i++)
            dst[i] = (byte)Math.Clamp((int)Math.Round(a.Data[i] * (1.0f - alpha) + b.Data[i] * alpha), 0, 255);
        return new MaaBgrFrame(dst, a.Width, a.Height, 3);
    }

    private static MaaBgrFrame CreateNoiseFrame(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var dst = new byte[w * h * 3];
        rng.NextBytes(dst);
        return new MaaBgrFrame(dst, w, h, 3);
    }

    private static MaaBgrFrame BlitIntoFrame(int width, int height, MaaBgrFrame patch, int dstX, int dstY)
    {
        var frame = new MaaBgrFrame(new byte[width * height * 3], width, height, 3);
        BlitInPlace(frame, patch, dstX, dstY);
        return frame;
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

    private static byte[] BuildNpyBytes(string descr, int[] shape, byte[] payload)
    {
        var shapeStr = shape.Length == 1 ? $"({shape[0]},)" : $"({string.Join(", ", shape)})";
        var dict = $"{{'descr': '{descr}', 'fortran_order': False, 'shape': {shapeStr}, }}";
        var headerBytes = Encoding.Latin1.GetBytes(dict + "\n");
        var totalHeader = 10 + headerBytes.Length;
        var pad = (16 - (totalHeader % 16)) % 16;
        var fullHeaderLen = headerBytes.Length + pad;

        var buf = new byte[10 + fullHeaderLen + payload.Length];
        buf[0] = 0x93;
        buf[1] = (byte)'N';
        buf[2] = (byte)'U';
        buf[3] = (byte)'M';
        buf[4] = (byte)'P';
        buf[5] = (byte)'Y';
        buf[6] = 1;
        buf[7] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), (ushort)fullHeaderLen);
        Buffer.BlockCopy(headerBytes, 0, buf, 10, headerBytes.Length - 1);
        for (var i = 0; i < pad; i++)
            buf[10 + headerBytes.Length - 1 + i] = (byte)' ';
        buf[10 + fullHeaderLen - 1] = (byte)'\n';
        Buffer.BlockCopy(payload, 0, buf, 10 + fullHeaderLen, payload.Length);
        return buf;
    }

    private static byte[] Int16Bytes(params short[] vals)
    {
        var b = new byte[vals.Length * 2];
        for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(i * 2, 2), vals[i]);
        return b;
    }

    private static byte[] UInt16Bytes(params ushort[] vals)
    {
        var b = new byte[vals.Length * 2];
        for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i * 2, 2), vals[i]);
        return b;
    }

    private static byte[] Int32Bytes(params int[] vals)
    {
        var b = new byte[vals.Length * 4];
        for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(i * 4, 4), vals[i]);
        return b;
    }

    private static byte[] UInt32Bytes(params uint[] vals)
    {
        var b = new byte[vals.Length * 4];
        for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(i * 4, 4), vals[i]);
        return b;
    }

    private static byte[] Int64Bytes(params long[] vals)
    {
        var b = new byte[vals.Length * 8];
        for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(i * 8, 8), vals[i]);
        return b;
    }

    private static byte[] Int64BigEndianBytes(params long[] vals)
    {
        var b = new byte[vals.Length * 8];
        for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(i * 8, 8), vals[i]);
        return b;
    }

    private static byte[] Float32Bytes(params float[] vals)
    {
        var b = new byte[vals.Length * 4];
        for (var i = 0; i < vals.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(i * 4, 4), vals[i]);
        return b;
    }

    private static byte[] FixedStrBytes(int width, params string[] vals)
    {
        var b = new byte[vals.Length * width];
        for (var i = 0; i < vals.Length; i++)
        {
            var utf8 = Encoding.UTF8.GetBytes(vals[i]);
            Buffer.BlockCopy(utf8, 0, b, i * width, Math.Min(width, utf8.Length));
        }
        return b;
    }

    private static void WriteSyntheticNpz(
        string path,
        Action<Dictionary<string, (string Descr, int[] Shape, byte[] Payload)>>? mutate = null)
    {
        var arrs = new Dictionary<string, (string Descr, int[] Shape, byte[] Payload)>(StringComparer.Ordinal)
        {
            ["format_version"] = ("<i2", [1], Int16Bytes(2)),
            ["char_y24"] = ("|u1", [2, 576], new byte[2 * 576]),
            ["char_c8"] = ("|i1", [2, 128], new byte[2 * 128]),
            ["svd_basis"] = ("<f2", [704, 4], new byte[704 * 4 * 2]),
            ["ar_svd_basis"] = ("<f2", [704, 4], new byte[704 * 4 * 2]),
            ["char_proj"] = ("|i1", [2, 4], new byte[2 * 4]),
            ["char_proj_scale"] = ("<f4", [2], Float32Bytes(1.0f, 1.0f)),
            ["ar_proj"] = ("|i1", [1, 4], new byte[4]),
            ["ar_proj_scale"] = ("<f4", [1], Float32Bytes(1.0f)),
            ["char_name_vocab"] = ("|S8", [2], FixedStrBytes(8, "kyouma", "shiva")),
            ["char_name_idx"] = ("<u2", [2], UInt16Bytes(0, 1)),
            ["char_ids"] = ("<i2", [2], Int16Bytes(2, 1)),
            ["char_elem_vocab"] = ("|S6", [2], FixedStrBytes(6, "fire", "water")),
            ["char_elem_idx"] = ("|u1", [2], [0, 1]),
            ["char_skin_vocab"] = ("|S8", [1], FixedStrBytes(8, "default")),
            ["char_skin_idx"] = ("|u1", [2], [0, 0]),
            ["char_is_lowstar"] = ("|b1", [2], [0, 0]),
            ["char_templates"] = ("|S16", [2], FixedStrBytes(16, "a.png", "b.png")),
            ["char_group_ids"] = ("<i2", [2], Int16Bytes(0, 1)),
            ["char_family_ids"] = ("<i2", [2], Int16Bytes(0, 1)),
            ["char_identity_ids"] = ("<i2", [2], Int16Bytes(0, 1)),
            ["group_member_offsets"] = ("<i4", [3], Int32Bytes(0, 1, 2)),
            ["group_member_indices"] = ("<i4", [2], Int32Bytes(0, 1)),
            ["group_keys"] = ("|S8", [2], FixedStrBytes(8, "k:2", "s:1")),
            ["family_keys"] = ("|S8", [2], FixedStrBytes(8, "k:2", "s:1")),
            ["bank_group_ids"] = ("<i4", [0], []),
            ["bank_yx"] = ("|u1", [0, 8, 2], []),
            ["bank_n_pts"] = ("|u1", [0], []),
            ["bank_member_offsets"] = ("<i4", [1], Int32Bytes(0)),
            ["bank_member_char_idx"] = ("<i4", [0], []),
            ["bank_member_protos"] = ("|i1", [0, 8, 2], []),
            ["colorcheck_char_idx"] = ("<i4", [0], []),
            ["colorcheck_mask_bits"] = ("|u1", [0, 32], []),
            ["colorcheck_ref_energy"] = ("<f4", [0], []),
            ["ar_y24"] = ("|u1", [1, 576], new byte[576]),
            ["ar_c8"] = ("|i1", [1, 128], new byte[128]),
            ["ar_keys"] = ("|S8", [1], FixedStrBytes(8, "ar_test")),
            ["ar_templates"] = ("|S12", [1], FixedStrBytes(12, "ar/test.png"))
        };

        mutate?.Invoke(arrs);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (name, (descr, shape, payload)) in arrs)
        {
            var entry = zip.CreateEntry(name + ".npy", CompressionLevel.NoCompression);
            using var s = entry.Open();
            var bytes = BuildNpyBytes(descr, shape, payload);
            s.Write(bytes, 0, bytes.Length);
        }
    }

    public static Task TestAvatarIndexV2FlatBinaryMmapRoundTripAsync()
    {
        using var tmp = new TempDir();
        var npzPath = ResolveLocalRealIndexPath() ?? ResolveMiniFixturePath();
        using var original = AvatarIndexV2.Load(npzPath);
        Assert.False(original.IsMemoryMapped);

        var hbinDir = Path.Combine(tmp.Root, "assets", "index");
        Directory.CreateDirectory(hbinDir);
        var hbinPath = Path.Combine(hbinDir, NativeAssetLocator.AvatarIndexBinaryFileName);
        var fallbackNpzPath = Path.Combine(hbinDir, NativeAssetLocator.AvatarIndexFileName);
        File.Copy(npzPath, fallbackNpzPath);

        original.SaveFlatBinary(hbinPath);

        // Locator must prefer .hbin over .npz when both exist in the same directory.
        var resolved = new NativeAssetLocator(tmp.Root).ResolveAvatarIndexPath();
        Assert.Equal(Path.GetFullPath(hbinPath), resolved);

        // Load flat binary via MemoryMappedFile and compare latency + parity.
        var mmapLoadSw = Stopwatch.StartNew();
        var mmapIndex = AvatarIndexV2.LoadFlatBinary(hbinPath);
        mmapLoadSw.Stop();
        Assert.True(mmapIndex.IsMemoryMapped, "Expected LoadFlatBinary to return a memory-mapped index.");
        Assert.Equal(original.CharCount, mmapIndex.CharCount);
        Assert.Equal(original.ArCount, mmapIndex.ArCount);
        Assert.Equal(original.CharSvdDim, mmapIndex.CharSvdDim);
        Assert.Equal(original.ArSvdDim, mmapIndex.ArSvdDim);
        Assert.Equal(original.BankByGroup.Count, mmapIndex.BankByGroup.Count);

        var highIdx = 0;
        for (var i = 0; i < original.CharCount; i++)
        {
            if (!original.CharIsLowstar[i]) { highIdx = i; break; }
        }
        var crop = ReconstructBgrFromY24C8(
            original.CharY24Span.Slice(highIdx * 576, 576),
            original.CharC8Span.Slice(highIdx * 128, 128),
            96, 96);

        var hitOrig = AvatarIdentifierV2.IdentifyAvatar(crop, original);
        var hitMmap = AvatarIdentifierV2.IdentifyAvatar(crop, mmapIndex);
        Assert.Equal(hitOrig.Matched, hitMmap.Matched);
        Assert.Equal(hitOrig.CharacterName, hitMmap.CharacterName);
        Assert.Equal(hitOrig.CharacterId, hitMmap.CharacterId);
        Assert.True(MathF.Abs(hitOrig.Score - hitMmap.Score) < 1e-6f, $"Score mismatch: orig={hitOrig.Score}, mmap={hitMmap.Score}");

        if (original.ArCount > 0)
        {
            var arCrop = ReconstructBgrFromY24C8(
                original.ArY24Span.Slice(0, 576),
                original.ArC8Span.Slice(0, 128),
                96, 96);
            var arOrig = AvatarIdentifierV2.IdentifyAr(arCrop, original);
            var arMmap = AvatarIdentifierV2.IdentifyAr(arCrop, mmapIndex);
            Assert.Equal(arOrig.Matched, arMmap.Matched);
            Assert.Equal(arOrig.ArKey, arMmap.ArKey);
            Assert.True(MathF.Abs(arOrig.Score - arMmap.Score) < 1e-6f, $"AR score mismatch: orig={arOrig.Score}, mmap={arMmap.Score}");
        }

        Console.WriteLine($"  [MMAP] AvatarIndexV2 .hbin load ({mmapIndex.CharCount} chars, {mmapIndex.ArCount} ARs, size={new FileInfo(hbinPath).Length} B): {mmapLoadSw.Elapsed.TotalMilliseconds:F2} ms");

        // Fail-closed on corrupt/truncated flat binary.
        var badPath = Path.Combine(tmp.Root, "corrupt.hbin");
        File.WriteAllBytes(badPath, [0x48, 0x41, 0x41, 0x56, 0x32, 0x42, 0x30, 0x31, 0x00, 0x00]);
        var threw = false;
        try { using var _ = AvatarIndexV2.Load(badPath); } catch (InvalidDataException) { threw = true; }
        Assert.True(threw, "Expected InvalidDataException for truncated .hbin.");

        // After Dispose(), mapped span access must fail closed with ObjectDisposedException.
        mmapIndex.Dispose();
        var disposedThrew = false;
        try { _ = mmapIndex.CharY24Span; } catch (ObjectDisposedException) { disposedThrew = true; }
        Assert.True(disposedThrew, "Expected ObjectDisposedException after Dispose().");

        return Task.CompletedTask;
    }
}
