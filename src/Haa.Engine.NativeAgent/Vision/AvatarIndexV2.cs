using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Haa.Engine.NativeAgent.Vision;

/// <summary>
/// Per-group local chroma patch prototype bank for low-star element disambiguation (89 groups in v2).
/// </summary>
public sealed class AvatarChromaBank
{
    public byte[] Ys { get; }
    public byte[] Xs { get; }
    public int[] MemberCharIndices { get; }
    /// <summary>
    /// Flat int8 prototype coordinates: length = MemberCharIndices.Length * PointCount * 2 (Cb, Cr pairs).
    /// </summary>
    public sbyte[] MemberProtos { get; }
    public int PointCount => Ys.Length;
    public int MemberCount => MemberCharIndices.Length;

    public AvatarChromaBank(byte[] ys, byte[] xs, int[] memberCharIndices, sbyte[] memberProtos)
    {
        ArgumentNullException.ThrowIfNull(ys);
        ArgumentNullException.ThrowIfNull(xs);
        ArgumentNullException.ThrowIfNull(memberCharIndices);
        ArgumentNullException.ThrowIfNull(memberProtos);
        if (ys.Length != xs.Length)
            throw new ArgumentException("Ys and Xs must have equal length.");
        if (memberProtos.Length < memberCharIndices.Length * ys.Length * 2)
            throw new ArgumentException("MemberProtos buffer is too small.");

        Ys = ys;
        Xs = xs;
        MemberCharIndices = memberCharIndices;
        MemberProtos = memberProtos;
    }
}

/// <summary>
/// Compact, zero-dependency, NativeAOT-safe v2 avatar &amp; AR descriptor index loader.
/// Reads avatar_descriptors_v2.npz directly via BCL ZipArchive and a pure C# NPY v1/v2/v3 parser
/// without reflection, third-party packages, or full-bank 704-D float32 expansion.
/// </summary>
public sealed partial class AvatarIndexV2
{
    public const int Y24Dim = 576;
    public const int C8Dim = 128;
    public const int FeatureDim = 704;

    public string SourcePath { get; }
    public short FormatVersion { get; }

    public int CharCount { get; }
    public int ArCount { get; }
    public int CharSvdDim { get; }
    public int ArSvdDim { get; }

    public byte[] CharY24 { get; }
    public sbyte[] CharC8 { get; }

    /// <summary>Transposed SVD basis (CharSvdDim x 704) for contiguous SIMD dot products with q_vec.</summary>
    public float[] SvdBasisT { get; }
    /// <summary>Transposed AR SVD basis (ArSvdDim x 704) for contiguous SIMD dot products with q_vec.</summary>
    public float[] ArSvdBasisT { get; }

    public sbyte[] CharProj { get; }
    public float[] CharProjScale { get; }
    /// <summary>Pre-scaled float32 coarse projection table (CharCount x CharSvdDim, ~0.76 MiB) for fast SIMD scan.</summary>
    internal float[] CharProjScaled { get; }

    public sbyte[] ArProj { get; }
    public float[] ArProjScale { get; }
    internal float[] ArProjScaled { get; }

    public string[] CharNameVocab { get; }
    public ushort[] CharNameIdx { get; }
    public short[] CharIds { get; }
    public string[] CharElemVocab { get; }
    public byte[] CharElemIdx { get; }
    public string[] CharSkinVocab { get; }
    public byte[] CharSkinIdx { get; }
    public bool[] CharIsLowstar { get; }
    public string[] CharTemplates { get; }

    public short[] CharGroupIds { get; }
    public short[] CharFamilyIds { get; }
    public short[] CharIdentityIds { get; }
    public int[] GroupMemberOffsets { get; }
    public int[] GroupMemberIndices { get; }
    public string[] GroupKeys { get; }
    public string[] FamilyKeys { get; }

    public IReadOnlyDictionary<int, AvatarChromaBank> BankByGroup { get; }

    public short[] ColorcheckCharToPos { get; }
    public byte[] ColorcheckMaskBits { get; }
    public float[] ColorcheckRefEnergy { get; }

    public byte[] ArY24 { get; }
    public sbyte[] ArC8 { get; }
    public string[] ArKeys { get; }
    public string[] ArTemplates { get; }

