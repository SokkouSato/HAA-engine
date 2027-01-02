using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Vision;

public sealed record AvatarIdentifyResult(
    bool Matched,
    string? CharacterName,
    int CharacterId,
    string? Element,
    bool ElementUnknown,
    string MatchMode,
    float Score,
    float Margin,
    string? Skin,
    string? Template,
    bool IsLowstar,
    string Reason);

public sealed record ArIdentifyResult(
    bool Matched,
    string? ArKey,
    float Score,
    float Margin,
    string? Template);

/// <summary>
/// Pure C# zero-NumPy/OpenBLAS SIMD avatar &amp; AR identifier with exact algorithmic parity
/// to avatar_identifier.py v2 (Y24C8 + SVD-48 coarse + 11 alignment variants + 89-group local chroma
/// + low-star color trust guard). Fully NativeAOT-clean.
/// </summary>
public static class AvatarIdentifierV2
{
    public const float MinScore = 0.90f;
    public const float MinMargin = 0.01f;
    public const float RelaxedMinScore = 0.85f;
    public const float RelaxedMinMargin = 0.08f;
    public const float ChromaMaxRms = 24.0f;
    public const float ChromaMaxRatio = 0.70f;
    public const float ChromaMinGap = 2.0f;
    public const float MinMeanChromaSq = 4.0f;
    public const float ColorGainMin = 0.70f;
    public const float ColorGainMax = 1.35f;

    private const float Inv576 = 1.0f / 576.0f;

    private static readonly float[] CharMask24Flat;
    private static readonly float[] CharMask24MeanW;
    private static readonly float[] CharMask8Flat;
    private static readonly float[] CharMask8Scaled;
    private static readonly float[] CharMaskC8Scaled;
    private static readonly bool[] CharMask16;
    private static readonly int CharMask16Count;

    public const int BilinearKernelCacheCapacity = 256;
    private const int MaxStackChromaPoints = 256;

    private sealed class BilinearKernel(int srcLen, int dstLen, float[] compactWeights, int[] rowOffsets, int[] starts, int[] ends)
    {
        public int SrcLen { get; } = srcLen;
        public int DstLen { get; } = dstLen;
        public float[] CompactWeights { get; } = compactWeights;
        public int[] RowOffsets { get; } = rowOffsets;
        public int[] Starts { get; } = starts;
        public int[] Ends { get; } = ends;
    }

    private static readonly object BilinearKernelCacheLock = new();
    private static readonly Dictionary<(int Src, int Dst), LinkedListNode<((int Src, int Dst) Key, BilinearKernel Kernel)>> BilinearKernelMap = new();
    private static readonly LinkedList<((int Src, int Dst) Key, BilinearKernel Kernel)> BilinearKernelLru = new();

    public static int BilinearKernelCacheCount
    {
        get
        {
            lock (BilinearKernelCacheLock)
                return BilinearKernelMap.Count;
        }
    }