    public string GetCharName(int idx) => CharNameVocab[CharNameIdx[idx]];
    public string GetCharElement(int idx) => CharElemVocab[CharElemIdx[idx]];
    public string GetCharSkin(int idx) => CharSkinVocab[CharSkinIdx[idx]];

    public AvatarIndexV2(
        string sourcePath,
        short formatVersion,
        byte[] charY24,
        sbyte[] charC8,
        float[] svdBasisRowMajor,
        int charSvdDim,
        float[] arSvdBasisRowMajor,
        int arSvdDim,
        sbyte[] charProj,
        float[] charProjScale,
        sbyte[] arProj,
        float[] arProjScale,
        string[] charNameVocab,
        ushort[] charNameIdx,
        short[] charIds,
        string[] charElemVocab,
        byte[] charElemIdx,
        string[] charSkinVocab,
        byte[] charSkinIdx,
        bool[] charIsLowstar,
        string[] charTemplates,
        short[] charGroupIds,
        short[] charFamilyIds,
        short[] charIdentityIds,
        int[] groupMemberOffsets,
        int[] groupMemberIndices,
        string[] groupKeys,
        string[] familyKeys,
        IReadOnlyDictionary<int, AvatarChromaBank> bankByGroup,
        short[] colorcheckCharToPos,
        byte[] colorcheckMaskBits,
        float[] colorcheckRefEnergy,
        byte[] arY24,
        sbyte[] arC8,
        string[] arKeys,
        string[] arTemplates)
    {
        SourcePath = sourcePath;
        FormatVersion = formatVersion;
        CharY24 = charY24;
        CharC8 = charC8;
        CharCount = charY24.Length / Y24Dim;
        CharSvdDim = charSvdDim;
        ArSvdDim = arSvdDim;
        SvdBasisT = TransposeRowMajor(svdBasisRowMajor, FeatureDim, charSvdDim);
        ArSvdBasisT = TransposeRowMajor(arSvdBasisRowMajor, FeatureDim, arSvdDim);

        CharProj = charProj;
        CharProjScale = charProjScale;
        CharProjScaled = BuildScaledProj(charProj, charProjScale, CharCount, charSvdDim);

        ArY24 = arY24;
        ArC8 = arC8;
        ArCount = arY24.Length / Y24Dim;
        ArProj = arProj;
        ArProjScale = arProjScale;
        ArProjScaled = BuildScaledProj(arProj, arProjScale, ArCount, arSvdDim);

        CharNameVocab = charNameVocab;
        CharNameIdx = charNameIdx;
        CharIds = charIds;
        CharElemVocab = charElemVocab;
        CharElemIdx = charElemIdx;
        CharSkinVocab = charSkinVocab;
        CharSkinIdx = charSkinIdx;
        CharIsLowstar = charIsLowstar;
        CharTemplates = charTemplates;
        CharGroupIds = charGroupIds;
        CharFamilyIds = charFamilyIds;
        CharIdentityIds = charIdentityIds;
        GroupMemberOffsets = groupMemberOffsets;
        GroupMemberIndices = groupMemberIndices;
        GroupKeys = groupKeys;
        FamilyKeys = familyKeys;
        BankByGroup = bankByGroup;
        ColorcheckCharToPos = colorcheckCharToPos;
        ColorcheckMaskBits = colorcheckMaskBits;
        ColorcheckRefEnergy = colorcheckRefEnergy;
        ArKeys = arKeys;
        ArTemplates = arTemplates;
    }

    public static string? ResolveIndexPath(string? workspaceRoot = null, string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        var envPath = Environment.GetEnvironmentVariable("HAA_AVATAR_INDEX_V2_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return Path.GetFullPath(envPath);

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            candidates.Add(Path.Combine(workspaceRoot, "assets", "index", "avatar_descriptors_v2.npz"));
            candidates.Add(Path.Combine(workspaceRoot, "resource", "index", "avatar_descriptors_v2.npz"));
            candidates.Add(Path.Combine(workspaceRoot, "index", "avatar_descriptors_v2.npz"));
        }

        var legacyRepo = Environment.GetEnvironmentVariable("HAA_LEGACY_REPO_DIR");
        if (!string.IsNullOrWhiteSpace(legacyRepo))
            candidates.Add(Path.Combine(legacyRepo, "assets", "index", "avatar_descriptors_v2.npz"));

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    public static AvatarIndexV2? TryLoad(string? npzPath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(npzPath) || !File.Exists(npzPath))
        {
            error = $"Avatar v2 index file not found: '{npzPath ?? ""}'.";
            return null;
        }

        try
        {
            return Load(npzPath);
        }
        catch (Exception ex)
        {
            error = $"Failed to load avatar v2 index '{npzPath}': {ex.Message}";
            return null;
        }
    }

    public static AvatarIndexV2 Load(string npzPath)
    {
        if (string.IsNullOrWhiteSpace(npzPath))
            throw new ArgumentException("Index path must be non-empty.", nameof(npzPath));
        if (!File.Exists(npzPath))
            throw new FileNotFoundException($"Avatar v2 index not found: {npzPath}", npzPath);

        var arrays = new Dictionary<string, NpyArray>(StringComparer.Ordinal);
        using (var fs = new FileStream(npzPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
        {
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.EndsWith(".npy", StringComparison.Ordinal))
                    continue;
                var key = entry.FullName[..^4];
                using var stream = entry.Open();
                using var ms = new MemoryStream(entry.Length > 0 && entry.Length <= int.MaxValue ? (int)entry.Length : 4096);
                stream.CopyTo(ms);
                arrays[key] = ParseNpy(ms.ToArray(), entry.FullName);
            }
        }

        if (arrays.Count == 0)
            throw new InvalidDataException("NPZ archive contains no .npy arrays.");

        var formatVersion = arrays.TryGetValue("format_version", out var fvArr)
            ? ReadInt16Array(fvArr)[0]
            : (short)2;

        var charY24Arr = Require(arrays, "char_y24");
        Validate2DShape(charY24Arr, "char_y24", expectedCols: Y24Dim);
        var charCount = charY24Arr.Shape[0];
        var charY24 = ReadUInt8Array(charY24Arr);

        var charC8Arr = Require(arrays, "char_c8");
        Validate2DShape(charC8Arr, "char_c8", expectedRows: charCount, expectedCols: C8Dim);
        var charC8 = ReadInt8Array(charC8Arr);

        var svdArr = Require(arrays, "svd_basis");
        Validate2DShape(svdArr, "svd_basis", expectedRows: FeatureDim);
        var charSvdDim = svdArr.Shape[1];
        if (charSvdDim <= 0)
            throw new InvalidDataException("svd_basis must have positive column count.");
        var svdBasis = ReadFloat32Array(svdArr);

        float[] arSvdBasis;
        int arSvdDim;
        if (arrays.TryGetValue("ar_svd_basis", out var arSvdArr))
        {
            Validate2DShape(arSvdArr, "ar_svd_basis", expectedRows: FeatureDim);
            arSvdDim = arSvdArr.Shape[1];
            if (arSvdDim <= 0)
                throw new InvalidDataException("ar_svd_basis must have positive column count.");
            arSvdBasis = ReadFloat32Array(arSvdArr);
        }
        else
        {
            arSvdBasis = svdBasis;
            arSvdDim = charSvdDim;
        }

        var charProjArr = Require(arrays, "char_proj");
        Validate2DShape(charProjArr, "char_proj", expectedRows: charCount, expectedCols: charSvdDim);
        var charProj = ReadInt8Array(charProjArr);

        var charProjScale = ReadFloat32Array(Require(arrays, "char_proj_scale"));
        ValidateLength(charProjScale.Length, charCount, "char_proj_scale");

        var arY24Arr = Require(arrays, "ar_y24");
        Validate2DShape(arY24Arr, "ar_y24", expectedCols: Y24Dim);
        var arCount = arY24Arr.Shape[0];
        var arY24 = ReadUInt8Array(arY24Arr);

        var arC8Arr = Require(arrays, "ar_c8");
        Validate2DShape(arC8Arr, "ar_c8", expectedRows: arCount, expectedCols: C8Dim);
        var arC8 = ReadInt8Array(arC8Arr);

        var arProjArr = Require(arrays, "ar_proj");
        Validate2DShape(arProjArr, "ar_proj", expectedRows: arCount, expectedCols: arSvdDim);
        var arProj = ReadInt8Array(arProjArr);

        var arProjScale = ReadFloat32Array(Require(arrays, "ar_proj_scale"));
        ValidateLength(arProjScale.Length, arCount, "ar_proj_scale");

        var charNameVocab = ReadStringArray(Require(arrays, "char_name_vocab"), lower: false);
        var charNameIdx = ReadUInt16Array(Require(arrays, "char_name_idx"));
        ValidateLength(charNameIdx.Length, charCount, "char_name_idx");

        var charIds = ReadInt16Array(Require(arrays, "char_ids"));
        ValidateLength(charIds.Length, charCount, "char_ids");

        var charElemVocab = ReadStringArray(Require(arrays, "char_elem_vocab"), lower: true);
        var charElemIdx = ReadUInt8Array(Require(arrays, "char_elem_idx"));
        ValidateLength(charElemIdx.Length, charCount, "char_elem_idx");

        var charSkinVocab = ReadStringArray(Require(arrays, "char_skin_vocab"), lower: false);
        var charSkinIdx = ReadUInt8Array(Require(arrays, "char_skin_idx"));
        ValidateLength(charSkinIdx.Length, charCount, "char_skin_idx");

        var charIsLowstar = ReadBoolArray(Require(arrays, "char_is_lowstar"));
        ValidateLength(charIsLowstar.Length, charCount, "char_is_lowstar");

        var charTemplates = ReadStringArray(Require(arrays, "char_templates"), lower: false);
        ValidateLength(charTemplates.Length, charCount, "char_templates");

        var charGroupIds = ReadInt16Array(Require(arrays, "char_group_ids"));
        ValidateLength(charGroupIds.Length, charCount, "char_group_ids");

        var charFamilyIds = ReadInt16Array(Require(arrays, "char_family_ids"));
        ValidateLength(charFamilyIds.Length, charCount, "char_family_ids");

        var charIdentityIds = ReadInt16Array(Require(arrays, "char_identity_ids"));
        ValidateLength(charIdentityIds.Length, charCount, "char_identity_ids");

        var groupMemberOffsets = ReadInt32Array(Require(arrays, "group_member_offsets"));
        var groupMemberIndices = ReadInt32Array(Require(arrays, "group_member_indices"));
        var groupKeys = ReadStringArray(Require(arrays, "group_keys"), lower: false);
        var familyKeys = ReadStringArray(Require(arrays, "family_keys"), lower: false);

        // Local chroma banks
        var bankByGroup = new Dictionary<int, AvatarChromaBank>();
        var bankGroupIds = ReadInt32Array(Require(arrays, "bank_group_ids"));
        var bankYxArr = Require(arrays, "bank_yx");
        var bankYx = ReadUInt8Array(bankYxArr);
        var bankNPts = ReadUInt8Array(Require(arrays, "bank_n_pts"));
        var bankMemberOffsets = ReadInt32Array(Require(arrays, "bank_member_offsets"));
        var bankMemberCharIdx = ReadInt32Array(Require(arrays, "bank_member_char_idx"));
        var bankProtosArr = Require(arrays, "bank_member_protos");
        var bankProtos = ReadInt8Array(bankProtosArr);

        var maxPts = bankYxArr.Shape.Length >= 2 ? bankYxArr.Shape[1] : 0;
        var protoMaxPts = bankProtosArr.Shape.Length >= 2 ? bankProtosArr.Shape[1] : maxPts;

        for (var bi = 0; bi < bankGroupIds.Length; bi++)
        {
            var nPts = (int)bankNPts[bi];
            if (nPts <= 0)
                continue;
            var s0 = bankMemberOffsets[bi];
            var s1 = bankMemberOffsets[bi + 1];
            var memberCount = s1 - s0;
            if (memberCount <= 0 || s0 < 0 || s1 > bankMemberCharIdx.Length)
                continue;

            var ys = new byte[nPts];
            var xs = new byte[nPts];
            var yxBase = bi * maxPts * 2;
            for (var p = 0; p < nPts; p++)
            {
                ys[p] = bankYx[yxBase + p * 2];
                xs[p] = bankYx[yxBase + p * 2 + 1];
            }

            var memberIndices = new int[memberCount];
            Array.Copy(bankMemberCharIdx, s0, memberIndices, 0, memberCount);

            var protos = new sbyte[memberCount * nPts * 2];
            for (var m = 0; m < memberCount; m++)
            {
                var srcBase = (s0 + m) * protoMaxPts * 2;
                var dstBase = m * nPts * 2;
                Array.Copy(bankProtos, srcBase, protos, dstBase, nPts * 2);
            }

            bankByGroup[bankGroupIds[bi]] = new AvatarChromaBank(ys, xs, memberIndices, protos);
        }

        // Colorcheck table
        var ccCharIdx = ReadInt32Array(Require(arrays, "colorcheck_char_idx"));
        var ccMaskBits = ReadUInt8Array(Require(arrays, "colorcheck_mask_bits"));
        var ccRefEnergy = ReadFloat32Array(Require(arrays, "colorcheck_ref_energy"));
        var ccCharToPos = new short[charCount];
        Array.Fill(ccCharToPos, (short)-1);
        for (var i = 0; i < ccCharIdx.Length; i++)
        {
            var ci = ccCharIdx[i];
            if ((uint)ci < (uint)charCount)
                ccCharToPos[ci] = (short)i;
        }

        var arKeys = ReadStringArray(Require(arrays, "ar_keys"), lower: false);
        ValidateLength(arKeys.Length, arCount, "ar_keys");
        var arTemplates = ReadStringArray(Require(arrays, "ar_templates"), lower: false);
        ValidateLength(arTemplates.Length, arCount, "ar_templates");

        return new AvatarIndexV2(
            sourcePath: Path.GetFullPath(npzPath),
            formatVersion: formatVersion,
            charY24: charY24,
            charC8: charC8,
            svdBasisRowMajor: svdBasis,
            charSvdDim: charSvdDim,
            arSvdBasisRowMajor: arSvdBasis,
            arSvdDim: arSvdDim,
            charProj: charProj,
            charProjScale: charProjScale,
            arProj: arProj,
            arProjScale: arProjScale,
            charNameVocab: charNameVocab,
            charNameIdx: charNameIdx,
            charIds: charIds,
            charElemVocab: charElemVocab,
            charElemIdx: charElemIdx,
            charSkinVocab: charSkinVocab,
            charSkinIdx: charSkinIdx,
            charIsLowstar: charIsLowstar,
            charTemplates: charTemplates,
            charGroupIds: charGroupIds,
            charFamilyIds: charFamilyIds,
            charIdentityIds: charIdentityIds,
            groupMemberOffsets: groupMemberOffsets,
            groupMemberIndices: groupMemberIndices,
            groupKeys: groupKeys,
            familyKeys: familyKeys,
            bankByGroup: bankByGroup,
            colorcheckCharToPos: ccCharToPos,
            colorcheckMaskBits: ccMaskBits,
            colorcheckRefEnergy: ccRefEnergy,
            arY24: arY24,
            arC8: arC8,
            arKeys: arKeys,
            arTemplates: arTemplates);
    }