    static AvatarIdentifierV2()
    {
        CharMask24Flat = new float[576];
        var m24Sum = 0.0f;
        for (var y = 0; y < 24; y++)
        {
            for (var x = 0; x < 24; x++)
            {
                var keep = y >= 2 && y < 22 && x >= 2 && x < 22 &&
                           !(y < 9 && x < 8) &&
                           !(y >= 19 && x >= 10);
                var val = keep ? 1.0f : 0.0f;
                CharMask24Flat[y * 24 + x] = val;
                m24Sum += val;
            }
        }

        CharMask24MeanW = new float[576];
        for (var i = 0; i < 576; i++)
            CharMask24MeanW[i] = CharMask24Flat[i] / m24Sum;

        CharMask8Flat = new float[64];
        CharMask8Scaled = new float[64];
        CharMaskC8Scaled = new float[128];
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var keep = !(y < 3 && x < 3) && !(y >= 6 && x >= 3);
                var val = keep ? 1.0f : 0.0f;
                var idx = y * 8 + x;
                CharMask8Flat[idx] = val;
                CharMask8Scaled[idx] = val * 3.0f;
                CharMaskC8Scaled[idx] = val * 3.0f;
                CharMaskC8Scaled[64 + idx] = val * 3.0f;
            }
        }

        CharMask16 = new bool[256];
        var m16Count = 0;
        for (var y = 0; y < 16; y++)
        {
            for (var x = 0; x < 16; x++)
            {
                var keep = y > 0 && y < 15 && x > 0 && x < 15 &&
                           !(y < 6 && x < 6) &&
                           !(y >= 12 && x >= 6);
                CharMask16[y * 16 + x] = keep;
                if (keep) m16Count++;
            }
        }
        CharMask16Count = m16Count;
    }

    public static AvatarIdentifyResult IdentifyAvatar(
        MaaBgrFrame crop,
        AvatarIndexV2? index,
        string elementHint = "",
        bool bgrOrder = true,
        bool[]? excludedMask = null)
    {
        _ = elementHint;
        if (crop is null || crop.Channels < 3 || crop.Height < 8 || crop.Width < 8)
            return Rejected("invalid_crop");

        return IdentifyAvatarRegion(crop, new MaaRect(0, 0, crop.Width, crop.Height), index, elementHint, bgrOrder, excludedMask);
    }

    public static AvatarIdentifyResult IdentifyAvatarRegion(
        MaaBgrFrame frame,
        MaaRect region,
        AvatarIndexV2? index,
        string elementHint = "",
        bool bgrOrder = true,
        bool[]? excludedMask = null)
    {
        _ = elementHint;
        if (frame is null || frame.Channels < 3)
            return Rejected("invalid_crop");

        var rx = Math.Clamp(region.X, 0, frame.Width);
        var ry = Math.Clamp(region.Y, 0, frame.Height);
        var rw = Math.Clamp(region.Width, 0, frame.Width - rx);
        var rh = Math.Clamp(region.Height, 0, frame.Height - ry);
        if (rw < 8 || rh < 8)
            return Rejected("invalid_crop");

        if (index is null)
            return Rejected("no_index");

        using var _lease = index.EnterReadLease();
        if (index.CharCount == 0)
            return Rejected("no_index");

        var nTotal = index.CharCount;
        var kPool = Math.Min(64, nTotal);
        if (kPool <= 0)
            return Rejected("empty_bank");

        var feats = ArrayPool<float>.Shared.Rent(11 * AvatarIndexV2.FeatureDim);
        var approx = ArrayPool<float>.Shared.Rent(nTotal);
        try
        {
            Extract11VariantsRegion(frame, rx, ry, rw, rh, bgrOrder, masked: true, feats);
            var qCenter = feats.AsSpan(4 * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);

            // Stage 1A: Compact SVD coarse scan across full bank -> Top-64 pool
            ComputeCoarseSvdScores(index.CharProjScaledSpan, index.SvdBasisTSpan, nTotal, index.CharSvdDim, qCenter, approx);
            if (excludedMask is not null)
            {
                var limit = Math.Min(nTotal, excludedMask.Length);
                for (var i = 0; i < limit; i++)
                {
                    if (excludedMask[i])
                        approx[i] = -2.0f;
                }
            }

            Span<int> poolIdx = stackalloc int[65];
            var poolCount = SelectTopKValid(approx.AsSpan(0, nTotal), kPool, -1.5f, poolIdx);
            if (poolCount == 0)
                return Rejected("empty_shortlist");

            // Guarantee inter-family presence in the coarse pool
            var familyIds = index.CharFamilyIds;
            var groupIds = index.CharGroupIds;
            var identityIds = index.CharIdentityIds;
            var gmOffsets = index.GroupMemberOffsets;
            var gmIndices = index.GroupMemberIndices;

            var leadApproxIdx = poolIdx[0];
            var leadApproxScore = approx[leadApproxIdx];
            for (var i = 1; i < poolCount; i++)
            {
                var idx = poolIdx[i];
                if (approx[idx] > leadApproxScore)
                {
                    leadApproxScore = approx[idx];
                    leadApproxIdx = idx;
                }
            }
            var leadApproxFam = familyIds[leadApproxIdx];
            var allSameFamily = true;
            for (var i = 0; i < poolCount; i++)
            {
                if (familyIds[poolIdx[i]] != leadApproxFam)
                {
                    allSameFamily = false;
                    break;
                }
            }
            if (allSameFamily)
            {
                var rivalIdx = FindBestRivalByFamily(approx.AsSpan(0, nTotal), familyIds, leadApproxFam);
                if (rivalIdx >= 0 && approx[rivalIdx] > -1.5f)
                    poolIdx[poolCount++] = rivalIdx;
            }

            // Stage 1B: On-demand exact 704-D decode ONLY on <= 65 coarse rows -> exact Top-4 groups
            var poolVecs = ArrayPool<float>.Shared.Rent(poolCount * AvatarIndexV2.FeatureDim);
            try
            {
                Span<float> exactPool = stackalloc float[poolCount];
                Span<int> orderLocal = stackalloc int[poolCount];
                for (var loc = 0; loc < poolCount; loc++)
                {
                    var globalIdx = poolIdx[loc];
                    var dst = poolVecs.AsSpan(loc * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);
                    DecodeY24C8Row(
                        index.CharY24Span.Slice(globalIdx * AvatarIndexV2.Y24Dim, AvatarIndexV2.Y24Dim),
                        index.CharC8Span.Slice(globalIdx * AvatarIndexV2.C8Dim, AvatarIndexV2.C8Dim),
                        masked: true,
                        dst);
                    exactPool[loc] = DotSimd(dst, qCenter);
                    orderLocal[loc] = loc;
                }

                SortIndicesDesc(orderLocal, exactPool);

                Span<int> selectedGroups = stackalloc int[5];
                var selectedGroupCount = 0;
                for (var i = 0; i < poolCount && selectedGroupCount < 4; i++)
                {
                    var gid = (int)groupIds[poolIdx[orderLocal[i]]];
                    if (!Contains(selectedGroups[..selectedGroupCount], gid))
                        selectedGroups[selectedGroupCount++] = gid;
                }

                if (selectedGroupCount < 4)
                {
                    // Fallback scan of remaining rows by descending approx score
                    var fullOrder = ArrayPool<int>.Shared.Rent(nTotal);
                    try
                    {
                        for (var i = 0; i < nTotal; i++) fullOrder[i] = i;
                        Array.Sort(fullOrder, 0, nTotal, Comparer<int>.Create((a, b) => approx[b].CompareTo(approx[a])));
                        for (var i = 0; i < nTotal && selectedGroupCount < 4; i++)
                        {
                            var j = fullOrder[i];
                            if (approx[j] <= -1.5f)
                                break;
                            var gid = (int)groupIds[j];
                            if (!Contains(selectedGroups[..selectedGroupCount], gid))
                                selectedGroups[selectedGroupCount++] = gid;
                        }
                    }
                    finally
                    {
                        ArrayPool<int>.Shared.Return(fullOrder);
                    }
                }

                if (selectedGroupCount == 0)
                    return Rejected("empty_shortlist");

                var candList = ArrayPool<int>.Shared.Rent(nTotal);
                var candCount = 0;
                try
                {
                    for (var g = 0; g < selectedGroupCount; g++)
                    {
                        var gid = selectedGroups[g];
                        var s0 = gmOffsets[gid];
                        var s1 = gmOffsets[gid + 1];
                        for (var p = s0; p < s1 && candCount < nTotal; p++)
                        {
                            var m = gmIndices[p];
                            if (excludedMask is null || !excludedMask[m])
                                candList[candCount++] = m;
                        }
                    }

                    if (candCount == 0)
                        return Rejected("empty_shortlist");

                    // Force at least one rival from a different family
                    var leadFamily = familyIds[candList[0]];
                    var candAllSameFamily = true;
                    for (var i = 1; i < candCount; i++)
                    {
                        if (familyIds[candList[i]] != leadFamily)
                        {
                            candAllSameFamily = false;
                            break;
                        }
                    }
                    if (candAllSameFamily)
                    {
                        var rivalIdx = FindBestRivalByFamily(approx.AsSpan(0, nTotal), familyIds, leadFamily);
                        if (rivalIdx >= 0 && approx[rivalIdx] > -1.5f)
                        {
                            var rivalGid = (int)groupIds[rivalIdx];
                            if (!Contains(selectedGroups[..selectedGroupCount], rivalGid))
                            {
                                var s0 = gmOffsets[rivalGid];
                                var s1 = gmOffsets[rivalGid + 1];
                                for (var p = s0; p < s1 && candCount < nTotal; p++)
                                {
                                    var m = gmIndices[p];
                                    if (excludedMask is null || !excludedMask[m])
                                        candList[candCount++] = m;
                                }
                            }
                        }
                    }

                    var candVecs = ArrayPool<float>.Shared.Rent(candCount * AvatarIndexV2.FeatureDim);
                    var peaks = ArrayPool<float>.Shared.Rent(candCount);
                    var whichAlign = ArrayPool<int>.Shared.Rent(candCount);
                    try
                    {
                        // Reuse already-decoded pool_vecs and decode only missing group members
                        for (var ci = 0; ci < candCount; ci++)
                        {
                            var globalI = candList[ci];
                            var dst = candVecs.AsSpan(ci * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);
                            var foundLoc = -1;
                            for (var loc = 0; loc < poolCount; loc++)
                            {
                                if (poolIdx[loc] == globalI)
                                {
                                    foundLoc = loc;
                                    break;
                                }
                            }
                            if (foundLoc >= 0)
                            {
                                poolVecs.AsSpan(foundLoc * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim).CopyTo(dst);
                            }
                            else
                            {
                                DecodeY24C8Row(
                                    index.CharY24Span.Slice(globalI * AvatarIndexV2.Y24Dim, AvatarIndexV2.Y24Dim),
                                    index.CharC8Span.Slice(globalI * AvatarIndexV2.C8Dim, AvatarIndexV2.C8Dim),
                                    masked: true,
                                    dst);
                            }
                        }

                        // Stage 2: Exact 11-alignment rerank on shortlisted templates
                        var bestPos = 0;
                        var bestScore = float.NegativeInfinity;
                        for (var ci = 0; ci < candCount; ci++)
                        {
                            var candVec = candVecs.AsSpan(ci * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);
                            var peak = float.NegativeInfinity;
                            var bestA = 0;
                            for (var a = 0; a < 11; a++)
                            {
                                var q = feats.AsSpan(a * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);
                                var s = DotSimd(q, candVec);
                                if (s > peak)
                                {
                                    peak = s;
                                    bestA = a;
                                }
                            }
                            peaks[ci] = peak;
                            whichAlign[ci] = bestA;
                            if (peak > bestScore)
                            {
                                bestScore = peak;
                                bestPos = ci;
                            }
                        }

                        var bestIdx = candList[bestPos];
                        var bestAlign = whichAlign[bestPos];
                        var bestGid = (int)groupIds[bestIdx];
                        var bestFid = familyIds[bestIdx];

                        var rivalFamilyScore = -1.0f;
                        for (var ci = 0; ci < candCount; ci++)
                        {
                            if (familyIds[candList[ci]] != bestFid && peaks[ci] > rivalFamilyScore)
                                rivalFamilyScore = peaks[ci];
                        }
                        var familyMargin = bestScore - rivalFamilyScore;

                        var passStrict = bestScore >= MinScore && familyMargin >= MinMargin;
                        var passRelaxed = bestScore >= RelaxedMinScore && familyMargin >= RelaxedMinMargin;
                        if (!(passStrict || passRelaxed))
                        {
                            var reason = bestScore >= MinScore ? "coarse_margin" : "coarse_low";
                            return Rejected(reason, bestScore, familyMargin);
                        }

                        // High-star fast path: family == card identity, direct match!
                        if (!index.CharIsLowstar[bestIdx])
                        {
                            var elem = index.GetCharElement(bestIdx);
                            return new AvatarIdentifyResult(
                                Matched: true,
                                CharacterName: index.GetCharName(bestIdx),
                                CharacterId: index.CharIds[bestIdx],
                                Element: string.IsNullOrEmpty(elem) ? null : elem,
                                ElementUnknown: false,
                                MatchMode: "direct",
                                Score: bestScore,
                                Margin: familyMargin,
                                Skin: index.GetCharSkin(bestIdx),
                                Template: index.CharTemplates[bestIdx],
                                IsLowstar: false,
                                Reason: "direct");
                        }

                        // Low-star mob: family is confirmed; disambiguate element & validate color trust
                        var bestIdKey = identityIds[bestIdx];
                        var rivalIdScore = -1.0f;
                        for (var ci = 0; ci < candCount; ci++)
                        {
                            if (identityIds[candList[ci]] != bestIdKey && peaks[ci] > rivalIdScore)
                                rivalIdScore = peaks[ci];
                        }
                        var idMargin = bestScore - rivalIdScore;

                        int tentativeIdx;
                        string tentativeMode;
                        var rgbLen = checked(rw * rh * 3);
                        float[]? rgbBuf = null;

                        try
                        {
                            if (idMargin >= MinMargin)
                            {
                                tentativeIdx = bestIdx;
                                tentativeMode = "direct";
                            }
                            else
                            {
                                // Check cross-skin conflict outside best_gid without heap-allocating a HashSet
                                var s0 = gmOffsets[bestGid];
                                var s1 = gmOffsets[bestGid + 1];

                                for (var ci = 0; ci < candCount; ci++)
                                {
                                    var j = candList[ci];
                                    if (groupIds[j] != bestGid &&
                                        identityIds[j] != bestIdKey &&
                                        (bestScore - peaks[ci]) < MinMargin &&
                                        !GroupContainsIdentity(gmIndices, s0, s1, identityIds, excludedMask, identityIds[j]))
                                    {
                                        return FamilyOnly(index, bestIdx, bestScore, familyMargin, "skin_conflict");
                                    }
                                }

                                // Stage 3: Local chroma patch RMS disambiguation (89 low-star banks)
                                if (!index.BankByGroup.TryGetValue(bestGid, out var bank))
                                    return FamilyOnly(index, bestIdx, bestScore, familyMargin, "no_bank");

                                int[]? rentedValidMembers = null;
                                Span<int> validMembers = bank.MemberCount <= 64
                                    ? stackalloc int[bank.MemberCount]
                                    : (rentedValidMembers = ArrayPool<int>.Shared.Rent(bank.MemberCount)).AsSpan(0, bank.MemberCount);
                                try
                                {
                                    var validMemberCount = 0;
                                    for (var mi = 0; mi < bank.MemberCount; mi++)
                                    {
                                        var charIdx = bank.MemberCharIndices[mi];
                                        if (excludedMask is null || !excludedMask[charIdx])
                                            validMembers[validMemberCount++] = mi;
                                    }
                                    if (validMemberCount < 2)
                                        return FamilyOnly(index, bestIdx, bestScore, familyMargin, "no_bank");

                                    rgbBuf = ArrayPool<float>.Shared.Rent(rgbLen);
                                    FillRgbFloatRegion(frame, rx, ry, rw, rh, bgrOrder, rgbBuf.AsSpan(0, rgbLen));
                                    var (alignedRgb, alignedW, alignedH, rentedAligned) = ApplyAlignmentRgbPooled(rgbBuf, rw, rh, bestAlign);
                                    Span<float> c16 = stackalloc float[16 * 16 * 2];
                                    try
                                    {
                                        ExtractChroma16Rgb(alignedRgb.AsSpan(0, checked(alignedW * alignedH * 3)), alignedW, alignedH, c16);
                                    }
                                    finally
                                    {
                                        if (rentedAligned is not null)
                                            ArrayPool<float>.Shared.Return(rentedAligned);
                                    }

                                    var nPts = bank.PointCount;
                                    if (nPts <= 0)
                                        return FamilyOnly(index, bestIdx, bestScore, familyMargin, "no_bank");

                                    float[]? rentedZPts = null;
                                    Span<float> zPts = nPts <= MaxStackChromaPoints
                                        ? stackalloc float[nPts * 2]
                                        : (rentedZPts = ArrayPool<float>.Shared.Rent(checked(nPts * 2))).AsSpan(0, nPts * 2);
                                    int bestMemberLocal;
                                    float bestDist1;
                                    float bestDist2;
                                    try
                                    {
                                        for (var p = 0; p < nPts; p++)
                                        {
                                            var idx16 = (bank.Ys[p] * 16 + bank.Xs[p]) * 2;
                                            zPts[p * 2] = c16[idx16];
                                            zPts[p * 2 + 1] = c16[idx16 + 1];
                                        }

                                        bestDist1 = float.PositiveInfinity;
                                        bestDist2 = float.PositiveInfinity;
                                        bestMemberLocal = -1;
                                        var invDenom = 1.0f / (nPts * 2);

                                        for (var vi = 0; vi < validMemberCount; vi++)
                                        {
                                            var mi = validMembers[vi];
                                            var protoBase = mi * nPts * 2;
                                            var sumSq = 0.0f;
                                            for (var k = 0; k < nPts * 2; k++)
                                            {
                                                var diff = bank.MemberProtos[protoBase + k] - zPts[k];
                                                sumSq += diff * diff;
                                            }
                                            var rms = MathF.Sqrt(sumSq * invDenom);
                                            if (rms < bestDist1)
                                            {
                                                bestDist2 = bestDist1;
                                                bestDist1 = rms;
                                                bestMemberLocal = mi;
                                            }
                                            else if (rms < bestDist2)
                                            {
                                                bestDist2 = rms;
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        if (rentedZPts is not null)
                                            ArrayPool<float>.Shared.Return(rentedZPts);
                                    }

                                    if (bestMemberLocal < 0 ||
                                        bestDist1 > ChromaMaxRms ||
                                        bestDist1 > ChromaMaxRatio * bestDist2 ||
                                        (bestDist2 - bestDist1) < ChromaMinGap)
                                    {
                                        return FamilyOnly(index, bestIdx, bestScore, familyMargin, "chroma_weak");
                                    }

                                    tentativeIdx = bank.MemberCharIndices[bestMemberLocal];
                                    tentativeMode = "chroma_patch";
                                }
                                finally
                                {
                                    if (rentedValidMembers is not null)
                                        ArrayPool<int>.Shared.Return(rentedValidMembers);
                                }
                            }

                            // Color gain & chroma presence guard
                            if (rgbBuf is null)
                            {
                                rgbBuf = ArrayPool<float>.Shared.Rent(rgbLen);
                                FillRgbFloatRegion(frame, rx, ry, rw, rh, bgrOrder, rgbBuf.AsSpan(0, rgbLen));
                            }
                            var (okColor, colorReason) = CheckLowstarColorTrust(rgbBuf.AsSpan(0, rgbLen), rw, rh, index, tentativeIdx);
                            if (!okColor)
                                return FamilyOnly(index, bestIdx, bestScore, familyMargin, colorReason);

                            var finalElem = index.GetCharElement(tentativeIdx);
                            return new AvatarIdentifyResult(
                                Matched: true,
                                CharacterName: index.GetCharName(tentativeIdx),
                                CharacterId: index.CharIds[tentativeIdx],
                                Element: string.IsNullOrEmpty(finalElem) ? null : finalElem,
                                ElementUnknown: false,
                                MatchMode: tentativeMode,
                                Score: bestScore,
                                Margin: familyMargin,
                                Skin: index.GetCharSkin(tentativeIdx),
                                Template: index.CharTemplates[tentativeIdx],
                                IsLowstar: true,
                                Reason: tentativeMode == "direct" ? "direct" : "patch");
                        }
                        finally
                        {
                            if (rgbBuf is not null)
                                ArrayPool<float>.Shared.Return(rgbBuf);
                        }
                    }
                    finally
                    {
                        ArrayPool<float>.Shared.Return(candVecs);
                        ArrayPool<float>.Shared.Return(peaks);
                        ArrayPool<int>.Shared.Return(whichAlign);
                    }
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(candList);
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(poolVecs);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(feats);
            ArrayPool<float>.Shared.Return(approx);
        }
    }

    public static ArIdentifyResult IdentifyAr(
        MaaBgrFrame crop,
        AvatarIndexV2? index,
        bool bgrOrder = true,
        bool[]? excludedMask = null)
    {
        if (crop is null || crop.Channels < 3 || crop.Height < 8 || crop.Width < 8)
            return new ArIdentifyResult(false, null, 0f, 0f, null);

        return IdentifyArRegion(crop, new MaaRect(0, 0, crop.Width, crop.Height), index, bgrOrder, excludedMask);
    }

    public static ArIdentifyResult IdentifyArRegion(
        MaaBgrFrame frame,
        MaaRect region,
        AvatarIndexV2? index,
        bool bgrOrder = true,
        bool[]? excludedMask = null)
    {
        if (frame is null || frame.Channels < 3)
            return new ArIdentifyResult(false, null, 0f, 0f, null);

        var rx = Math.Clamp(region.X, 0, frame.Width);
        var ry = Math.Clamp(region.Y, 0, frame.Height);
        var rw = Math.Clamp(region.Width, 0, frame.Width - rx);
        var rh = Math.Clamp(region.Height, 0, frame.Height - ry);
        if (rw < 8 || rh < 8 || index is null)
            return new ArIdentifyResult(false, null, 0f, 0f, null);

        using var _lease = index.EnterReadLease();
        if (index.ArCount == 0)
            return new ArIdentifyResult(false, null, 0f, 0f, null);

        var nAr = index.ArCount;
        var kPool = Math.Min(32, nAr);
        if (kPool <= 0)
            return new ArIdentifyResult(false, null, 0f, 0f, null);

        var feats = ArrayPool<float>.Shared.Rent(11 * AvatarIndexV2.FeatureDim);
        var approx = ArrayPool<float>.Shared.Rent(nAr);
        try
        {
            Extract11VariantsRegion(frame, rx, ry, rw, rh, bgrOrder, masked: false, feats);
            var qCenter = feats.AsSpan(4 * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);

            ComputeCoarseSvdScores(index.ArProjScaledSpan, index.ArSvdBasisTSpan, nAr, index.ArSvdDim, qCenter, approx);
            if (excludedMask is not null)
            {
                var limit = Math.Min(nAr, excludedMask.Length);
                for (var i = 0; i < limit; i++)
                {
                    if (excludedMask[i])
                        approx[i] = -2.0f;
                }
            }

            Span<int> poolIdx = stackalloc int[32];
            var poolCount = SelectTopKValid(approx.AsSpan(0, nAr), kPool, -1.5f, poolIdx);
            if (poolCount == 0)
                return new ArIdentifyResult(false, null, 0f, 0f, null);

            var poolVecs = ArrayPool<float>.Shared.Rent(poolCount * AvatarIndexV2.FeatureDim);
            try
            {
                Span<float> exactCenter = stackalloc float[poolCount];
                Span<int> order = stackalloc int[poolCount];
                for (var loc = 0; loc < poolCount; loc++)
                {
                    var gi = poolIdx[loc];
                    var dst = poolVecs.AsSpan(loc * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);
                    DecodeY24C8Row(
                        index.ArY24Span.Slice(gi * AvatarIndexV2.Y24Dim, AvatarIndexV2.Y24Dim),
                        index.ArC8Span.Slice(gi * AvatarIndexV2.C8Dim, AvatarIndexV2.C8Dim),
                        masked: false,
                        dst);
                    exactCenter[loc] = DotSimd(dst, qCenter);
                    order[loc] = loc;
                }

                SortIndicesDesc(order, exactCenter);
                var kTop = Math.Min(6, poolCount);

                Span<float> peaks = stackalloc float[kTop];
                Span<int> topOrder = stackalloc int[kTop];
                for (var i = 0; i < kTop; i++)
                {
                    var loc = order[i];
                    var candVec = poolVecs.AsSpan(loc * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);
                    var peak = float.NegativeInfinity;
                    for (var a = 0; a < 11; a++)
                    {
                        var q = feats.AsSpan(a * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim);
                        var s = DotSimd(q, candVec);
                        if (s > peak)
                            peak = s;
                    }
                    peaks[i] = peak;
                    topOrder[i] = i;
                }

                SortIndicesDesc(topOrder, peaks);
                var bestSlot = topOrder[0];
                var bestIdx = poolIdx[order[bestSlot]];
                var bestScore = peaks[bestSlot];
                var secondScore = kTop > 1 ? peaks[topOrder[1]] : -1.0f;
                var margin = bestScore - secondScore;

                if (bestScore < MinScore || margin < MinMargin)
                    return new ArIdentifyResult(false, null, bestScore, margin, null);

                return new ArIdentifyResult(
                    Matched: true,
                    ArKey: index.ArKeys[bestIdx],
                    Score: bestScore,
                    Margin: margin,
                    Template: index.ArTemplates[bestIdx]);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(poolVecs);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(feats);
            ArrayPool<float>.Shared.Return(approx);
        }
    }

    /// <summary>
    /// Verifies a FeatureMatch hit's inner portrait against the v2 descriptor index.
    /// Rejects border-only SIFT false positives; fails open (returns true) on synthetic frames or when index is absent.
    /// </summary>
    public static bool VerifyCharacterPortrait(
        MaaBgrFrame? image,
        MaaRect box,
        string? expectedName,
        int expectedId = 0,
        string? expectedElement = null,
        AvatarIndexV2? index = null)
    {
        if (image is null || image.Channels < 3 || index is null)
            return true;

        using var _lease = index.EnterReadLease();
        if (index.CharCount == 0)
            return true;

        var name = (expectedName ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name))
            return true;

        var x = Math.Clamp(box.X, 0, image.Width);
        var y = Math.Clamp(box.Y, 0, image.Height);
        var w = Math.Clamp(box.Width, 0, image.Width - x);
        var h = Math.Clamp(box.Height, 0, image.Height - y);
        if (w < 28 || h < 28)
            return true;

        if (ComputeRegionStdDev(image, x, y, w, h) < 8.0)
            return true;

        var nameMatches = new HashSet<ushort>();
        for (ushort vi = 0; vi < index.CharNameVocab.Length; vi++)
        {
            if (string.Equals(index.CharNameVocab[vi], name, StringComparison.OrdinalIgnoreCase))
                nameMatches.Add(vi);
        }
        if (nameMatches.Count == 0)
            return true;

        var elem = (expectedElement ?? "").Trim().ToLowerInvariant();
        var elemMatches = new HashSet<byte>();
        if (!string.IsNullOrEmpty(elem))
        {
            for (byte ei = 0; ei < index.CharElemVocab.Length; ei++)
            {
                if (string.Equals(index.CharElemVocab[ei], elem, StringComparison.Ordinal))
                    elemMatches.Add(ei);
            }
        }

        var exactIndices = new List<int>();
        var nameOnlyIndices = new List<int>();
        for (var i = 0; i < index.CharCount; i++)
        {
            if (!nameMatches.Contains(index.CharNameIdx[i]))
                continue;
            nameOnlyIndices.Add(i);
            if (expectedId > 0)
            {
                if (index.CharIds[i] == expectedId)
                    exactIndices.Add(i);
            }
            else if (elemMatches.Count > 0)
            {
                if (elemMatches.Contains(index.CharElemIdx[i]))
                    exactIndices.Add(i);
            }
            else
            {
                exactIndices.Add(i);
            }
        }

        var matching = exactIndices.Count > 0 ? exactIndices : nameOnlyIndices;
        if (matching.Count == 0)
            return true;

        Span<float> q = stackalloc float[AvatarIndexV2.FeatureDim];
        ExtractY24C8Region(image, x, y, w, h, bgrOrder: true, masked: true, q);

        Span<float> rowVec = stackalloc float[AvatarIndexV2.FeatureDim];
        var expectedBest = float.NegativeInfinity;
        foreach (var idx in matching)
        {
            DecodeY24C8Row(
                index.CharY24Span.Slice(idx * AvatarIndexV2.Y24Dim, AvatarIndexV2.Y24Dim),
                index.CharC8Span.Slice(idx * AvatarIndexV2.C8Dim, AvatarIndexV2.C8Dim),
                masked: true,
                rowVec);
            var score = DotSimd(rowVec, q);
            if (score > expectedBest)
                expectedBest = score;
        }

        var approx = ArrayPool<float>.Shared.Rent(index.CharCount);
        try
        {
            ComputeCoarseSvdScores(index.CharProjScaledSpan, index.SvdBasisTSpan, index.CharCount, index.CharSvdDim, q, approx);
            var kPool = Math.Min(64, index.CharCount);
            Span<int> poolIdx = stackalloc int[64];
            var poolCount = SelectTopKValid(approx.AsSpan(0, index.CharCount), kPool, -2.0f, poolIdx);

            var globalBest = expectedBest;
            for (var i = 0; i < poolCount; i++)
            {
                var idx = poolIdx[i];
                DecodeY24C8Row(
                    index.CharY24Span.Slice(idx * AvatarIndexV2.Y24Dim, AvatarIndexV2.Y24Dim),
                    index.CharC8Span.Slice(idx * AvatarIndexV2.C8Dim, AvatarIndexV2.C8Dim),
                    masked: true,
                    rowVec);
                var score = DotSimd(rowVec, q);
                if (score > globalBest)
                    globalBest = score;
            }

            if (expectedBest < 0.72f && (globalBest - expectedBest) > 0.10f)
                return false;
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(approx);
        }
    }

    /// <summary>
    /// Locate hit returned by <see cref="LocateCharacterInRegion"/> so callers can rebuild the
    /// legacy TraverseMatch JSON contract with zero loose image files on disk.
    /// </summary>
    public sealed record DescriptorLocateHit(
        MaaRect Box,
        string Skin,
        string Template,
        int PseudoCount,
        float Score);

    private const float LocateCoarseMinScore = 0.72f;
    private const float LocateLargeCardCoarseMinScore = 0.66f;
    private const int LocateScanStride = 16;
    private const int LocateLargeCardStride = 20;
    private const int LocateMaxClusters = 24;
    private const int LocateSingleTargetClusters = 12;
    private const int LocateClusterGap = 44;
    private const int LocateDedupeGap = 24;
    private const int LocateMinSide = 28;
    private const int LocateSmallRoiMax = 160;
    private const int LocateSmallArRoiMax = 180;
    private const double LocateMinLumaStdDev = 11.0;

    private readonly record struct PeakCandidate(float Score, MaaRect Box);

    /// <summary>
    /// Zero-loose-file replacement for template FeatureMatch traversal: finds every tile of the
    /// requested character inside the ROI by scanning the avatar descriptor bank directly.
    /// </summary>
    public static IReadOnlyList<DescriptorLocateHit> LocateCharacterInRegion(
        MaaBgrFrame? frame,
        MaaRect? roiOverride,
        AvatarIndexV2? index,
        string? expectedName,
        int expectedId,
        string? expectedElement,
        bool singleTarget)
    {
        if (frame is null || frame.Channels < 3 || index is null || string.IsNullOrWhiteSpace(expectedName))
            return [];

        var name = expectedName.Trim();
        using var _lease = index.EnterReadLease();
        if (index.CharCount == 0)
            return [];

        var matchingRows = ResolveCharacterRows(index, name, expectedId, expectedElement);
        if (matchingRows.Count == 0)
            return [];

        var searchRoi = ClampToFrame(frame, roiOverride ?? new MaaRect(0, 0, frame.Width, frame.Height));
        if (searchRoi.Width < LocateMinSide || searchRoi.Height < LocateMinSide)
            return [];

        if (searchRoi.Width <= LocateSmallRoiMax && searchRoi.Height <= LocateSmallRoiMax)
        {
            var direct = VerifyCharacterBox(frame, searchRoi, index, name, expectedId, expectedElement);
            if (direct is not null)
                return [direct];

            var centered = BuildCenteredSquare(searchRoi);
            if (centered.HasValue)
            {
                var squared = VerifyCharacterBox(frame, centered.Value, index, name, expectedId, expectedElement);
                if (squared is not null)
                    return [squared];
            }

            return [];
        }

        var rowCount = matchingRows.Count;
        var targets = ArrayPool<float>.Shared.Rent(rowCount * AvatarIndexV2.FeatureDim);
        try
        {
            for (var i = 0; i < rowCount; i++)
            {
                DecodeY24C8Row(
                    index.CharY24Span.Slice(matchingRows[i] * AvatarIndexV2.Y24Dim, AvatarIndexV2.Y24Dim),
                    index.CharC8Span.Slice(matchingRows[i] * AvatarIndexV2.C8Dim, AvatarIndexV2.C8Dim),
                    masked: true,
                    targets.AsSpan(i * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim));
            }

            var targetSpan = targets.AsSpan(0, rowCount * AvatarIndexV2.FeatureDim);
            var maxClusters = singleTarget ? LocateSingleTargetClusters : LocateMaxClusters;
            var minSide = Math.Min(searchRoi.Width, searchRoi.Height);
            var hits = new List<DescriptorLocateHit>();

            // Housamo roster grid cards on 1280x720 are ~176x176 (inner portrait ~160..168).
            // Scan large card sizes first to avoid wasting 350ms+ on 112/96 when a 176x176 card matches.
            if (minSide >= 160)
            {
                Span<int> largeSizes = stackalloc int[2];
                var largeCount = 0;
                if (minSide >= 176) largeSizes[largeCount++] = 176;
                largeSizes[largeCount++] = 160;
                var largePeaks = ScanSquarePeaks(
                    frame, searchRoi, targetSpan, rowCount, masked: true, maxClusters,
                    largeSizes[..largeCount], LocateLargeCardStride, LocateLargeCardCoarseMinScore);
                CollectVerifiedCharacterHits(
                    frame, searchRoi, targetSpan, rowCount, largePeaks,
                    index, name, expectedId, expectedElement, refineLargeCard: true, singleTarget, hits);
            }

            if (hits.Count == 0)
            {
                Span<int> smallSizes = stackalloc int[2];
                var smallCount = 0;
                if (minSide >= 112) smallSizes[smallCount++] = 112;
                if (minSide >= 96) smallSizes[smallCount++] = 96;
                if (smallCount == 0) smallSizes[smallCount++] = minSide;
                var smallPeaks = ScanSquarePeaks(
                    frame, searchRoi, targetSpan, rowCount, masked: true, maxClusters,
                    smallSizes[..smallCount], LocateScanStride, LocateCoarseMinScore);
                CollectVerifiedCharacterHits(
                    frame, searchRoi, targetSpan, rowCount, smallPeaks,
                    index, name, expectedId, expectedElement, refineLargeCard: false, singleTarget, hits);
            }

            hits.Sort((a, b) => b.Score.CompareTo(a.Score));
            return hits;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(targets);
        }
    }

    private static void CollectVerifiedCharacterHits(
        MaaBgrFrame frame,
        MaaRect searchRoi,
        ReadOnlySpan<float> targetSpan,
        int rowCount,
        List<PeakCandidate> peaks,
        AvatarIndexV2 index,
        string name,
        int expectedId,
        string? expectedElement,
        bool refineLargeCard,
        bool singleTarget,
        List<DescriptorLocateHit> hits)
    {
        foreach (var peak in peaks)
        {
            var bestBox = RefinePeak(frame, searchRoi, targetSpan, rowCount, peak, masked: true, refineLargeCard);
            if (bestBox.Width <= 0 || bestBox.Height <= 0)
                continue;

            var verified = VerifyCharacterBox(frame, bestBox, index, name, expectedId, expectedElement);
            if (verified is null)
                continue;

            var duplicate = false;
            foreach (var existing in hits)
            {
                if (BoxesWithin(existing.Box, verified.Box, LocateDedupeGap))
                {
                    duplicate = true;
                    break;
                }
            }
            if (duplicate)
                continue;

            hits.Add(verified);
            if (singleTarget)
                return;
        }
    }

    /// <summary>
    /// Zero-loose-file replacement for AR FeatureMatch: resolves the AR card rectangle directly
    /// from the descriptor bank when no image/ar files are shipped.
    /// </summary>
    public static MaaRect? LocateArInRegion(
        MaaBgrFrame? frame,
        MaaRect? roiOverride,
        AvatarIndexV2? index,
        string? expectedArName)
    {
        if (frame is null || frame.Channels < 3 || index is null || string.IsNullOrWhiteSpace(expectedArName))
            return null;

        var targetStem = TrimImageExtension(expectedArName.Trim());
        if (targetStem.Length == 0)
            return null;

        using var _lease = index.EnterReadLease();
        if (index.ArCount == 0)
            return null;

        var searchRoi = ClampToFrame(frame, roiOverride ?? new MaaRect(0, 0, frame.Width, frame.Height));
        if (searchRoi.Width < LocateMinSide || searchRoi.Height < LocateMinSide)
            return null;

        if (searchRoi.Width <= LocateSmallArRoiMax && searchRoi.Height <= LocateSmallArRoiMax)
        {
            var direct = MatchArBox(frame, searchRoi, index, targetStem);
            if (direct.HasValue)
                return direct;

            var centered = BuildCenteredSquare(searchRoi);
            return centered.HasValue ? MatchArBox(frame, centered.Value, index, targetStem) : null;
        }

        var rows = new List<int>();
        for (var i = 0; i < index.ArCount; i++)
        {
            if (string.Equals(TrimImageExtension(index.ArKeys[i]), targetStem, StringComparison.OrdinalIgnoreCase))
                rows.Add(i);
        }
        if (rows.Count == 0)
            return null;

        var targets = ArrayPool<float>.Shared.Rent(rows.Count * AvatarIndexV2.FeatureDim);
        try
        {
            for (var i = 0; i < rows.Count; i++)
            {
                DecodeY24C8Row(
                    index.ArY24Span.Slice(rows[i] * AvatarIndexV2.Y24Dim, AvatarIndexV2.Y24Dim),
                    index.ArC8Span.Slice(rows[i] * AvatarIndexV2.C8Dim, AvatarIndexV2.C8Dim),
                    masked: false,
                    targets.AsSpan(i * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim));
            }

            var targetSpan = targets.AsSpan(0, rows.Count * AvatarIndexV2.FeatureDim);
            var minSide = Math.Min(searchRoi.Width, searchRoi.Height);

            if (minSide >= 160)
            {
                Span<int> largeSizes = stackalloc int[2];
                var largeCount = 0;
                if (minSide >= 176) largeSizes[largeCount++] = 176;
                largeSizes[largeCount++] = 160;
                var largePeaks = ScanSquarePeaks(
                    frame, searchRoi, targetSpan, rows.Count, masked: false, maxClusters: 8,
                    largeSizes[..largeCount], LocateLargeCardStride, LocateLargeCardCoarseMinScore);
                foreach (var peak in largePeaks)
                {
                    var bestBox = RefinePeak(frame, searchRoi, targetSpan, rows.Count, peak, masked: false, refineLargeCard: true);
                    if (bestBox.Width > 0 && bestBox.Height > 0 && MatchArBox(frame, bestBox, index, targetStem).HasValue)
                        return bestBox;
                }
            }

            Span<int> smallSizes = stackalloc int[2];
            var smallCount = 0;
            if (minSide >= 112) smallSizes[smallCount++] = 112;
            if (minSide >= 96) smallSizes[smallCount++] = 96;
            if (smallCount == 0) smallSizes[smallCount++] = minSide;
            var smallPeaks = ScanSquarePeaks(
                frame, searchRoi, targetSpan, rows.Count, masked: false, maxClusters: 8,
                smallSizes[..smallCount], LocateScanStride, LocateCoarseMinScore);
            foreach (var peak in smallPeaks)
            {
                var bestBox = RefinePeak(frame, searchRoi, targetSpan, rows.Count, peak, masked: false, refineLargeCard: false);
                if (bestBox.Width <= 0 || bestBox.Height <= 0)
                    continue;

                if (MatchArBox(frame, bestBox, index, targetStem).HasValue)
                    return bestBox;
            }

            return null;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(targets);
        }
    }

    /// <summary>Strips directory components and the image extension from a template path or key.</summary>
    public static string TrimImageExtension(string value)
    {
        var text = value.Replace('\\', '/').Trim();
        var slash = text.LastIndexOf('/');
        if (slash >= 0)
            text = text[(slash + 1)..];
        var dot = text.LastIndexOf('.');
        if (dot > 0)
            text = text[..dot];
        return text;
    }

    private static List<int> ResolveCharacterRows(
        AvatarIndexV2 index,
        string expectedName,
        int expectedId,
        string? expectedElement)
    {
        var rows = new List<int>();
        var elem = (expectedElement ?? "").Trim();
        for (var i = 0; i < index.CharCount; i++)
        {
            if (!string.Equals(index.GetCharName(i), expectedName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (expectedId > 0)
            {
                if (index.CharIds[i] != expectedId)
                    continue;
            }
            else if (!string.IsNullOrEmpty(elem) &&
                     !string.Equals(index.GetCharElement(i), elem, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            rows.Add(i);
        }
        return rows;
    }

    private static DescriptorLocateHit? VerifyCharacterBox(
        MaaBgrFrame frame,
        MaaRect box,
        AvatarIndexV2 index,
        string expectedName,
        int expectedId,
        string? expectedElement)
    {
        var res = IdentifyAvatarRegion(frame, box, index, expectedElement ?? "");
        if (!IsTargetCharacterMatch(res, expectedName, expectedId, expectedElement))
            return null;

        var pseudoCount = Math.Max(25, (int)MathF.Round(res.Score * 45f));
        return new DescriptorLocateHit(box, ResolveSkinToken(res), res.Template ?? "", pseudoCount, res.Score);
    }

    private static bool IsTargetCharacterMatch(
        AvatarIdentifyResult res,
        string expectedName,
        int expectedId,
        string? expectedElement)
    {
        if (!res.Matched || string.IsNullOrEmpty(res.CharacterName))
            return false;
        if (!string.Equals(res.CharacterName, expectedName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (expectedId > 0)
            return res.CharacterId == expectedId;
        if (!string.IsNullOrWhiteSpace(expectedElement))
            return res.ElementUnknown || string.Equals(res.Element, expectedElement, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static string ResolveSkinToken(AvatarIdentifyResult res)
    {
        if (!string.IsNullOrWhiteSpace(res.Skin))
            return res.Skin;
        return TrimImageExtension(res.Template ?? "");
    }

    private static MaaRect? MatchArBox(MaaBgrFrame frame, MaaRect box, AvatarIndexV2 index, string targetStem)
    {
        var res = IdentifyArRegion(frame, box, index);
        if (!res.Matched || string.IsNullOrWhiteSpace(res.ArKey))
            return null;
        return string.Equals(TrimImageExtension(res.ArKey), targetStem, StringComparison.OrdinalIgnoreCase)
            ? box
            : null;
    }

    private static MaaRect ClampToFrame(MaaBgrFrame frame, MaaRect rect)
    {
        var x = Math.Clamp(rect.X, 0, frame.Width);
        var y = Math.Clamp(rect.Y, 0, frame.Height);
        var w = Math.Clamp(rect.Width, 0, frame.Width - x);
        var h = Math.Clamp(rect.Height, 0, frame.Height - y);
        return new MaaRect(x, y, w, h);
    }

    private static MaaRect? BuildCenteredSquare(MaaRect roi)
    {
        var side = Math.Min(roi.Width, roi.Height);
        if (side < LocateMinSide || roi.Width == roi.Height)
            return null;
        return new MaaRect(roi.X + (roi.Width - side) / 2, roi.Y + (roi.Height - side) / 2, side, side);
    }

    private static bool BoxesWithin(MaaRect a, MaaRect b, int maxCenterDistance)
    {
        var dx = Math.Abs(a.X + (a.Width / 2) - (b.X + (b.Width / 2)));
        var dy = Math.Abs(a.Y + (a.Height / 2) - (b.Y + (b.Height / 2)));
        return dx <= maxCenterDistance && dy <= maxCenterDistance;
    }

    private static float MaxTargetScore(ReadOnlySpan<float> query, ReadOnlySpan<float> targets, int rowCount)
    {
        var best = float.NegativeInfinity;
        for (var i = 0; i < rowCount; i++)
        {
            var score = DotSimd(query, targets.Slice(i * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim));
            if (score > best)
                best = score;
        }
        return best;
    }

    private static List<PeakCandidate> ScanSquarePeaks(
        MaaBgrFrame frame,
        MaaRect searchRoi,
        ReadOnlySpan<float> targets,
        int rowCount,
        bool masked,
        int maxClusters,
        ReadOnlySpan<int> sizes,
        int stride,
        float minCoarseScore)
    {
        var candidates = new List<PeakCandidate>(64);
        Span<float> query = stackalloc float[AvatarIndexV2.FeatureDim];
        for (var s = 0; s < sizes.Length; s++)
        {
            var window = sizes[s];
            if (window < LocateMinSide || window > searchRoi.Width || window > searchRoi.Height)
                continue;

            foreach (var wy in ScanPositions(searchRoi.Y, searchRoi.Height, window, stride))
            {
                foreach (var wx in ScanPositions(searchRoi.X, searchRoi.Width, window, stride))
                {
                    if (ComputeRegionLumaStdDev(frame, wx, wy, window, window, step: 4) < LocateMinLumaStdDev)
                        continue;

                    ExtractY24C8Region(frame, wx, wy, window, window, bgrOrder: true, masked, query);
                    var score = MaxTargetScore(query, targets, rowCount);
                    if (score < minCoarseScore)
                        continue;

                    candidates.Add(new PeakCandidate(score, new MaaRect(wx, wy, window, window)));
                }
            }
        }

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var kept = new List<PeakCandidate>(Math.Min(maxClusters, candidates.Count));
        foreach (var cand in candidates)
        {
            var suppressed = false;
            foreach (var existing in kept)
            {
                if (BoxesWithin(existing.Box, cand.Box, LocateClusterGap))
                {
                    suppressed = true;
                    break;
                }
            }
            if (suppressed)
                continue;

            kept.Add(cand);
            if (kept.Count >= maxClusters)
                break;
        }
        return kept;
    }

    private static MaaRect RefinePeak(
        MaaBgrFrame frame,
        MaaRect searchRoi,
        ReadOnlySpan<float> targets,
        int rowCount,
        PeakCandidate peak,
        bool masked,
        bool refineLargeCard)
    {
        Span<float> query = stackalloc float[AvatarIndexV2.FeatureDim];
        var bestScore = peak.Score;
        var bestBox = peak.Box;

        if (!refineLargeCard)
        {
            ReadOnlySpan<int> offsets = [-8, 0, 8];
            ReadOnlySpan<int> sizeDeltas = [0, -8, 8];
            RefineStep(frame, searchRoi, targets, rowCount, masked, offsets, sizeDeltas, query, ref bestScore, ref bestBox);
            return bestBox;
        }

        // Stage 1: coarse pos/size step (+/-8px, and -16..+8 size to strip ~7-8px card border from 176->160)
        ReadOnlySpan<int> stage1Offsets = [-8, 0, 8];
        ReadOnlySpan<int> stage1Sizes = [0, -8, -16, 8];
        RefineStep(frame, searchRoi, targets, rowCount, masked, stage1Offsets, stage1Sizes, query, ref bestScore, ref bestBox);

        // Stage 2: fine pos/size alignment (+/-4px)
        ReadOnlySpan<int> stage2Offsets = [-4, 0, 4];
        ReadOnlySpan<int> stage2Sizes = [0, -4, 4];
        RefineStep(frame, searchRoi, targets, rowCount, masked, stage2Offsets, stage2Sizes, query, ref bestScore, ref bestBox);

        return bestBox;
    }

    private static void RefineStep(
        MaaBgrFrame frame,
        MaaRect searchRoi,
        ReadOnlySpan<float> targets,
        int rowCount,
        bool masked,
        ReadOnlySpan<int> offsets,
        ReadOnlySpan<int> sizeDeltas,
        Span<float> query,
        ref float bestScore,
        ref MaaRect bestBox)
    {
        var anchor = bestBox;
        foreach (var sizeDelta in sizeDeltas)
        {
            var size = anchor.Width + sizeDelta;
            if (size < LocateMinSide)
                continue;

            foreach (var dx in offsets)
            {
                foreach (var dy in offsets)
                {
                    var x = anchor.X + dx;
                    var y = anchor.Y + dy;
                    if (x < searchRoi.X || y < searchRoi.Y)
                        continue;
                    if (x + size > searchRoi.X + searchRoi.Width || y + size > searchRoi.Y + searchRoi.Height)
                        continue;

                    ExtractY24C8Region(frame, x, y, size, size, bgrOrder: true, masked, query);
                    var score = MaxTargetScore(query, targets, rowCount);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestBox = new MaaRect(x, y, size, size);
                    }
                }
            }
        }
    }

    private static double ComputeRegionLumaStdDev(MaaBgrFrame frame, int rx, int ry, int rw, int rh, int step)
    {
        var inc = Math.Max(1, step);
        var sum = 0.0;
        var sumSq = 0.0;
        var count = 0;
        var data = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;

        for (var y = 0; y < rh; y += inc)
        {
            var row = (ry + y) * stride + rx * ch;
            for (var x = 0; x < rw; x += inc)
            {
                var p = row + x * ch;
                var luma = 0.114 * data[p] + 0.587 * data[p + 1] + 0.299 * data[p + 2];
                sum += luma;
                sumSq += luma * luma;
                count++;
            }
        }

        if (count == 0)
            return 0.0;
        var mean = sum / count;
        var variance = Math.Max(0.0, (sumSq / count) - mean * mean);
        return Math.Sqrt(variance);
    }

    private static IEnumerable<int> ScanPositions(int start, int length, int window, int stride)
    {
        var max = start + length - window;
        for (var pos = start; pos <= max; pos += stride)
            yield return pos;
        if (max >= start && (max - start) % stride != 0)
            yield return max;
    }

    public static float[] ExtractY24C8(MaaBgrFrame crop, bool bgrOrder = true, bool masked = false)
    {
        var output = new float[AvatarIndexV2.FeatureDim];
        ExtractY24C8Region(crop, 0, 0, crop.Width, crop.Height, bgrOrder, masked, output);
        return output;
    }

    public static void ExtractY24C8Region(
        MaaBgrFrame frame,
        int rx,
        int ry,
        int rw,
        int rh,
        bool bgrOrder,
        bool masked,
        Span<float> dst704)
    {
        var planeSize = checked(rw * rh);
        var planes = ArrayPool<float>.Shared.Rent(planeSize * 3);
        try
        {
            var yPlane = planes.AsSpan(0, planeSize);
            var cbPlane = planes.AsSpan(planeSize, planeSize);
            var crPlane = planes.AsSpan(planeSize * 2, planeSize);
            ConvertRegionToYCbCr(frame, rx, ry, rw, rh, bgrOrder, yPlane, cbPlane, crPlane);

            var wy24 = GetBilinearKernel(rh, 24);
            var wx24 = GetBilinearKernel(rw, 24);
            var wy8 = GetBilinearKernel(rh, 8);
            var wx8 = GetBilinearKernel(rw, 8);

            ResizePlaneSeparable(yPlane, rh, rw, wy24, 24, wx24, 24, dst704[..576]);
            ResizePlaneSeparable(cbPlane, rh, rw, wy8, 8, wx8, 8, dst704.Slice(576, 64));
            ResizePlaneSeparable(crPlane, rh, rw, wy8, 8, wx8, 8, dst704.Slice(640, 64));

            NormalizeY24C8InPlace(dst704, masked);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(planes);
        }
    }

    public static float[] Extract11Variants(MaaBgrFrame crop, bool bgrOrder = true, bool masked = false)
    {
        var output = new float[11 * AvatarIndexV2.FeatureDim];
        Extract11VariantsRegion(crop, 0, 0, crop.Width, crop.Height, bgrOrder, masked, output);
        return output;
    }

    public static void Extract11VariantsRegion(
        MaaBgrFrame frame,
        int rx,
        int ry,
        int rw,
        int rh,
        bool bgrOrder,
        bool masked,
        Span<float> out11x704)
    {
        var px = Math.Max(1, (int)Math.Round(rw * 0.025));
        var py = Math.Max(1, (int)Math.Round(rh * 0.025));
        var r = Math.Max(4, Math.Max(px, py));

        var padH = rh + 2 * r;
        var padW = rw + 2 * r;
        var padPlaneLen = checked(padH * padW);

        var padBuf = ArrayPool<float>.Shared.Rent(padPlaneLen * 3);
        var tmpY = ArrayPool<float>.Shared.Rent(24 * padW * 3);
        var tmpC = ArrayPool<float>.Shared.Rent(8 * padW * 6);
        try
        {
            var yPad = padBuf.AsSpan(0, padPlaneLen);
            var cbPad = padBuf.AsSpan(padPlaneLen, padPlaneLen);
            var crPad = padBuf.AsSpan(padPlaneLen * 2, padPlaneLen);

            FillEdgePaddedYCbCr(frame, rx, ry, rw, rh, r, padW, padH, bgrOrder, yPad, cbPad, crPad);

            var wy24 = GetBilinearKernel(rh, 24);
            var wx24 = GetBilinearKernel(rw, 24);
            var wy8 = GetBilinearKernel(rh, 8);
            var wx8 = GetBilinearKernel(rw, 8);

            // Vertical pass for dy in (-2, 0, +2) -> row starts (r+2, r, r-2)
            var yV0 = tmpY.AsSpan(0, 24 * padW);
            var yV1 = tmpY.AsSpan(24 * padW, 24 * padW);
            var yV2 = tmpY.AsSpan(48 * padW, 24 * padW);

            VerticalPass(yPad, padW, r + 2, rh, wy24, 24, yV0);
            VerticalPass(yPad, padW, r, rh, wy24, 24, yV1);
            VerticalPass(yPad, padW, r - 2, rh, wy24, 24, yV2);

            var cbV0 = tmpC.AsSpan(0, 8 * padW);
            var cbV1 = tmpC.AsSpan(8 * padW, 8 * padW);
            var cbV2 = tmpC.AsSpan(16 * padW, 8 * padW);
            var crV0 = tmpC.AsSpan(24 * padW, 8 * padW);
            var crV1 = tmpC.AsSpan(32 * padW, 8 * padW);
            var crV2 = tmpC.AsSpan(40 * padW, 8 * padW);

            VerticalPass(cbPad, padW, r + 2, rh, wy8, 8, cbV0);
            VerticalPass(cbPad, padW, r, rh, wy8, 8, cbV1);
            VerticalPass(cbPad, padW, r - 2, rh, wy8, 8, cbV2);
            VerticalPass(crPad, padW, r + 2, rh, wy8, 8, crV0);
            VerticalPass(crPad, padW, r, rh, wy8, 8, crV1);
            VerticalPass(crPad, padW, r - 2, rh, wy8, 8, crV2);

            // Horizontal passes for dx in (-2, 0, +2) -> x0 = r - dx
            for (var xi = 0; xi < 3; xi++)
            {
                var dx = (xi - 1) * 2;
                var x0 = r - dx;
                var baseIdx = xi * 3;

                HorizontalPass(yV0, padW, 24, x0, rw, wx24, 24, out11x704.Slice(baseIdx * 704, 576));
                HorizontalPass(yV1, padW, 24, x0, rw, wx24, 24, out11x704.Slice((baseIdx + 1) * 704, 576));
                HorizontalPass(yV2, padW, 24, x0, rw, wx24, 24, out11x704.Slice((baseIdx + 2) * 704, 576));

                HorizontalPass(cbV0, padW, 8, x0, rw, wx8, 8, out11x704.Slice(baseIdx * 704 + 576, 64));
                HorizontalPass(crV0, padW, 8, x0, rw, wx8, 8, out11x704.Slice(baseIdx * 704 + 640, 64));

                HorizontalPass(cbV1, padW, 8, x0, rw, wx8, 8, out11x704.Slice((baseIdx + 1) * 704 + 576, 64));
                HorizontalPass(crV1, padW, 8, x0, rw, wx8, 8, out11x704.Slice((baseIdx + 1) * 704 + 640, 64));

                HorizontalPass(cbV2, padW, 8, x0, rw, wx8, 8, out11x704.Slice((baseIdx + 2) * 704 + 576, 64));
                HorizontalPass(crV2, padW, 8, x0, rw, wx8, 8, out11x704.Slice((baseIdx + 2) * 704 + 640, 64));
            }

            // Variant 9: 2.5% inward crop
            var v9 = out11x704.Slice(9 * 704, 704);
            if (rh - 2 * py >= 4 && rw - 2 * px >= 4)
            {
                var hi = rh - 2 * py;
                var wi = rw - 2 * px;
                var wyi24 = GetBilinearKernel(hi, 24);
                var wxi24 = GetBilinearKernel(wi, 24);
                var wyi8 = GetBilinearKernel(hi, 8);
                var wxi8 = GetBilinearKernel(wi, 8);

                ResizeSubRectSeparable(yPad, padW, r + py, r + px, hi, wi, wyi24, 24, wxi24, 24, v9[..576]);
                ResizeSubRectSeparable(cbPad, padW, r + py, r + px, hi, wi, wyi8, 8, wxi8, 8, v9.Slice(576, 64));
                ResizeSubRectSeparable(crPad, padW, r + py, r + px, hi, wi, wyi8, 8, wxi8, 8, v9.Slice(640, 64));
            }
            else
            {
                out11x704.Slice(4 * 704, 704).CopyTo(v9);
            }

            // Variant 10: 2.5% outward edge-pad
            var v10 = out11x704.Slice(10 * 704, 704);
            var ho = rh + 2 * py;
            var wo = rw + 2 * px;
            var wyo24 = GetBilinearKernel(ho, 24);
            var wxo24 = GetBilinearKernel(wo, 24);
            var wyo8 = GetBilinearKernel(ho, 8);
            var wxo8 = GetBilinearKernel(wo, 8);

            ResizeSubRectSeparable(yPad, padW, r - py, r - px, ho, wo, wyo24, 24, wxo24, 24, v10[..576]);
            ResizeSubRectSeparable(cbPad, padW, r - py, r - px, ho, wo, wyo8, 8, wxo8, 8, v10.Slice(576, 64));
            ResizeSubRectSeparable(crPad, padW, r - py, r - px, ho, wo, wyo8, 8, wxo8, 8, v10.Slice(640, 64));

            for (var v = 0; v < 11; v++)
                NormalizeY24C8InPlace(out11x704.Slice(v * 704, 704), masked);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(padBuf);
            ArrayPool<float>.Shared.Return(tmpY);
            ArrayPool<float>.Shared.Return(tmpC);
        }
    }

    public static void DecodeY24C8Row(
        ReadOnlySpan<byte> y24U8,
        ReadOnlySpan<sbyte> c8I8,
        bool masked,
        Span<float> dst704)
    {
        for (var i = 0; i < 576; i++)
            dst704[i] = y24U8[i];
        for (var i = 0; i < 128; i++)
            dst704[576 + i] = c8I8[i];

        NormalizeY24C8InPlace(dst704, masked);
    }

    private static void NormalizeY24C8InPlace(Span<float> vec, bool masked)
    {
        var yPart = vec[..576];
        var cPart = vec.Slice(576, 128);

        if (masked)
        {
            var mean = DotSimd(yPart, CharMask24MeanW);
            var vMean = new Vector<float>(mean);
            var maskY = CharMask24Flat.AsSpan();
            var step = Vector<float>.Count;
            var i = 0;
            for (; i <= 576 - step; i += step)
            {
                var vy = new Vector<float>(yPart.Slice(i, step));
                var vm = new Vector<float>(maskY.Slice(i, step));
                ((vy - vMean) * vm).CopyTo(yPart.Slice(i, step));
            }
            for (; i < 576; i++)
                yPart[i] = (yPart[i] - mean) * maskY[i];

            var maskC = CharMaskC8Scaled.AsSpan();
            i = 0;
            for (; i <= 128 - step; i += step)
            {
                var vc = new Vector<float>(cPart.Slice(i, step));
                var vm = new Vector<float>(maskC.Slice(i, step));
                (vc * vm).CopyTo(cPart.Slice(i, step));
            }
            for (; i < 128; i++)
                cPart[i] *= maskC[i];
        }
        else
        {
            var sum = SumSimd(yPart);
            var mean = sum * Inv576;
            var vMean = new Vector<float>(mean);
            var vThree = new Vector<float>(3.0f);
            var step = Vector<float>.Count;
            var i = 0;
            for (; i <= 576 - step; i += step)
            {
                var vy = new Vector<float>(yPart.Slice(i, step));
                (vy - vMean).CopyTo(yPart.Slice(i, step));
            }
            for (; i < 576; i++)
                yPart[i] -= mean;

            i = 0;
            for (; i <= 128 - step; i += step)
            {
                var vc = new Vector<float>(cPart.Slice(i, step));
                (vc * vThree).CopyTo(cPart.Slice(i, step));
            }
            for (; i < 128; i++)
                cPart[i] *= 3.0f;
        }

        var normSq = DotSimd(vec, vec);
        var norm = MathF.Max(MathF.Sqrt(normSq), 1e-8f);
        var invNorm = 1.0f / norm;
        ScaleSimd(vec, invNorm);
    }

    private static void ComputeCoarseSvdScores(
        ReadOnlySpan<float> projScaled,
        ReadOnlySpan<float> svdBasisT,
        int rowCount,
        int svdDim,
        ReadOnlySpan<float> qVec,
        float[] outScores)
    {
        float[]? rentedQProj = null;
        Span<float> qProj = svdDim <= 128
            ? stackalloc float[svdDim]
            : (rentedQProj = ArrayPool<float>.Shared.Rent(svdDim)).AsSpan(0, svdDim);
        try
        {
            for (var k = 0; k < svdDim; k++)
                qProj[k] = DotSimd(qVec, svdBasisT.Slice(k * AvatarIndexV2.FeatureDim, AvatarIndexV2.FeatureDim));

            for (var r = 0; r < rowCount; r++)
                outScores[r] = DotSimd(projScaled.Slice(r * svdDim, svdDim), qProj);
        }
        finally
        {
            if (rentedQProj is not null)
                ArrayPool<float>.Shared.Return(rentedQProj);
        }
    }

    private static (bool Ok, string Reason) CheckLowstarColorTrust(
        ReadOnlySpan<float> rgb,
        int width,
        int height,
        AvatarIndexV2 index,
        int candidateIdx)
    {
        Span<float> q16 = stackalloc float[16 * 16 * 2];
        ExtractChroma16Rgb(rgb, width, height, q16);

        var sumSq = 0.0f;
        for (var i = 0; i < 256; i++)
        {
            if (!CharMask16[i])
                continue;
            var cb = q16[i * 2];
            var cr = q16[i * 2 + 1];
            sumSq += cb * cb + cr * cr;
        }
        var meanChromaSq = sumSq / (CharMask16Count * 2);
        if (meanChromaSq < MinMeanChromaSq)
            return (false, "low_chroma");

        var ccPos = index.ColorcheckCharToPos[candidateIdx];
        if (ccPos >= 0)
        {
            var refEnergy = index.ColorcheckRefEnergy[ccPos];
            if (refEnergy > 0.0f)
            {
                var maskOffset = ccPos * 32;
                var qEnergy = 0.0f;
                for (var bitIdx = 0; bitIdx < 256; bitIdx++)
                {
                    var b = index.ColorcheckMaskBits[maskOffset + (bitIdx >> 3)];
                    if (((b >> (7 - (bitIdx & 7))) & 1) == 0)
                        continue;
                    var cb = q16[bitIdx * 2];
                    var cr = q16[bitIdx * 2 + 1];
                    qEnergy += cb * cb + cr * cr;
                }
                var gain = MathF.Sqrt(qEnergy / refEnergy);
                if (gain < ColorGainMin || gain > ColorGainMax)
                    return (false, "color_gain");
            }
        }

        return (true, "ok");
    }

    private static void FillRgbFloatRegion(MaaBgrFrame frame, int rx, int ry, int rw, int rh, bool bgrOrder, Span<float> rgb)
    {
        var src = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;
        var dstIdx = 0;

        for (var y = 0; y < rh; y++)
        {
            var rowOff = (ry + y) * stride + rx * ch;
            if (bgrOrder)
            {
                for (var x = 0; x < rw; x++)
                {
                    var p = rowOff + x * ch;
                    rgb[dstIdx++] = src[p + 2];
                    rgb[dstIdx++] = src[p + 1];
                    rgb[dstIdx++] = src[p];
                }
            }
            else
            {
                for (var x = 0; x < rw; x++)
                {
                    var p = rowOff + x * ch;
                    rgb[dstIdx++] = src[p];
                    rgb[dstIdx++] = src[p + 1];
                    rgb[dstIdx++] = src[p + 2];
                }
            }
        }
    }

    private static (float[] Rgb, int Width, int Height, float[]? RentedAligned) ApplyAlignmentRgbPooled(float[] rgb, int w, int h, int alignIdx)
    {
        if (alignIdx == 4)
            return (rgb, w, h, null);

        if (alignIdx >= 0 && alignIdx < 9)
        {
            var dx = (alignIdx / 3 - 1) * 2;
            var dy = (alignIdx % 3 - 1) * 2;
            var shifted = ArrayPool<float>.Shared.Rent(checked(w * h * 3));
            for (var y = 0; y < h; y++)
            {
                var sy = Math.Clamp(y - dy, 0, h - 1);
                for (var x = 0; x < w; x++)
                {
                    var sx = Math.Clamp(x - dx, 0, w - 1);
                    var srcIdx = (sy * w + sx) * 3;
                    var dstIdx = (y * w + x) * 3;
                    shifted[dstIdx] = rgb[srcIdx];
                    shifted[dstIdx + 1] = rgb[srcIdx + 1];
                    shifted[dstIdx + 2] = rgb[srcIdx + 2];
                }
            }
            return (shifted, w, h, shifted);
        }

        var px = Math.Max(1, (int)Math.Round(w * 0.025));
        var py = Math.Max(1, (int)Math.Round(h * 0.025));
        if (alignIdx == 9)
        {
            if (h - 2 * py >= 4 && w - 2 * px >= 4)
            {
                var nw = w - 2 * px;
                var nh = h - 2 * py;
                var cropped = ArrayPool<float>.Shared.Rent(checked(nw * nh * 3));
                for (var y = 0; y < nh; y++)
                    Array.Copy(rgb, ((y + py) * w + px) * 3, cropped, y * nw * 3, nw * 3);
                return (cropped, nw, nh, cropped);
            }
            return (rgb, w, h, null);
        }

        var ow = w + 2 * px;
        var oh = h + 2 * py;
        var padded = ArrayPool<float>.Shared.Rent(checked(ow * oh * 3));
        for (var y = 0; y < oh; y++)
        {
            var sy = Math.Clamp(y - py, 0, h - 1);
            for (var x = 0; x < ow; x++)
            {
                var sx = Math.Clamp(x - px, 0, w - 1);
                var srcIdx = (sy * w + sx) * 3;
                var dstIdx = (y * ow + x) * 3;
                padded[dstIdx] = rgb[srcIdx];
                padded[dstIdx + 1] = rgb[srcIdx + 1];
                padded[dstIdx + 2] = rgb[srcIdx + 2];
            }
        }
        return (padded, ow, oh, padded);
    }

    private static void ExtractChroma16Rgb(ReadOnlySpan<float> rgb, int w, int h, Span<float> dst16x16x2)
    {
        var planeSize = checked(w * h);
        var buf = ArrayPool<float>.Shared.Rent(planeSize * 3);
        try
        {
            var rPlane = buf.AsSpan(0, planeSize);
            var gPlane = buf.AsSpan(planeSize, planeSize);
            var bPlane = buf.AsSpan(planeSize * 2, planeSize);
            for (var i = 0; i < planeSize; i++)
            {
                rPlane[i] = rgb[i * 3];
                gPlane[i] = rgb[i * 3 + 1];
                bPlane[i] = rgb[i * 3 + 2];
            }

            var wy16 = GetBilinearKernel(h, 16);
            var wx16 = GetBilinearKernel(w, 16);
            Span<float> r16 = stackalloc float[256];
            Span<float> g16 = stackalloc float[256];
            Span<float> b16 = stackalloc float[256];
            ResizePlaneSeparable(rPlane, h, w, wy16, 16, wx16, 16, r16);
            ResizePlaneSeparable(gPlane, h, w, wy16, 16, wx16, 16, g16);
            ResizePlaneSeparable(bPlane, h, w, wy16, 16, wx16, 16, b16);

            for (var i = 0; i < 256; i++)
            {
                var r = r16[i];
                var g = g16[i];
                var b = b16[i];
                dst16x16x2[i * 2] = -0.168736f * r - 0.331264f * g + 0.500000f * b;
                dst16x16x2[i * 2 + 1] = 0.500000f * r - 0.418688f * g - 0.081312f * b;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buf);
        }
    }

    private static void ConvertRegionToYCbCr(
        MaaBgrFrame frame,
        int rx,
        int ry,
        int rw,
        int rh,
        bool bgrOrder,
        Span<float> yPlane,
        Span<float> cbPlane,
        Span<float> crPlane)
    {
        var src = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;
        var idx = 0;
        for (var y = 0; y < rh; y++)
        {
            var rowOff = (ry + y) * stride + rx * ch;
            for (var x = 0; x < rw; x++)
            {
                var p = rowOff + x * ch;
                float r, g, b;
                if (bgrOrder)
                {
                    b = src[p];
                    g = src[p + 1];
                    r = src[p + 2];
                }
                else
                {
                    r = src[p];
                    g = src[p + 1];
                    b = src[p + 2];
                }
                yPlane[idx] = 0.299000f * r + 0.587000f * g + 0.114000f * b;
                cbPlane[idx] = -0.168736f * r - 0.331264f * g + 0.500000f * b;
                crPlane[idx] = 0.500000f * r - 0.418688f * g - 0.081312f * b;
                idx++;
            }
        }
    }

    private static void FillEdgePaddedYCbCr(
        MaaBgrFrame frame,
        int rx,
        int ry,
        int rw,
        int rh,
        int r,
        int padW,
        int padH,
        bool bgrOrder,
        Span<float> yPad,
        Span<float> cbPad,
        Span<float> crPad)
    {
        var src = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;

        for (var y = 0; y < rh; y++)
        {
            var srcRow = (ry + y) * stride + rx * ch;
            var dstRow = (r + y) * padW;
            for (var x = 0; x < rw; x++)
            {
                var p = srcRow + x * ch;
                float rv, gv, bv;
                if (bgrOrder)
                {
                    bv = src[p];
                    gv = src[p + 1];
                    rv = src[p + 2];
                }
                else
                {
                    rv = src[p];
                    gv = src[p + 1];
                    bv = src[p + 2];
                }
                var dstIdx = dstRow + r + x;
                yPad[dstIdx] = 0.299000f * rv + 0.587000f * gv + 0.114000f * bv;
                cbPad[dstIdx] = -0.168736f * rv - 0.331264f * gv + 0.500000f * bv;
                crPad[dstIdx] = 0.500000f * rv - 0.418688f * gv - 0.081312f * bv;
            }

            // Left & right edge padding for this row
            var leftY = yPad[dstRow + r];
            var leftCb = cbPad[dstRow + r];
            var leftCr = crPad[dstRow + r];
            var rightY = yPad[dstRow + r + rw - 1];
            var rightCb = cbPad[dstRow + r + rw - 1];
            var rightCr = crPad[dstRow + r + rw - 1];
            for (var x = 0; x < r; x++)
            {
                yPad[dstRow + x] = leftY;
                cbPad[dstRow + x] = leftCb;
                crPad[dstRow + x] = leftCr;

                var rxOut = dstRow + r + rw + x;
                yPad[rxOut] = rightY;
                cbPad[rxOut] = rightCb;
                crPad[rxOut] = rightCr;
            }
        }

        // Top & bottom edge padding
        var topSrc = r * padW;
        var botSrc = (r + rh - 1) * padW;
        for (var y = 0; y < r; y++)
        {
            yPad.Slice(topSrc, padW).CopyTo(yPad.Slice(y * padW, padW));
            cbPad.Slice(topSrc, padW).CopyTo(cbPad.Slice(y * padW, padW));
            crPad.Slice(topSrc, padW).CopyTo(crPad.Slice(y * padW, padW));

            var botDst = (r + rh + y) * padW;
            yPad.Slice(botSrc, padW).CopyTo(yPad.Slice(botDst, padW));
            cbPad.Slice(botSrc, padW).CopyTo(cbPad.Slice(botDst, padW));
            crPad.Slice(botSrc, padW).CopyTo(crPad.Slice(botDst, padW));
        }
    }

    public static float[] GetBilinearWeights(int srcLen, int dstLen)
    {
        var kernel = GetBilinearKernel(srcLen, dstLen);
        var dense = new float[checked(dstLen * srcLen)];
        for (var d = 0; d < dstLen; d++)
        {
            var s0 = kernel.Starts[d];
            var len = kernel.Ends[d] - s0;
            if (len > 0)
            {
                Array.Copy(kernel.CompactWeights, kernel.RowOffsets[d], dense, d * srcLen + s0, len);
            }
        }
        return dense;
    }

    private static BilinearKernel GetBilinearKernel(int srcLen, int dstLen)
    {
        var key = (srcLen, dstLen);
        lock (BilinearKernelCacheLock)
        {
            if (BilinearKernelMap.TryGetValue(key, out var existingNode))
            {
                if (!ReferenceEquals(existingNode, BilinearKernelLru.First))
                {
                    BilinearKernelLru.Remove(existingNode);
                    BilinearKernelLru.AddFirst(existingNode);
                }
                return existingNode.Value.Kernel;
            }
        }

        var built = BuildBilinearKernel(srcLen, dstLen);

        lock (BilinearKernelCacheLock)
        {
            if (BilinearKernelMap.TryGetValue(key, out var existingNode))
            {
                if (!ReferenceEquals(existingNode, BilinearKernelLru.First))
                {
                    BilinearKernelLru.Remove(existingNode);
                    BilinearKernelLru.AddFirst(existingNode);
                }
                return existingNode.Value.Kernel;
            }

            var node = new LinkedListNode<((int Src, int Dst) Key, BilinearKernel Kernel)>((key, built));
            BilinearKernelLru.AddFirst(node);
            BilinearKernelMap[key] = node;

            while (BilinearKernelMap.Count > BilinearKernelCacheCapacity)
            {
                var tail = BilinearKernelLru.Last;
                if (tail is null)
                    break;
                BilinearKernelLru.RemoveLast();
                BilinearKernelMap.Remove(tail.Value.Key);
            }

            return built;
        }
    }

    private static BilinearKernel BuildBilinearKernel(int srcLen, int dstLen)
    {
        var scale = srcLen / (float)dstLen;
        var support = MathF.Max(scale, 1.0f);
        var rowOffsets = new int[dstLen];
        var starts = new int[dstLen];
        var ends = new int[dstLen];
        var compact = new List<float>(dstLen * Math.Max(2, (int)MathF.Ceiling(2.0f * support) + 1));
        float[]? rentedRowBuf = null;
        Span<float> rowBuf = srcLen <= 256
            ? stackalloc float[srcLen]
            : (rentedRowBuf = ArrayPool<float>.Shared.Rent(srcLen)).AsSpan(0, srcLen);
        try
        {
            for (var d = 0; d < dstLen; d++)
            {
                var center = (d + 0.5f) * scale;
                var sum = 0.0f;
                var first = srcLen;
                var last = 0;
                for (var s = 0; s < srcLen; s++)
                {
                    var dist = MathF.Abs((s + 0.5f) - center) / support;
                    var val = MathF.Max(0.0f, 1.0f - dist);
                    rowBuf[s] = val;
                    if (val > 0.0f)
                    {
                        if (s < first) first = s;
                        last = s + 1;
                    }
                    sum += val;
                }

                rowOffsets[d] = compact.Count;
                if (first < last)
                {
                    var inv = 1.0f / MathF.Max(sum, 1e-8f);
                    starts[d] = first;
                    ends[d] = last;
                    for (var s = first; s < last; s++)
                        compact.Add(rowBuf[s] * inv);
                }
                else
                {
                    starts[d] = 0;
                    ends[d] = 0;
                }
            }
        }
        finally
        {
            if (rentedRowBuf is not null)
                ArrayPool<float>.Shared.Return(rentedRowBuf);
        }

        return new BilinearKernel(srcLen, dstLen, compact.ToArray(), rowOffsets, starts, ends);
    }

    private static void VerticalPass(
        ReadOnlySpan<float> padded,
        int padW,
        int yStart,
        int srcH,
        BilinearKernel wy,
        int dstH,
        Span<float> outRows)
    {
        _ = srcH;
        outRows.Clear();
        var step = Vector<float>.Count;
        var weights = wy.CompactWeights;
        var rowOffsets = wy.RowOffsets;
        var starts = wy.Starts;
        var ends = wy.Ends;
        for (var dy = 0; dy < dstH; dy++)
        {
            var dstRow = outRows.Slice(dy * padW, padW);
            var wBase = rowOffsets[dy];
            var s0 = starts[dy];
            var s1 = ends[dy];
            for (var sy = s0; sy < s1; sy++)
            {
                var weight = weights[wBase + (sy - s0)];
                var srcRow = padded.Slice((yStart + sy) * padW, padW);
                var vw = new Vector<float>(weight);
                var x = 0;
                for (; x <= padW - step; x += step)
                {
                    var acc = new Vector<float>(dstRow.Slice(x, step));
                    var sv = new Vector<float>(srcRow.Slice(x, step));
                    (acc + sv * vw).CopyTo(dstRow.Slice(x, step));
                }
                for (; x < padW; x++)
                    dstRow[x] += srcRow[x] * weight;
            }
        }
    }

    private static void HorizontalPass(
        ReadOnlySpan<float> vertRows,
        int padW,
        int dstH,
        int xStart,
        int srcW,
        BilinearKernel wx,
        int dstW,
        Span<float> dst)
    {
        var weights = wx.CompactWeights;
        var rowOffsets = wx.RowOffsets;
        var starts = wx.Starts;
        var ends = wx.Ends;
        for (var dy = 0; dy < dstH; dy++)
        {
            var srcRow = vertRows.Slice(dy * padW + xStart, srcW);
            var dstRowOff = dy * dstW;
            for (var dx = 0; dx < dstW; dx++)
            {
                var s0 = starts[dx];
                var len = ends[dx] - s0;
                var wRow = weights.AsSpan(rowOffsets[dx], len);
                var sSlice = srcRow.Slice(s0, len);
                dst[dstRowOff + dx] = DotSimd(sSlice, wRow);
            }
        }
    }

    private static void ResizePlaneSeparable(
        ReadOnlySpan<float> src,
        int srcH,
        int srcW,
        BilinearKernel wy,
        int dstH,
        BilinearKernel wx,
        int dstW,
        Span<float> dst)
    {
        var tmp = ArrayPool<float>.Shared.Rent(dstH * srcW);
        try
        {
            var tmpSpan = tmp.AsSpan(0, dstH * srcW);
            VerticalPass(src, srcW, 0, srcH, wy, dstH, tmpSpan);
            HorizontalPass(tmpSpan, srcW, dstH, 0, srcW, wx, dstW, dst);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tmp);
        }
    }

    private static void ResizeSubRectSeparable(
        ReadOnlySpan<float> padded,
        int padW,
        int yStart,
        int xStart,
        int srcH,
        int srcW,
        BilinearKernel wy,
        int dstH,
        BilinearKernel wx,
        int dstW,
        Span<float> dst)
    {
        _ = srcH;
        var tmp = ArrayPool<float>.Shared.Rent(dstH * srcW);
        try
        {
            var tmpSpan = tmp.AsSpan(0, dstH * srcW);
            tmpSpan.Clear();
            var step = Vector<float>.Count;
            var weights = wy.CompactWeights;
            var rowOffsets = wy.RowOffsets;
            var starts = wy.Starts;
            var ends = wy.Ends;
            for (var dy = 0; dy < dstH; dy++)
            {
                var dstRow = tmpSpan.Slice(dy * srcW, srcW);
                var wBase = rowOffsets[dy];
                var s0 = starts[dy];
                var s1 = ends[dy];
                for (var sy = s0; sy < s1; sy++)
                {
                    var weight = weights[wBase + (sy - s0)];
                    var srcRow = padded.Slice((yStart + sy) * padW + xStart, srcW);
                    var vw = new Vector<float>(weight);
                    var x = 0;
                    for (; x <= srcW - step; x += step)
                    {
                        var acc = new Vector<float>(dstRow.Slice(x, step));
                        var sv = new Vector<float>(srcRow.Slice(x, step));
                        (acc + sv * vw).CopyTo(dstRow.Slice(x, step));
                    }
                    for (; x < srcW; x++)
                        dstRow[x] += srcRow[x] * weight;
                }
            }
            HorizontalPass(tmpSpan, srcW, dstH, 0, srcW, wx, dstW, dst);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tmp);
        }
    }

    private static double ComputeRegionStdDev(MaaBgrFrame frame, int rx, int ry, int rw, int rh)
    {
        var count = (long)rw * rh * 3;
        if (count == 0)
            return 0.0;
        var sum = 0.0;
        var sumSq = 0.0;
        var data = frame.Data;
        var stride = frame.Stride;
        var ch = frame.Channels;

        for (var y = 0; y < rh; y++)
        {
            var row = (ry + y) * stride + rx * ch;
            for (var x = 0; x < rw; x++)
            {
                var p = row + x * ch;
                var v0 = (double)data[p];
                var v1 = (double)data[p + 1];
                var v2 = (double)data[p + 2];
                sum += v0 + v1 + v2;
                sumSq += v0 * v0 + v1 * v1 + v2 * v2;
            }
        }

        var mean = sum / count;
        var variance = Math.Max(0.0, (sumSq / count) - mean * mean);
        return Math.Sqrt(variance);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float DotSimd(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var len = a.Length;
        var step = Vector<float>.Count;
        var i = 0;
        var acc0 = Vector<float>.Zero;
        var acc1 = Vector<float>.Zero;

        var doubleStep = step * 2;
        for (; i <= len - doubleStep; i += doubleStep)
        {
            acc0 += new Vector<float>(a.Slice(i, step)) * new Vector<float>(b.Slice(i, step));
            acc1 += new Vector<float>(a.Slice(i + step, step)) * new Vector<float>(b.Slice(i + step, step));
        }
        for (; i <= len - step; i += step)
            acc0 += new Vector<float>(a.Slice(i, step)) * new Vector<float>(b.Slice(i, step));

        var sum = Vector.Sum(acc0 + acc1);
        for (; i < len; i++)
            sum += a[i] * b[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SumSimd(ReadOnlySpan<float> a)
    {
        var len = a.Length;
        var step = Vector<float>.Count;
        var i = 0;
        var acc = Vector<float>.Zero;
        for (; i <= len - step; i += step)
            acc += new Vector<float>(a.Slice(i, step));
        var sum = Vector.Sum(acc);
        for (; i < len; i++)
            sum += a[i];
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScaleSimd(Span<float> a, float factor)
    {
        var len = a.Length;
        var step = Vector<float>.Count;
        var vf = new Vector<float>(factor);
        var i = 0;
        for (; i <= len - step; i += step)
            (new Vector<float>(a.Slice(i, step)) * vf).CopyTo(a.Slice(i, step));
        for (; i < len; i++)
            a[i] *= factor;
    }

    /// <summary>
    /// Selects up to k indices with the highest scores strictly greater than minScore,
    /// using an O(N log K) min-heap without allocating on the managed heap.
    /// </summary>
    private static int SelectTopKValid(ReadOnlySpan<float> scores, int k, float minScore, Span<int> outIndices)
    {
        var count = 0;
        Span<float> heapVals = stackalloc float[k];
        Span<int> heapIdx = stackalloc int[k];

        for (var i = 0; i < scores.Length; i++)
        {
            var s = scores[i];
            if (s <= minScore)
                continue;

            if (count < k)
            {
                heapVals[count] = s;
                heapIdx[count] = i;
                SiftUpMin(heapVals, heapIdx, count);
                count++;
            }
            else if (s > heapVals[0])
            {
                heapVals[0] = s;
                heapIdx[0] = i;
                SiftDownMin(heapVals, heapIdx, 0, count);
            }
        }

        for (var i = 0; i < count; i++)
            outIndices[i] = heapIdx[i];
        return count;
    }

    private static void SiftUpMin(Span<float> vals, Span<int> idxs, int pos)
    {
        while (pos > 0)
        {
            var parent = (pos - 1) >> 1;
            if (vals[parent] <= vals[pos])
                break;
            (vals[parent], vals[pos]) = (vals[pos], vals[parent]);
            (idxs[parent], idxs[pos]) = (idxs[pos], idxs[parent]);
            pos = parent;
        }
    }

    private static void SiftDownMin(Span<float> vals, Span<int> idxs, int pos, int count)
    {
        while (true)
        {
            var left = (pos << 1) + 1;
            if (left >= count)
                break;
            var smallest = left;
            var right = left + 1;
            if (right < count && vals[right] < vals[left])
                smallest = right;
            if (vals[pos] <= vals[smallest])
                break;
            (vals[pos], vals[smallest]) = (vals[smallest], vals[pos]);
            (idxs[pos], idxs[smallest]) = (idxs[smallest], idxs[pos]);
            pos = smallest;
        }
    }

    private static void SortIndicesDesc(Span<int> indices, ReadOnlySpan<float> values)
    {
        // Insertion sort: pool sizes here are <= 65, so insertion sort is fast and stable
        for (var i = 1; i < indices.Length; i++)
        {
            var keyIdx = indices[i];
            var keyVal = values[keyIdx];
            var j = i - 1;
            while (j >= 0 && values[indices[j]] < keyVal)
            {
                indices[j + 1] = indices[j];
                j--;
            }
            indices[j + 1] = keyIdx;
        }
    }

    private static int FindBestRivalByFamily(ReadOnlySpan<float> approx, short[] familyIds, short leadFamily)
    {
        var bestIdx = -1;
        var bestScore = float.NegativeInfinity;
        for (var i = 0; i < approx.Length; i++)
        {
            if (familyIds[i] == leadFamily)
                continue;
            var s = approx[i];
            if (s > bestScore)
            {
                bestScore = s;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static bool GroupContainsIdentity(
        int[] gmIndices,
        int s0,
        int s1,
        short[] identityIds,
        bool[]? excludedMask,
        short targetIdentity)
    {
        for (var p = s0; p < s1; p++)
        {
            var m = gmIndices[p];
            if ((excludedMask is null || !excludedMask[m]) && identityIds[m] == targetIdentity)
                return true;
        }
        return false;
    }

    private static bool Contains(ReadOnlySpan<int> span, int value)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] == value)
                return true;
        }
        return false;
    }

    private static AvatarIdentifyResult Rejected(string reason, float score = 0f, float margin = 0f)
        => new(false, null, 0, null, false, "rejected", score, margin, null, null, false, reason);

    private static AvatarIdentifyResult FamilyOnly(AvatarIndexV2 index, int bestIdx, float score, float margin, string reason)
        => new(
            Matched: true,
            CharacterName: index.GetCharName(bestIdx),
            CharacterId: index.CharIds[bestIdx],
            Element: null,
            ElementUnknown: true,
            MatchMode: "family_only",
            Score: score,
            Margin: margin,
            Skin: index.GetCharSkin(bestIdx),
            Template: null,
            IsLowstar: index.CharIsLowstar[bestIdx],
            Reason: reason);
}