    private static float[] TransposeRowMajor(float[] src, int rows, int cols)
    {
        var dst = new float[checked(rows * cols)];
        for (var r = 0; r < rows; r++)
        {
            var srcOff = r * cols;
            for (var c = 0; c < cols; c++)
                dst[c * rows + r] = src[srcOff + c];
        }
        return dst;
    }

    private static float[] BuildScaledProj(sbyte[] proj, float[] scale, int rows, int cols)
    {
        var dst = new float[checked(rows * cols)];
        for (var r = 0; r < rows; r++)
        {
            var s = scale[r];
            var off = r * cols;
            for (var c = 0; c < cols; c++)
                dst[off + c] = proj[off + c] * s;
        }
        return dst;
    }

    private static NpyArray Require(Dictionary<string, NpyArray> arrays, string name)
        => arrays.TryGetValue(name, out var arr)
            ? arr
            : throw new InvalidDataException($"Missing required array '{name}' in avatar v2 index.");

    private static void Validate2DShape(NpyArray arr, string name, int? expectedRows = null, int? expectedCols = null)
    {
        if (arr.Shape.Length != 2)
            throw new InvalidDataException($"Array '{name}' expected 2D shape, got {arr.Shape.Length}D.");
        if (expectedRows.HasValue && arr.Shape[0] != expectedRows.Value)
            throw new InvalidDataException($"Array '{name}' expected {expectedRows.Value} rows, got {arr.Shape[0]}.");
        if (expectedCols.HasValue && arr.Shape[1] != expectedCols.Value)
            throw new InvalidDataException($"Array '{name}' expected {expectedCols.Value} cols, got {arr.Shape[1]}.");
    }

    private static void ValidateLength(int actual, int expected, string name)
    {
        if (actual != expected)
            throw new InvalidDataException($"Array '{name}' expected length {expected}, got {actual}.");
    }

    // -----------------------------------------------------------------------
    // Pure C# NPY v1/v2/v3 parser (zero reflection, allow_pickle=False)
    // -----------------------------------------------------------------------

    public readonly record struct NpyArray(
        string Descr,
        bool FortranOrder,
        int[] Shape,
        int ElementCount,
        int ItemSize,
        byte[] RawBytes,
        int DataOffset);

    [GeneratedRegex(@"'descr'\s*:\s*'([^']+)'")]
    private static partial Regex DescrRegex();

    [GeneratedRegex(@"'fortran_order'\s*:\s*(True|False)")]
    private static partial Regex FortranOrderRegex();

    [GeneratedRegex(@"'shape'\s*:\s*\(([^)]*)\)")]
    private static partial Regex ShapeRegex();

    public static NpyArray ParseNpy(byte[] raw, string entryName)
    {
        if (raw.Length < 10 ||
            raw[0] != 0x93 || raw[1] != (byte)'N' || raw[2] != (byte)'U' ||
            raw[3] != (byte)'M' || raw[4] != (byte)'P' || raw[5] != (byte)'Y')
        {
            throw new InvalidDataException($"Invalid NPY magic header in '{entryName}'.");
        }

        var major = raw[6];
        var minor = raw[7];
        int headerLen;
        int headerStart;
        Encoding headerEncoding;

        if (major == 1 && minor == 0)
        {
            headerLen = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(8, 2));
            headerStart = 10;
            headerEncoding = Encoding.Latin1;
        }
        else if ((major == 2 || major == 3) && minor == 0)
        {
            if (raw.Length < 12)
                throw new InvalidDataException($"Truncated NPY v{major} header in '{entryName}'.");
            headerLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(8, 4)));
            headerStart = 12;
            headerEncoding = major == 3 ? Encoding.UTF8 : Encoding.Latin1;
        }
        else
        {
            throw new InvalidDataException($"Unsupported NPY version {major}.{minor} in '{entryName}'.");
        }

        var dataOffset = checked(headerStart + headerLen);
        if (headerLen < 0 || dataOffset > raw.Length)
            throw new InvalidDataException($"Truncated NPY header payload in '{entryName}'.");

        var header = headerEncoding.GetString(raw, headerStart, headerLen).Trim();
        var descrMatch = DescrRegex().Match(header);
        var fortranMatch = FortranOrderRegex().Match(header);
        var shapeMatch = ShapeRegex().Match(header);
        if (!descrMatch.Success || !fortranMatch.Success || !shapeMatch.Success)
            throw new InvalidDataException($"Malformed NPY header dictionary in '{entryName}': {header}");

        var descr = descrMatch.Groups[1].Value;
        var fortranOrder = string.Equals(fortranMatch.Groups[1].Value, "True", StringComparison.Ordinal);

        if (descr.Contains('O', StringComparison.Ordinal))
            throw new InvalidDataException($"Object arrays (pickle) are disallowed in '{entryName}'.");

        var shapeText = shapeMatch.Groups[1].Value.Trim();
        int[] shape;
        if (string.IsNullOrEmpty(shapeText))
        {
            shape = [];
        }
        else
        {
            var parts = shapeText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            shape = new int[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], out var dim) || dim < 0)
                    throw new InvalidDataException($"Invalid NPY shape dimension '{parts[i]}' in '{entryName}'.");
                shape[i] = dim;
            }
        }

        var elemCount = 1;
        foreach (var d in shape)
            elemCount = checked(elemCount * d);

        var itemSize = ParseItemSize(descr, entryName);
        var requiredBytes = checked((long)elemCount * itemSize);
        if (dataOffset + requiredBytes > raw.Length)
            throw new InvalidDataException($"Truncated NPY data in '{entryName}': expected {requiredBytes} bytes, have {raw.Length - dataOffset}.");

        if (fortranOrder && shape.Length > 1)
            throw new InvalidDataException($"Fortran-ordered multi-dimensional array unsupported in '{entryName}'.");

        return new NpyArray(descr, fortranOrder, shape, elemCount, itemSize, raw, dataOffset);
    }

    private static int ParseItemSize(string descr, string entryName)
    {
        if (descr.Length < 2)
            throw new InvalidDataException($"Invalid NPY dtype '{descr}' in '{entryName}'.");

        var kind = descr[0] is '<' or '>' or '|' or '=' ? descr[1] : descr[0];
        var widthStr = descr[0] is '<' or '>' or '|' or '=' ? descr[2..] : descr[1..];
        if (!int.TryParse(widthStr, out var width) || width <= 0)
            throw new InvalidDataException($"Invalid NPY dtype width in '{descr}' for '{entryName}'.");

        return kind == 'U' ? checked(width * 4) : width;
    }

    private static bool IsBigEndian(string descr) => descr.Length > 0 && descr[0] == '>';

    private static byte[] ReadUInt8Array(NpyArray arr)
    {
        if (arr.Descr is not ("|u1" or "u1" or "<u1" or ">u1" or "|b1"))
            throw new InvalidDataException($"Expected uint8 dtype, got '{arr.Descr}'.");
        var dst = new byte[arr.ElementCount];
        Buffer.BlockCopy(arr.RawBytes, arr.DataOffset, dst, 0, dst.Length);
        return dst;
    }

    private static sbyte[] ReadInt8Array(NpyArray arr)
    {
        if (arr.Descr is not ("|i1" or "i1" or "<i1" or ">i1"))
            throw new InvalidDataException($"Expected int8 dtype, got '{arr.Descr}'.");
        var dst = new sbyte[arr.ElementCount];
        Buffer.BlockCopy(arr.RawBytes, arr.DataOffset, dst, 0, dst.Length);
        return dst;
    }

    private static bool[] ReadBoolArray(NpyArray arr)
    {
        if (arr.Descr is not ("|b1" or "b1" or "|u1"))
            throw new InvalidDataException($"Expected bool dtype, got '{arr.Descr}'.");
        var dst = new bool[arr.ElementCount];
        var off = arr.DataOffset;
        for (var i = 0; i < dst.Length; i++)
            dst[i] = arr.RawBytes[off + i] != 0;
        return dst;
    }

    private static ushort[] ReadUInt16Array(NpyArray arr)
    {
        var dst = new ushort[arr.ElementCount];
        var span = arr.RawBytes.AsSpan(arr.DataOffset);
        var be = IsBigEndian(arr.Descr);
        var kind = arr.Descr[1];

        if (kind == 'u' && arr.ItemSize == 2)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 2, 2);
                dst[i] = be ? BinaryPrimitives.ReadUInt16BigEndian(slice) : BinaryPrimitives.ReadUInt16LittleEndian(slice);
            }
            return dst;
        }
        if (kind == 'u' && arr.ItemSize == 1)
        {
            for (var i = 0; i < dst.Length; i++)
                dst[i] = span[i];
            return dst;
        }
        if (kind == 'i' && arr.ItemSize == 4)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 4, 4);
                var val = be ? BinaryPrimitives.ReadInt32BigEndian(slice) : BinaryPrimitives.ReadInt32LittleEndian(slice);
                dst[i] = checked((ushort)val);
            }
            return dst;
        }

        throw new InvalidDataException($"Expected uint16-compatible dtype, got '{arr.Descr}'.");
    }

    private static short[] ReadInt16Array(NpyArray arr)
    {
        var dst = new short[arr.ElementCount];
        var span = arr.RawBytes.AsSpan(arr.DataOffset);
        var be = IsBigEndian(arr.Descr);
        var kind = arr.Descr[1];

        if (kind == 'i' && arr.ItemSize == 2)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 2, 2);
                dst[i] = be ? BinaryPrimitives.ReadInt16BigEndian(slice) : BinaryPrimitives.ReadInt16LittleEndian(slice);
            }
            return dst;
        }
        if (kind == 'i' && arr.ItemSize == 4)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 4, 4);
                var val = be ? BinaryPrimitives.ReadInt32BigEndian(slice) : BinaryPrimitives.ReadInt32LittleEndian(slice);
                dst[i] = checked((short)val);
            }
            return dst;
        }

        throw new InvalidDataException($"Expected int16-compatible dtype, got '{arr.Descr}'.");
    }

    private static int[] ReadInt32Array(NpyArray arr)
    {
        var dst = new int[arr.ElementCount];
        var span = arr.RawBytes.AsSpan(arr.DataOffset);
        var be = IsBigEndian(arr.Descr);
        var kind = arr.Descr[1];

        if (kind == 'i' && arr.ItemSize == 4)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 4, 4);
                dst[i] = be ? BinaryPrimitives.ReadInt32BigEndian(slice) : BinaryPrimitives.ReadInt32LittleEndian(slice);
            }
            return dst;
        }
        if (kind == 'i' && arr.ItemSize == 2)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 2, 2);
                dst[i] = be ? BinaryPrimitives.ReadInt16BigEndian(slice) : BinaryPrimitives.ReadInt16LittleEndian(slice);
            }
            return dst;
        }

        throw new InvalidDataException($"Expected int32-compatible dtype, got '{arr.Descr}'.");
    }

    private static float[] ReadFloat32Array(NpyArray arr)
    {
        var dst = new float[arr.ElementCount];
        var span = arr.RawBytes.AsSpan(arr.DataOffset);
        var be = IsBigEndian(arr.Descr);
        var kind = arr.Descr[1];

        if (kind == 'f' && arr.ItemSize == 4)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 4, 4);
                dst[i] = be ? BinaryPrimitives.ReadSingleBigEndian(slice) : BinaryPrimitives.ReadSingleLittleEndian(slice);
            }
            return dst;
        }
        if (kind == 'f' && arr.ItemSize == 2)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 2, 2);
                var bits = be ? BinaryPrimitives.ReadUInt16BigEndian(slice) : BinaryPrimitives.ReadUInt16LittleEndian(slice);
                dst[i] = (float)BitConverter.UInt16BitsToHalf(bits);
            }
            return dst;
        }
        if (kind == 'f' && arr.ItemSize == 8)
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * 8, 8);
                dst[i] = (float)(be ? BinaryPrimitives.ReadDoubleBigEndian(slice) : BinaryPrimitives.ReadDoubleLittleEndian(slice));
            }
            return dst;
        }

        throw new InvalidDataException($"Expected float16/float32/float64 dtype, got '{arr.Descr}'.");
    }

    private static string[] ReadStringArray(NpyArray arr, bool lower)
    {
        var dst = new string[arr.ElementCount];
        var kind = arr.Descr[1];
        var itemSize = arr.ItemSize;
        var span = arr.RawBytes.AsSpan(arr.DataOffset);

        if (kind == 'S')
        {
            for (var i = 0; i < dst.Length; i++)
            {
                var slice = span.Slice(i * itemSize, itemSize);
                var len = itemSize;
                while (len > 0 && slice[len - 1] == 0)
                    len--;
                var s = Encoding.UTF8.GetString(slice[..len]);
                dst[i] = lower ? s.ToLowerInvariant() : s;
            }
            return dst;
        }

        if (kind == 'U')
        {
            var be = IsBigEndian(arr.Descr);
            var charCount = itemSize / 4;
            var sb = new StringBuilder(charCount);
            for (var i = 0; i < dst.Length; i++)
            {
                sb.Clear();
                var row = span.Slice(i * itemSize, itemSize);
                var effectiveLen = charCount;
                while (effectiveLen > 0)
                {
                    var cp = be
                        ? BinaryPrimitives.ReadInt32BigEndian(row.Slice((effectiveLen - 1) * 4, 4))
                        : BinaryPrimitives.ReadInt32LittleEndian(row.Slice((effectiveLen - 1) * 4, 4));
                    if (cp != 0)
                        break;
                    effectiveLen--;
                }
                for (var c = 0; c < effectiveLen; c++)
                {
                    var cp = be
                        ? BinaryPrimitives.ReadInt32BigEndian(row.Slice(c * 4, 4))
                        : BinaryPrimitives.ReadInt32LittleEndian(row.Slice(c * 4, 4));
                    sb.Append(char.ConvertFromUtf32(cp));
                }
                var s = sb.ToString();
                dst[i] = lower ? s.ToLowerInvariant() : s;
            }
            return dst;
        }

        throw new InvalidDataException($"Expected |S or <U string dtype, got '{arr.Descr}'.");
    }
}
