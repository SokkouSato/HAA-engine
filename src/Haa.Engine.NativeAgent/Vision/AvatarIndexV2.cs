using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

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
        for (var p = 0; p < ys.Length; p++)
        {
            if (ys[p] >= 16 || xs[p] >= 16)
                throw new ArgumentOutOfRangeException(nameof(ys), $"Chroma bank coordinate ({ys[p]}, {xs[p]}) must be < 16.");
        }
        for (var m = 0; m < memberCharIndices.Length; m++)
        {
            if (memberCharIndices[m] < 0)
                throw new ArgumentOutOfRangeException(nameof(memberCharIndices), $"Member char index {memberCharIndices[m]} must be non-negative.");
        }
        var requiredProtoLen = checked((long)memberCharIndices.Length * ys.Length * 2);
        if (memberProtos.Length < requiredProtoLen)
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
public sealed unsafe class AvatarIndexV2 : IDisposable
{
    public const int Y24Dim = 576;
    public const int C8Dim = 128;
    public const int FeatureDim = 704;
    public const uint FlatBinaryLayoutVersion = 1;
    private const int HeaderSizeBytes = 64;
    private const int SectionCount = 26;
    private const int HeaderAndDirectorySize = 512; // 64 + 26 * 16 = 480, padded to 512 (64-byte aligned)
    private static readonly byte[] FlatBinaryMagic = [(byte)'H', (byte)'A', (byte)'A', (byte)'V', (byte)'2', (byte)'B', (byte)'0', (byte)'1'];
    private static readonly byte[] ZeroPad64 = new byte[64];

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private SafeMemoryMappedViewHandle? _viewHandle;
    private byte* _mappedPtr;
    private long _mappedLength;
    private int _pinRefCount;
    private int _disposedFlag;
    private bool _disposed => Volatile.Read(ref _disposedFlag) != 0;

    public readonly struct ReadLease : IDisposable
    {
        private readonly AvatarIndexV2? _owner;

        internal ReadLease(AvatarIndexV2? owner) => _owner = owner;

        public void Dispose() => _owner?.ReleaseRef(disposing: true);
    }

    private readonly long _charY24Offset, _charY24Len;
    private readonly long _charC8Offset, _charC8Len;
    private readonly long _svdBasisTOffset, _svdBasisTLen;
    private readonly long _arSvdBasisTOffset, _arSvdBasisTLen;
    private readonly long _charProjScaledOffset, _charProjScaledLen;
    private readonly long _arY24Offset, _arY24Len;
    private readonly long _arC8Offset, _arC8Len;
    private readonly long _arProjScaledOffset, _arProjScaledLen;

    private byte[]? _charY24;
    private sbyte[]? _charC8;
    private float[]? _svdBasisT;
    private float[]? _arSvdBasisT;
    private float[]? _charProjScaled;
    private byte[]? _arY24;
    private sbyte[]? _arC8;
    private float[]? _arProjScaled;

    public string SourcePath { get; }
    public short FormatVersion { get; }
    public bool IsMemoryMapped => _mmf is not null;

    public int CharCount { get; }
    public int ArCount { get; }
    public int CharSvdDim { get; }
    public int ArSvdDim { get; }

    public byte[] CharY24 => _charY24 ??= ReadMappedBytes(_charY24Offset, _charY24Len);
    public sbyte[] CharC8 => _charC8 ??= ReadMappedSBytes(_charC8Offset, _charC8Len);

    /// <summary>Transposed SVD basis (CharSvdDim x 704) for contiguous SIMD dot products with q_vec.</summary>
    public float[] SvdBasisT => _svdBasisT ??= ReadMappedFloats(_svdBasisTOffset, _svdBasisTLen);
    /// <summary>Transposed AR SVD basis (ArSvdDim x 704) for contiguous SIMD dot products with q_vec.</summary>
    public float[] ArSvdBasisT => _arSvdBasisT ??= ReadMappedFloats(_arSvdBasisTOffset, _arSvdBasisTLen);

    public sbyte[] CharProj { get; }
    public float[] CharProjScale { get; }
    /// <summary>Pre-scaled float32 coarse projection table (CharCount x CharSvdDim, ~0.76 MiB) for fast SIMD scan.</summary>
    internal float[] CharProjScaled => _charProjScaled ??= ReadMappedFloats(_charProjScaledOffset, _charProjScaledLen);

    public sbyte[] ArProj { get; }
    public float[] ArProjScale { get; }
    internal float[] ArProjScaled => _arProjScaled ??= ReadMappedFloats(_arProjScaledOffset, _arProjScaledLen);

    public ReadOnlySpan<byte> CharY24Span => _charY24 is not null ? _charY24 : GetMappedSpan<byte>(_charY24Offset, _charY24Len);
    public ReadOnlySpan<sbyte> CharC8Span => _charC8 is not null ? _charC8 : GetMappedSpan<sbyte>(_charC8Offset, _charC8Len);
    public ReadOnlySpan<float> SvdBasisTSpan => _svdBasisT is not null ? _svdBasisT : GetMappedSpan<float>(_svdBasisTOffset, _svdBasisTLen);
    public ReadOnlySpan<float> ArSvdBasisTSpan => _arSvdBasisT is not null ? _arSvdBasisT : GetMappedSpan<float>(_arSvdBasisTOffset, _arSvdBasisTLen);
    public ReadOnlySpan<float> CharProjScaledSpan => _charProjScaled is not null ? _charProjScaled : GetMappedSpan<float>(_charProjScaledOffset, _charProjScaledLen);
    public ReadOnlySpan<byte> ArY24Span => _arY24 is not null ? _arY24 : GetMappedSpan<byte>(_arY24Offset, _arY24Len);
    public ReadOnlySpan<sbyte> ArC8Span => _arC8 is not null ? _arC8 : GetMappedSpan<sbyte>(_arC8Offset, _arC8Len);
    public ReadOnlySpan<float> ArProjScaledSpan => _arProjScaled is not null ? _arProjScaled : GetMappedSpan<float>(_arProjScaledOffset, _arProjScaledLen);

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

    public byte[] ArY24 => _arY24 ??= ReadMappedBytes(_arY24Offset, _arY24Len);
    public sbyte[] ArC8 => _arC8 ??= ReadMappedSBytes(_arC8Offset, _arC8Len);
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
        _charY24 = charY24;
        _charC8 = charC8;
        CharCount = charY24.Length / Y24Dim;
        CharSvdDim = charSvdDim;
        ArSvdDim = arSvdDim;
        _svdBasisT = TransposeRowMajor(svdBasisRowMajor, FeatureDim, charSvdDim);
        _arSvdBasisT = TransposeRowMajor(arSvdBasisRowMajor, FeatureDim, arSvdDim);

        CharProj = charProj;
        CharProjScale = charProjScale;
        _charProjScaled = BuildScaledProj(charProj, charProjScale, CharCount, charSvdDim);

        _arY24 = arY24;
        _arC8 = arC8;
        ArCount = arY24.Length / Y24Dim;
        ArProj = arProj;
        ArProjScale = arProjScale;
        _arProjScaled = BuildScaledProj(arProj, arProjScale, ArCount, arSvdDim);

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

    private AvatarIndexV2(
        string sourcePath,
        short formatVersion,
        int charCount,
        int arCount,
        int charSvdDim,
        int arSvdDim,
        MemoryMappedFile mmf,
        MemoryMappedViewAccessor accessor,
        byte* mappedPtr,
        long mappedLength,
        (long Offset, long Length) charY24Range,
        (long Offset, long Length) charC8Range,
        (long Offset, long Length) svdBasisTRange,
        (long Offset, long Length) arSvdBasisTRange,
        (long Offset, long Length) charProjScaledRange,
        (long Offset, long Length) arY24Range,
        (long Offset, long Length) arC8Range,
        (long Offset, long Length) arProjScaledRange,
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
        string[] arKeys,
        string[] arTemplates)
    {
        SourcePath = sourcePath;
        FormatVersion = formatVersion;
        CharCount = charCount;
        ArCount = arCount;
        CharSvdDim = charSvdDim;
        ArSvdDim = arSvdDim;
        _mmf = mmf;
        _accessor = accessor;
        _viewHandle = accessor?.SafeMemoryMappedViewHandle;
        _mappedPtr = mappedPtr;
        _mappedLength = mappedLength;
        _pinRefCount = mappedPtr is not null ? 1 : 0;
        _charY24Offset = charY24Range.Offset; _charY24Len = charY24Range.Length;
        _charC8Offset = charC8Range.Offset; _charC8Len = charC8Range.Length;
        _svdBasisTOffset = svdBasisTRange.Offset; _svdBasisTLen = svdBasisTRange.Length;
        _arSvdBasisTOffset = arSvdBasisTRange.Offset; _arSvdBasisTLen = arSvdBasisTRange.Length;
        _charProjScaledOffset = charProjScaledRange.Offset; _charProjScaledLen = charProjScaledRange.Length;
        _arY24Offset = arY24Range.Offset; _arY24Len = arY24Range.Length;
        _arC8Offset = arC8Range.Offset; _arC8Len = arC8Range.Length;
        _arProjScaledOffset = arProjScaledRange.Offset; _arProjScaledLen = arProjScaledRange.Length;

        CharProj = charProj;
        CharProjScale = charProjScale;
        ArProj = arProj;
        ArProjScale = arProjScale;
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

    ~AvatarIndexV2()
    {
        Dispose(disposing: false);
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    public ReadLease EnterReadLease()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AvatarIndexV2));

        if (_mappedPtr is null || _viewHandle is null)
            return default;

        while (true)
        {
            var count = Volatile.Read(ref _pinRefCount);
            if (count <= 0 || _disposed)
                throw new ObjectDisposedException(nameof(AvatarIndexV2));
            if (Interlocked.CompareExchange(ref _pinRefCount, count + 1, count) == count)
            {
                if (_disposed)
                {
                    ReleaseRef(disposing: true);
                    throw new ObjectDisposedException(nameof(AvatarIndexV2));
                }
                return new ReadLease(this);
            }
        }
    }

    private void ReleaseRef(bool disposing)
    {
        if (Interlocked.Decrement(ref _pinRefCount) != 0)
            return;

        var viewHandle = Interlocked.Exchange(ref _viewHandle, null);
        _mappedPtr = null;
        if (viewHandle is not null)
        {
            try { viewHandle.ReleasePointer(); } catch { }
        }
        if (disposing)
        {
            var accessor = Interlocked.Exchange(ref _accessor, null);
            var mmf = Interlocked.Exchange(ref _mmf, null);
            try { accessor?.Dispose(); } catch { }
            try { mmf?.Dispose(); } catch { }
        }
    }

    private void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;
        if (_viewHandle is not null)
            ReleaseRef(disposing);
    }

    private ReadOnlySpan<T> GetMappedSpan<T>(long offset, long byteLen) where T : unmanaged
    {
        if (Volatile.Read(ref _pinRefCount) <= 0)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            throw new InvalidOperationException("AvatarIndexV2 memory-mapped view is invalid or disposed.");
        }
        var ptr = _mappedPtr;
        if (ptr is null || offset < 0 || byteLen < 0 || offset > _mappedLength || byteLen > _mappedLength - offset)
            throw new InvalidOperationException("AvatarIndexV2 memory-mapped view is invalid or disposed.");
        if (byteLen == 0)
            return ReadOnlySpan<T>.Empty;
        var count = checked((int)(byteLen / sizeof(T)));
        return new ReadOnlySpan<T>(ptr + offset, count);
    }

    private byte[] ReadMappedBytes(long offset, long byteLen) => GetMappedSpan<byte>(offset, byteLen).ToArray();
    private sbyte[] ReadMappedSBytes(long offset, long byteLen) => GetMappedSpan<sbyte>(offset, byteLen).ToArray();
    private float[] ReadMappedFloats(long offset, long byteLen) => GetMappedSpan<float>(offset, byteLen).ToArray();

    public static string? ResolveIndexPath(string? workspaceRoot = null, string? explicitPath = null, string? assetsDirectory = null)
        => new NativeAssetLocator(workspaceRoot, assetsDirectory).ResolveAvatarIndexPath(explicitPath);

    public static AvatarIndexV2? TryLoad(string? indexPath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(indexPath) || !File.Exists(indexPath))
        {
            error = $"Avatar v2 index file not found: '{indexPath ?? ""}'.";
            return null;
        }

        try
        {
            return Load(indexPath);
        }
        catch (Exception ex)
        {
            error = $"Failed to load avatar v2 index '{indexPath}': {ex.Message}";
            return null;
        }
    }

    public static AvatarIndexV2 Load(string indexPath)
    {
        if (string.IsNullOrWhiteSpace(indexPath))
            throw new ArgumentException("Index path must be non-empty.", nameof(indexPath));
        if (!File.Exists(indexPath))
            throw new FileNotFoundException($"Avatar v2 index not found: {indexPath}", indexPath);

        if (HasFlatBinaryMagic(indexPath) || indexPath.EndsWith(".hbin", StringComparison.OrdinalIgnoreCase))
            return LoadFlatBinary(indexPath);

        return LoadNpz(indexPath);
    }

    private static bool HasFlatBinaryMagic(string path)
    {
        try
        {
            Span<byte> head = stackalloc byte[8];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var read = fs.Read(head);
            return read == 8 && head.SequenceEqual(FlatBinaryMagic);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Writes a deterministic 64-byte-aligned flat binary file (.hbin) suitable for zero-LOH
    /// MemoryMappedFile loading via <see cref="LoadFlatBinary"/>.
    /// </summary>
    public void SaveFlatBinary(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Output path must be non-empty.", nameof(outputPath));

        var fullPath = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var isLowstarBytes = new byte[CharIsLowstar.Length];
        for (var i = 0; i < CharIsLowstar.Length; i++)
            isLowstarBytes[i] = CharIsLowstar[i] ? (byte)1 : (byte)0;

        byte[] metaBlob;
        using (var metaMs = new MemoryStream())
        using (var metaBw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            WriteStringArray(metaBw, CharNameVocab);
            WriteStringArray(metaBw, CharElemVocab);
            WriteStringArray(metaBw, CharSkinVocab);
            WriteStringArray(metaBw, CharTemplates);
            WriteStringArray(metaBw, GroupKeys);
            WriteStringArray(metaBw, FamilyKeys);
            WriteStringArray(metaBw, ArKeys);
            WriteStringArray(metaBw, ArTemplates);
            metaBw.Write(BankByGroup.Count);
            foreach (var kv in BankByGroup.OrderBy(p => p.Key))
            {
                var bank = kv.Value;
                metaBw.Write(kv.Key);
                metaBw.Write(bank.Ys.Length);
                metaBw.Write(bank.Ys);
                metaBw.Write(bank.Xs);
                metaBw.Write(bank.MemberCharIndices.Length);
                WriteSpan(metaBw, MemoryMarshal.AsBytes(bank.MemberCharIndices.AsSpan()));
                metaBw.Write(bank.MemberProtos.Length);
                WriteSpan(metaBw, MemoryMarshal.AsBytes(bank.MemberProtos.AsSpan()));
            }
            metaBw.Flush();
            metaBlob = metaMs.ToArray();
        }

        long[] lengths =
        [
            CharY24Span.Length,
            MemoryMarshal.AsBytes(CharC8Span).Length,
            MemoryMarshal.AsBytes(SvdBasisTSpan).Length,
            MemoryMarshal.AsBytes(ArSvdBasisTSpan).Length,
            MemoryMarshal.AsBytes(CharProj.AsSpan()).Length,
            MemoryMarshal.AsBytes(CharProjScale.AsSpan()).Length,
            MemoryMarshal.AsBytes(CharProjScaledSpan).Length,
            ArY24Span.Length,
            MemoryMarshal.AsBytes(ArC8Span).Length,
            MemoryMarshal.AsBytes(ArProj.AsSpan()).Length,
            MemoryMarshal.AsBytes(ArProjScale.AsSpan()).Length,
            MemoryMarshal.AsBytes(ArProjScaledSpan).Length,
            MemoryMarshal.AsBytes(CharNameIdx.AsSpan()).Length,
            MemoryMarshal.AsBytes(CharIds.AsSpan()).Length,
            CharElemIdx.Length,
            CharSkinIdx.Length,
            isLowstarBytes.Length,
            MemoryMarshal.AsBytes(CharGroupIds.AsSpan()).Length,
            MemoryMarshal.AsBytes(CharFamilyIds.AsSpan()).Length,
            MemoryMarshal.AsBytes(CharIdentityIds.AsSpan()).Length,
            MemoryMarshal.AsBytes(GroupMemberOffsets.AsSpan()).Length,
            MemoryMarshal.AsBytes(GroupMemberIndices.AsSpan()).Length,
            MemoryMarshal.AsBytes(ColorcheckCharToPos.AsSpan()).Length,
            ColorcheckMaskBits.Length,
            MemoryMarshal.AsBytes(ColorcheckRefEnergy.AsSpan()).Length,
            metaBlob.Length
        ];

        var offsets = new long[SectionCount];
        long cursor = HeaderAndDirectorySize;
        for (var i = 0; i < SectionCount; i++)
        {
            cursor = Align64(cursor);
            offsets[i] = cursor;
            cursor += lengths[i];
        }
        var totalBytes = cursor;

        var tmpPath = fullPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                Span<byte> header = stackalloc byte[HeaderAndDirectorySize];
                header.Clear();
                FlatBinaryMagic.CopyTo(header[..8]);
                BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), FlatBinaryLayoutVersion);
                BinaryPrimitives.WriteInt16LittleEndian(header.Slice(12, 2), FormatVersion);
                BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(14, 2), SectionCount);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16, 4), CharCount);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(20, 4), ArCount);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), CharSvdDim);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), ArSvdDim);
                BinaryPrimitives.WriteInt32LittleEndian(header.Slice(32, 4), BankByGroup.Count);
                BinaryPrimitives.WriteInt64LittleEndian(header.Slice(36, 8), totalBytes);

                for (var i = 0; i < SectionCount; i++)
                {
                    var entryPos = HeaderSizeBytes + i * 16;
                    BinaryPrimitives.WriteInt64LittleEndian(header.Slice(entryPos, 8), offsets[i]);
                    BinaryPrimitives.WriteInt64LittleEndian(header.Slice(entryPos + 8, 8), lengths[i]);
                }

                fs.Write(header);
                long pos = HeaderAndDirectorySize;

                void WriteAligned(int idx, ReadOnlySpan<byte> data)
                {
                    var gap = offsets[idx] - pos;
                    if (gap > 0)
                    {
                        fs.Write(ZeroPad64, 0, (int)gap);
                        pos += gap;
                    }
                    if (!data.IsEmpty)
                        fs.Write(data);
                    pos += data.Length;
                }

                WriteAligned(0, CharY24Span);
                WriteAligned(1, MemoryMarshal.AsBytes(CharC8Span));
                WriteAligned(2, MemoryMarshal.AsBytes(SvdBasisTSpan));
                WriteAligned(3, MemoryMarshal.AsBytes(ArSvdBasisTSpan));
                WriteAligned(4, MemoryMarshal.AsBytes(CharProj.AsSpan()));
                WriteAligned(5, MemoryMarshal.AsBytes(CharProjScale.AsSpan()));
                WriteAligned(6, MemoryMarshal.AsBytes(CharProjScaledSpan));
                WriteAligned(7, ArY24Span);
                WriteAligned(8, MemoryMarshal.AsBytes(ArC8Span));
                WriteAligned(9, MemoryMarshal.AsBytes(ArProj.AsSpan()));
                WriteAligned(10, MemoryMarshal.AsBytes(ArProjScale.AsSpan()));
                WriteAligned(11, MemoryMarshal.AsBytes(ArProjScaledSpan));
                WriteAligned(12, MemoryMarshal.AsBytes(CharNameIdx.AsSpan()));
                WriteAligned(13, MemoryMarshal.AsBytes(CharIds.AsSpan()));
                WriteAligned(14, CharElemIdx);
                WriteAligned(15, CharSkinIdx);
                WriteAligned(16, isLowstarBytes);
                WriteAligned(17, MemoryMarshal.AsBytes(CharGroupIds.AsSpan()));
                WriteAligned(18, MemoryMarshal.AsBytes(CharFamilyIds.AsSpan()));
                WriteAligned(19, MemoryMarshal.AsBytes(CharIdentityIds.AsSpan()));
                WriteAligned(20, MemoryMarshal.AsBytes(GroupMemberOffsets.AsSpan()));
                WriteAligned(21, MemoryMarshal.AsBytes(GroupMemberIndices.AsSpan()));
                WriteAligned(22, MemoryMarshal.AsBytes(ColorcheckCharToPos.AsSpan()));
                WriteAligned(23, ColorcheckMaskBits);
                WriteAligned(24, MemoryMarshal.AsBytes(ColorcheckRefEnergy.AsSpan()));
                WriteAligned(25, metaBlob);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static AvatarIndexV2 LoadFlatBinary(string hbinPath)
    {
        if (string.IsNullOrWhiteSpace(hbinPath))
            throw new ArgumentException("Index path must be non-empty.", nameof(hbinPath));
        if (!File.Exists(hbinPath))
            throw new FileNotFoundException($"Avatar v2 flat binary index not found: {hbinPath}", hbinPath);

        var fullPath = Path.GetFullPath(hbinPath);
        FileStream? fs = null;
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? accessor = null;
        byte* mappedPtr = null;
        var ptrAcquired = false;

        try
        {
            fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var fileLen = fs.Length;
            if (fileLen < HeaderAndDirectorySize)
                throw new InvalidDataException($"Truncated flat binary header in '{fullPath}' ({fileLen} bytes).");

            mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
            fs = null; // owned by mmf
            accessor = mmf.CreateViewAccessor(0, fileLen, MemoryMappedFileAccess.Read);
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref mappedPtr);
            ptrAcquired = true;

            var head = new ReadOnlySpan<byte>(mappedPtr, HeaderAndDirectorySize);
            if (!head[..8].SequenceEqual(FlatBinaryMagic))
                throw new InvalidDataException($"Invalid flat binary magic in '{fullPath}'.");

            var layoutVer = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(8, 4));
            if (layoutVer != FlatBinaryLayoutVersion)
                throw new InvalidDataException($"Unsupported flat binary layout version {layoutVer}.");

            var formatVersion = BinaryPrimitives.ReadInt16LittleEndian(head.Slice(12, 2));
            var secCount = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(14, 2));
            if (secCount != SectionCount)
                throw new InvalidDataException($"Unexpected flat binary section count {secCount} (expected {SectionCount}).");

            var charCount = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(16, 4));
            var arCount = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(20, 4));
            var charSvdDim = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(24, 4));
            var arSvdDim = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(28, 4));
            var bankCount = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(32, 4));
            var totalBytes = BinaryPrimitives.ReadInt64LittleEndian(head.Slice(36, 8));

            if (charCount < 0 || arCount < 0 || charSvdDim <= 0 || arSvdDim <= 0 || bankCount < 0)
                throw new InvalidDataException("Invalid negative/zero dimension in flat binary header.");
            if (totalBytes != fileLen)
                throw new InvalidDataException($"Flat binary size mismatch: header={totalBytes}, file={fileLen}.");

            var ranges = new (long Offset, long Length)[SectionCount];
            long prevEnd = HeaderAndDirectorySize;
            for (var i = 0; i < SectionCount; i++)
            {
                var entryPos = HeaderSizeBytes + i * 16;
                var off = BinaryPrimitives.ReadInt64LittleEndian(head.Slice(entryPos, 8));
                var len = BinaryPrimitives.ReadInt64LittleEndian(head.Slice(entryPos + 8, 8));
                if (off < prevEnd || off < 0 || len < 0 || (off & 63) != 0 || off > fileLen || len > fileLen - off)
                    throw new InvalidDataException($"Invalid section {i} range [{off}, +{len}) in flat binary.");
                ranges[i] = (off, len);
                prevEnd = off + len;
            }

            void RequireBytes(int idx, long expected)
            {
                if (ranges[idx].Length != expected)
                    throw new InvalidDataException($"Section {idx} length mismatch: expected {expected}, got {ranges[idx].Length}.");
            }

            RequireBytes(0, checked((long)charCount * Y24Dim));
            RequireBytes(1, checked((long)charCount * C8Dim));
            RequireBytes(2, checked((long)charSvdDim * FeatureDim * 4));
            RequireBytes(3, checked((long)arSvdDim * FeatureDim * 4));
            RequireBytes(4, checked((long)charCount * charSvdDim));
            RequireBytes(5, checked((long)charCount * 4));
            RequireBytes(6, checked((long)charCount * charSvdDim * 4));
            RequireBytes(7, checked((long)arCount * Y24Dim));
            RequireBytes(8, checked((long)arCount * C8Dim));
            RequireBytes(9, checked((long)arCount * arSvdDim));
            RequireBytes(10, checked((long)arCount * 4));
            RequireBytes(11, checked((long)arCount * arSvdDim * 4));
            RequireBytes(12, checked((long)charCount * 2));
            RequireBytes(13, checked((long)charCount * 2));
            RequireBytes(14, charCount);
            RequireBytes(15, charCount);
            RequireBytes(16, charCount);
            RequireBytes(17, checked((long)charCount * 2));
            RequireBytes(18, checked((long)charCount * 2));
            RequireBytes(19, checked((long)charCount * 2));
            RequireBytes(22, checked((long)charCount * 2));
            if (ranges[20].Length % 4 != 0 || ranges[21].Length % 4 != 0 || ranges[23].Length % 32 != 0 || ranges[24].Length % 4 != 0)
                throw new InvalidDataException("Unaligned variable-length section in flat binary.");

            T[] CopySection<T>(int idx) where T : unmanaged
            {
                var byteLen = ranges[idx].Length;
                if (byteLen == 0)
                    return [];
                var span = new ReadOnlySpan<T>(mappedPtr + ranges[idx].Offset, checked((int)(byteLen / sizeof(T))));
                return span.ToArray();
            }

            var charProj = CopySection<sbyte>(4);
            var charProjScale = CopySection<float>(5);
            var arProj = CopySection<sbyte>(9);
            var arProjScale = CopySection<float>(10);
            var charNameIdx = CopySection<ushort>(12);
            var charIds = CopySection<short>(13);
            var charElemIdx = CopySection<byte>(14);
            var charSkinIdx = CopySection<byte>(15);
            var isLowstarBytes = new ReadOnlySpan<byte>(mappedPtr + ranges[16].Offset, charCount);
            var charIsLowstar = new bool[charCount];
            for (var i = 0; i < charCount; i++)
                charIsLowstar[i] = isLowstarBytes[i] != 0;
            var charGroupIds = CopySection<short>(17);
            var charFamilyIds = CopySection<short>(18);
            var charIdentityIds = CopySection<short>(19);
            var groupMemberOffsets = CopySection<int>(20);
            var groupMemberIndices = CopySection<int>(21);
            var ccCharToPos = CopySection<short>(22);
            var ccMaskBits = CopySection<byte>(23);
            var ccRefEnergy = CopySection<float>(24);

            string[] charNameVocab, charElemVocab, charSkinVocab, charTemplates, groupKeys, familyKeys, arKeys, arTemplates;
            var bankByGroup = new Dictionary<int, AvatarChromaBank>(bankCount);
            var metaSpan = new ReadOnlySpan<byte>(mappedPtr + ranges[25].Offset, checked((int)ranges[25].Length));
            var metaOff = 0;
            charNameVocab = ReadStringArray(metaSpan, ref metaOff);
            charElemVocab = ReadStringArray(metaSpan, ref metaOff);
            charSkinVocab = ReadStringArray(metaSpan, ref metaOff);
            charTemplates = ReadStringArray(metaSpan, ref metaOff);
            groupKeys = ReadStringArray(metaSpan, ref metaOff);
            familyKeys = ReadStringArray(metaSpan, ref metaOff);
            arKeys = ReadStringArray(metaSpan, ref metaOff);
            arTemplates = ReadStringArray(metaSpan, ref metaOff);
            var actualBankCount = ReadInt32(metaSpan, ref metaOff);
            if (actualBankCount < 0 || actualBankCount != bankCount)
                throw new InvalidDataException($"Chroma bank count mismatch: {actualBankCount} vs {bankCount}.");

            for (var b = 0; b < actualBankCount; b++)
            {
                var gid = ReadInt32(metaSpan, ref metaOff);
                var nPts = ReadInt32(metaSpan, ref metaOff);
                if (nPts < 0 || nPts > 256)
                    throw new InvalidDataException($"Invalid chroma bank point count {nPts}.");
                var ys = ReadExactBytes(metaSpan, ref metaOff, nPts);
                var xs = ReadExactBytes(metaSpan, ref metaOff, nPts);
                var mCount = ReadInt32(metaSpan, ref metaOff);
                if (mCount < 0)
                    throw new InvalidDataException($"Invalid chroma bank member count {mCount}.");
                var mIndices = ReadExactUnmanaged<int>(metaSpan, ref metaOff, mCount);
                var protoLen = ReadInt32(metaSpan, ref metaOff);
                if (protoLen < checked(mCount * nPts * 2))
                    throw new InvalidDataException($"Invalid chroma bank proto length {protoLen}.");
                var protos = ReadExactUnmanaged<sbyte>(metaSpan, ref metaOff, protoLen);
                bankByGroup[gid] = new AvatarChromaBank(ys, xs, mIndices, protos);
            }

            if (charTemplates.Length != charCount || arKeys.Length != arCount || arTemplates.Length != arCount)
                throw new InvalidDataException("Metadata string table length mismatch in flat binary.");
            for (var i = 0; i < charCount; i++)
            {
                if (charNameIdx[i] >= charNameVocab.Length || charElemIdx[i] >= charElemVocab.Length || charSkinIdx[i] >= charSkinVocab.Length)
                    throw new InvalidDataException($"Vocab index out of range at char {i} in flat binary.");
            }

            ValidateCrossTableInvariants(
                charCount,
                groupMemberOffsets,
                groupMemberIndices,
                groupKeys,
                charGroupIds,
                bankByGroup,
                ccCharToPos,
                ccRefEnergy,
                ccMaskBits);

            var result = new AvatarIndexV2(
                sourcePath: fullPath,
                formatVersion: formatVersion,
                charCount: charCount,
                arCount: arCount,
                charSvdDim: charSvdDim,
                arSvdDim: arSvdDim,
                mmf: mmf,
                accessor: accessor,
                mappedPtr: mappedPtr,
                mappedLength: fileLen,
                charY24Range: ranges[0],
                charC8Range: ranges[1],
                svdBasisTRange: ranges[2],
                arSvdBasisTRange: ranges[3],
                charProjScaledRange: ranges[6],
                arY24Range: ranges[7],
                arC8Range: ranges[8],
                arProjScaledRange: ranges[11],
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
                arKeys: arKeys,
                arTemplates: arTemplates);

            // Ownership transferred to AvatarIndexV2
            mmf = null;
            accessor = null;
            ptrAcquired = false;
            return result;
        }
        finally
        {
            if (ptrAcquired && accessor is not null)
            {
                try { accessor.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
            }
            accessor?.Dispose();
            mmf?.Dispose();
            fs?.Dispose();
        }
    }

    private static void ValidateCrossTableInvariants(
        int charCount,
        int[] groupMemberOffsets,
        int[] groupMemberIndices,
        string[] groupKeys,
        short[] charGroupIds,
        IReadOnlyDictionary<int, AvatarChromaBank> bankByGroup,
        short[] ccCharToPos,
        float[] ccRefEnergy,
        byte[] ccMaskBits)
    {
        if (groupMemberOffsets.Length < 1 || groupMemberOffsets[0] != 0)
            throw new InvalidDataException("groupMemberOffsets must have length >= 1 and start at 0.");
        if (groupKeys.Length > 0 && groupMemberOffsets.Length != groupKeys.Length + 1)
            throw new InvalidDataException($"groupMemberOffsets length {groupMemberOffsets.Length} does not match groupKeys length + 1 ({groupKeys.Length + 1}).");

        for (var g = 0; g < groupMemberOffsets.Length; g++)
        {
            var off = groupMemberOffsets[g];
            if (off < 0 || off > groupMemberIndices.Length)
                throw new InvalidDataException($"groupMemberOffsets[{g}]={off} out of range [0, {groupMemberIndices.Length}].");
            if (g > 0 && off < groupMemberOffsets[g - 1])
                throw new InvalidDataException($"groupMemberOffsets is not monotonic at index {g}: {groupMemberOffsets[g - 1]} > {off}.");
        }

        for (var p = 0; p < groupMemberIndices.Length; p++)
        {
            if ((uint)groupMemberIndices[p] >= (uint)charCount)
                throw new InvalidDataException($"groupMemberIndices[{p}]={groupMemberIndices[p]} out of range [0, {charCount}).");
        }

        var maxGroupCount = groupMemberOffsets.Length - 1;
        for (var i = 0; i < charCount; i++)
        {
            if (charGroupIds[i] < 0 || charGroupIds[i] >= maxGroupCount)
                throw new InvalidDataException($"charGroupIds[{i}]={charGroupIds[i]} out of range [0, {maxGroupCount}).");
        }

        foreach (var bank in bankByGroup.Values)
        {
            for (var p = 0; p < bank.Ys.Length; p++)
            {
                if (bank.Ys[p] >= 16 || bank.Xs[p] >= 16)
                    throw new InvalidDataException($"Chroma bank coordinate ({bank.Ys[p]}, {bank.Xs[p]}) must be < 16.");
            }
            for (var m = 0; m < bank.MemberCharIndices.Length; m++)
            {
                if ((uint)bank.MemberCharIndices[m] >= (uint)charCount)
                    throw new InvalidDataException($"Chroma bank member index {bank.MemberCharIndices[m]} out of range [0, {charCount}).");
            }
            var requiredProtos = checked((long)bank.MemberCharIndices.Length * bank.Ys.Length * 2);
            if (bank.MemberProtos.Length < requiredProtos)
                throw new InvalidDataException($"Chroma bank MemberProtos length {bank.MemberProtos.Length} is smaller than required {requiredProtos}.");
        }

        if (ccCharToPos.Length != charCount)
            throw new InvalidDataException($"colorcheckCharToPos length {ccCharToPos.Length} does not match charCount {charCount}.");
        for (var i = 0; i < ccCharToPos.Length; i++)
        {
            var pos = ccCharToPos[i];
            if (pos != -1 && (uint)pos >= (uint)ccRefEnergy.Length)
                throw new InvalidDataException($"colorcheckCharToPos[{i}]={pos} out of range [-1, {ccRefEnergy.Length}).");
        }
        var expectedMaskLen = checked(ccRefEnergy.Length * 32);
        if (ccMaskBits.Length != expectedMaskLen)
            throw new InvalidDataException($"colorcheckMaskBits length {ccMaskBits.Length} does not match expected {expectedMaskLen}.");
    }

    private static long Align64(long value) => (value + 63L) & ~63L;

    private static void WriteSpan(BinaryWriter bw, ReadOnlySpan<byte> data)
    {
        if (data.Length > 0)
            bw.Write(data);
    }

    private static void WriteStringArray(BinaryWriter bw, string[] values)
    {
        bw.Write(values.Length);
        foreach (var s in values)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? "");
            bw.Write(bytes.Length);
            bw.Write(bytes);
        }
    }

    private static int ReadInt32(ReadOnlySpan<byte> src, ref int offset)
    {
        if (offset < 0 || offset + 4 > src.Length)
            throw new InvalidDataException("Truncated metadata section in flat binary.");
        var val = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(offset, 4));
        offset += 4;
        return val;
    }

    private static byte[] ReadExactBytes(ReadOnlySpan<byte> src, ref int offset, int count)
    {
        if (count < 0 || offset < 0 || offset + count > src.Length)
            throw new InvalidDataException("Truncated byte array in flat binary metadata.");
        var dst = src.Slice(offset, count).ToArray();
        offset += count;
        return dst;
    }

    private static T[] ReadExactUnmanaged<T>(ReadOnlySpan<byte> src, ref int offset, int count) where T : unmanaged
    {
        var byteLen = checked(count * sizeof(T));
        if (count < 0 || offset < 0 || offset + byteLen > src.Length)
            throw new InvalidDataException("Truncated typed array in flat binary metadata.");
        var dst = new T[count];
        if (byteLen > 0)
            src.Slice(offset, byteLen).CopyTo(MemoryMarshal.AsBytes(dst.AsSpan()));
        offset += byteLen;
        return dst;
    }

    private static string[] ReadStringArray(ReadOnlySpan<byte> src, ref int offset)
    {
        var count = ReadInt32(src, ref offset);
        if (count < 0 || count > 1_000_000)
            throw new InvalidDataException($"Invalid string table count {count} in flat binary metadata.");
        var dst = new string[count];
        for (var i = 0; i < count; i++)
        {
            var byteLen = ReadInt32(src, ref offset);
            if (byteLen < 0 || offset + byteLen > src.Length)
                throw new InvalidDataException("Truncated string in flat binary metadata.");
            dst[i] = byteLen == 0 ? "" : Encoding.UTF8.GetString(src.Slice(offset, byteLen));
            offset += byteLen;
        }
        return dst;
    }

    private static AvatarIndexV2 LoadNpz(string npzPath)
    {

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

        short formatVersion = 2;
        if (arrays.TryGetValue("format_version", out var fvArr))
        {
            var fvValues = ReadInt16Array(fvArr);
            if (fvValues.Length < 1)
                throw new InvalidDataException("Array 'format_version' must contain at least 1 element.");
            formatVersion = fvValues[0];
        }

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
        for (var i = 0; i < charCount; i++)
        {
            if (charNameIdx[i] >= charNameVocab.Length)
                throw new InvalidDataException($"char_name_idx[{i}]={charNameIdx[i]} out of range [0, {charNameVocab.Length}).");
        }

        var charIds = ReadInt16Array(Require(arrays, "char_ids"));
        ValidateLength(charIds.Length, charCount, "char_ids");

        var charElemVocab = ReadStringArray(Require(arrays, "char_elem_vocab"), lower: true);
        var charElemIdx = ReadUInt8Array(Require(arrays, "char_elem_idx"));
        ValidateLength(charElemIdx.Length, charCount, "char_elem_idx");
        for (var i = 0; i < charCount; i++)
        {
            if (charElemIdx[i] >= charElemVocab.Length)
                throw new InvalidDataException($"char_elem_idx[{i}]={charElemIdx[i]} out of range [0, {charElemVocab.Length}).");
        }

        var charSkinVocab = ReadStringArray(Require(arrays, "char_skin_vocab"), lower: false);
        var charSkinIdx = ReadUInt8Array(Require(arrays, "char_skin_idx"));
        ValidateLength(charSkinIdx.Length, charCount, "char_skin_idx");
        for (var i = 0; i < charCount; i++)
        {
            if (charSkinIdx[i] >= charSkinVocab.Length)
                throw new InvalidDataException($"char_skin_idx[{i}]={charSkinIdx[i]} out of range [0, {charSkinVocab.Length}).");
        }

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

        if (groupMemberOffsets.Length < 1)
            throw new InvalidDataException("Array 'group_member_offsets' must have length >= 1.");
        if (groupKeys.Length > 0 && groupMemberOffsets.Length != groupKeys.Length + 1)
            throw new InvalidDataException($"Array 'group_member_offsets' expected length {groupKeys.Length + 1}, got {groupMemberOffsets.Length}.");
        for (var g = 0; g < groupMemberOffsets.Length; g++)
        {
            var off = groupMemberOffsets[g];
            if (off < 0 || off > groupMemberIndices.Length)
                throw new InvalidDataException($"group_member_offsets[{g}]={off} out of range [0, {groupMemberIndices.Length}].");
            if (g > 0 && off < groupMemberOffsets[g - 1])
                throw new InvalidDataException($"group_member_offsets is not monotonic at index {g}: {groupMemberOffsets[g - 1]} > {off}.");
        }
        for (var p = 0; p < groupMemberIndices.Length; p++)
        {
            if ((uint)groupMemberIndices[p] >= (uint)charCount)
                throw new InvalidDataException($"group_member_indices[{p}]={groupMemberIndices[p]} out of range [0, {charCount}).");
        }
        var maxValidGroupId = groupMemberOffsets.Length - 1;
        for (var i = 0; i < charCount; i++)
        {
            if (charGroupIds[i] < 0 || charGroupIds[i] >= maxValidGroupId)
                throw new InvalidDataException($"char_group_ids[{i}]={charGroupIds[i]} out of range [0, {maxValidGroupId}).");
        }

        // Local chroma banks
        var bankByGroup = new Dictionary<int, AvatarChromaBank>();
        var bankGroupIds = ReadInt32Array(Require(arrays, "bank_group_ids"));
        var bankCount = bankGroupIds.Length;
        var bankYxArr = Require(arrays, "bank_yx");
        if (bankYxArr.Shape.Length != 3 || bankYxArr.Shape[0] != bankCount || bankYxArr.Shape[2] != 2)
            throw new InvalidDataException($"Array 'bank_yx' expected 3D shape [{bankCount}, maxPts, 2], got [{string.Join(", ", bankYxArr.Shape)}].");
        var bankYx = ReadUInt8Array(bankYxArr);
        var bankNPts = ReadInt32Array(Require(arrays, "bank_n_pts"));
        ValidateLength(bankNPts.Length, bankCount, "bank_n_pts");
        var bankMemberOffsets = ReadInt32Array(Require(arrays, "bank_member_offsets"));
        ValidateLength(bankMemberOffsets.Length, bankCount + 1, "bank_member_offsets");
        var bankMemberCharIdx = ReadInt32Array(Require(arrays, "bank_member_char_idx"));
        var bankProtosArr = Require(arrays, "bank_member_protos");
        if (bankProtosArr.Shape.Length != 3 || bankProtosArr.Shape[0] != bankMemberCharIdx.Length || bankProtosArr.Shape[2] != 2)
            throw new InvalidDataException($"Array 'bank_member_protos' expected 3D shape [{bankMemberCharIdx.Length}, protoMaxPts, 2], got [{string.Join(", ", bankProtosArr.Shape)}].");
        var bankProtos = ReadInt8Array(bankProtosArr);

        for (var m = 0; m < bankMemberCharIdx.Length; m++)
        {
            if ((uint)bankMemberCharIdx[m] >= (uint)charCount)
                throw new InvalidDataException($"bank_member_char_idx[{m}]={bankMemberCharIdx[m]} out of range [0, {charCount}).");
        }
        for (var bi = 0; bi < bankMemberOffsets.Length; bi++)
        {
            var off = bankMemberOffsets[bi];
            if (off < 0 || off > bankMemberCharIdx.Length)
                throw new InvalidDataException($"bank_member_offsets[{bi}]={off} out of range [0, {bankMemberCharIdx.Length}].");
            if (bi > 0 && off < bankMemberOffsets[bi - 1])
                throw new InvalidDataException($"bank_member_offsets is not monotonic at index {bi}: {bankMemberOffsets[bi - 1]} > {off}.");
        }

        var maxPts = bankYxArr.Shape[1];
        var protoMaxPts = bankProtosArr.Shape[1];

        for (var bi = 0; bi < bankCount; bi++)
        {
            var nPts = bankNPts[bi];
            if (nPts < 0)
                throw new InvalidDataException($"bank_n_pts[{bi}]={nPts} must be non-negative.");
            if (nPts > maxPts)
                throw new InvalidDataException($"bank_n_pts[{bi}]={nPts} exceeds bank_yx maxPts={maxPts}.");
            if (nPts > protoMaxPts)
                throw new InvalidDataException($"bank_n_pts[{bi}]={nPts} exceeds bank_member_protos protoMaxPts={protoMaxPts}.");
            if (nPts > 256)
                throw new InvalidDataException($"bank_n_pts[{bi}]={nPts} exceeds maximum 256 chroma points.");
            if (nPts == 0)
                continue;

            var s0 = bankMemberOffsets[bi];
            var s1 = bankMemberOffsets[bi + 1];
            var memberCount = s1 - s0;
            if (memberCount <= 0)
                continue;

            var ys = new byte[nPts];
            var xs = new byte[nPts];
            var yxBase = checked(bi * maxPts * 2);
            for (var p = 0; p < nPts; p++)
            {
                var y = bankYx[yxBase + p * 2];
                var x = bankYx[yxBase + p * 2 + 1];
                if (y >= 16 || x >= 16)
                    throw new InvalidDataException($"bank_yx[{bi},{p}] coordinate ({y},{x}) out of 16x16 bounds.");
                ys[p] = y;
                xs[p] = x;
            }

            var memberIndices = new int[memberCount];
            Array.Copy(bankMemberCharIdx, s0, memberIndices, 0, memberCount);

            var protos = new sbyte[checked(memberCount * nPts * 2)];
            for (var m = 0; m < memberCount; m++)
            {
                var srcBase = checked((s0 + m) * protoMaxPts * 2);
                var dstBase = checked(m * nPts * 2);
                Array.Copy(bankProtos, srcBase, protos, dstBase, nPts * 2);
            }

            bankByGroup[bankGroupIds[bi]] = new AvatarChromaBank(ys, xs, memberIndices, protos);
        }

        // Colorcheck table
        var ccCharIdx = ReadInt32Array(Require(arrays, "colorcheck_char_idx"));
        if (ccCharIdx.Length > short.MaxValue)
            throw new InvalidDataException($"Array 'colorcheck_char_idx' length {ccCharIdx.Length} exceeds Int16 capacity.");
        var ccMaskBitsArr = Require(arrays, "colorcheck_mask_bits");
        Validate2DShape(ccMaskBitsArr, "colorcheck_mask_bits", expectedRows: ccCharIdx.Length, expectedCols: 32);
        var ccMaskBits = ReadUInt8Array(ccMaskBitsArr);
        var ccRefEnergy = ReadFloat32Array(Require(arrays, "colorcheck_ref_energy"));
        ValidateLength(ccRefEnergy.Length, ccCharIdx.Length, "colorcheck_ref_energy");
        var ccCharToPos = new short[charCount];
        Array.Fill(ccCharToPos, (short)-1);
        for (var i = 0; i < ccCharIdx.Length; i++)
        {
            var ci = ccCharIdx[i];
            if ((uint)ci >= (uint)charCount)
                throw new InvalidDataException($"colorcheck_char_idx[{i}]={ci} out of range [0, {charCount}).");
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

    private static bool TryExtractHeaderSingleQuotedValue(ReadOnlySpan<char> header, ReadOnlySpan<char> key, out string value)
    {
        value = "";
        var keyPos = header.IndexOf(key, StringComparison.Ordinal);
        if (keyPos < 0)
            return false;
        var rest = header[(keyPos + key.Length)..].TrimStart();
        if (rest.IsEmpty || rest[0] != ':')
            return false;
        rest = rest[1..].TrimStart();
        if (rest.IsEmpty || rest[0] != '\'')
            return false;
        rest = rest[1..];
        var endQuote = rest.IndexOf('\'');
        if (endQuote <= 0)
            return false;
        value = rest[..endQuote].ToString();
        return true;
    }

    private static bool TryExtractHeaderBoolValue(ReadOnlySpan<char> header, ReadOnlySpan<char> key, out bool value)
    {
        value = false;
        var keyPos = header.IndexOf(key, StringComparison.Ordinal);
        if (keyPos < 0)
            return false;
        var rest = header[(keyPos + key.Length)..].TrimStart();
        if (rest.IsEmpty || rest[0] != ':')
            return false;
        rest = rest[1..].TrimStart();
        if (rest.StartsWith("True", StringComparison.Ordinal))
        {
            if (rest.Length == 4 || (!char.IsLetterOrDigit(rest[4]) && rest[4] != '_'))
            {
                value = true;
                return true;
            }
        }
        else if (rest.StartsWith("False", StringComparison.Ordinal))
        {
            if (rest.Length == 5 || (!char.IsLetterOrDigit(rest[5]) && rest[5] != '_'))
            {
                value = false;
                return true;
            }
        }
        return false;
    }

    private static bool TryExtractHeaderTupleValue(ReadOnlySpan<char> header, ReadOnlySpan<char> key, out string value)
    {
        value = "";
        var keyPos = header.IndexOf(key, StringComparison.Ordinal);
        if (keyPos < 0)
            return false;
        var rest = header[(keyPos + key.Length)..].TrimStart();
        if (rest.IsEmpty || rest[0] != ':')
            return false;
        rest = rest[1..].TrimStart();
        if (rest.IsEmpty || rest[0] != '(')
            return false;
        rest = rest[1..];
        var closeParen = rest.IndexOf(')');
        if (closeParen < 0)
            return false;
        value = rest[..closeParen].ToString();
        return true;
    }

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
        if (!TryExtractHeaderSingleQuotedValue(header, "'descr'", out var descr) ||
            !TryExtractHeaderBoolValue(header, "'fortran_order'", out var fortranOrder) ||
            !TryExtractHeaderTupleValue(header, "'shape'", out var shapeRaw))
        {
            throw new InvalidDataException($"Malformed NPY header dictionary in '{entryName}': {header}");
        }

        if (descr.Contains('O', StringComparison.Ordinal))
            throw new InvalidDataException($"Object arrays (pickle) are disallowed in '{entryName}'.");

        var shapeText = shapeRaw.Trim();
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

    private static char GetDtypeKind(string descr)
        => descr.Length >= 2 && descr[0] is '<' or '>' or '|' or '=' ? descr[1] : descr[0];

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
        var kind = GetDtypeKind(arr.Descr);

        try
        {
            if (kind == 'u')
            {
                switch (arr.ItemSize)
                {
                    case 1:
                        for (var i = 0; i < dst.Length; i++) dst[i] = span[i];
                        return dst;
                    case 2:
                        for (var i = 0; i < dst.Length; i++)
                            dst[i] = be ? BinaryPrimitives.ReadUInt16BigEndian(span.Slice(i * 2, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(i * 2, 2));
                        return dst;
                    case 4:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadUInt32BigEndian(span.Slice(i * 4, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(i * 4, 4));
                            dst[i] = checked((ushort)val);
                        }
                        return dst;
                    case 8:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadUInt64BigEndian(span.Slice(i * 8, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(i * 8, 8));
                            dst[i] = checked((ushort)val);
                        }
                        return dst;
                }
            }
            else if (kind == 'i')
            {
                switch (arr.ItemSize)
                {
                    case 1:
                        for (var i = 0; i < dst.Length; i++) dst[i] = checked((ushort)(sbyte)span[i]);
                        return dst;
                    case 2:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadInt16BigEndian(span.Slice(i * 2, 2)) : BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2));
                            dst[i] = checked((ushort)val);
                        }
                        return dst;
                    case 4:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadInt32BigEndian(span.Slice(i * 4, 4)) : BinaryPrimitives.ReadInt32LittleEndian(span.Slice(i * 4, 4));
                            dst[i] = checked((ushort)val);
                        }
                        return dst;
                    case 8:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadInt64BigEndian(span.Slice(i * 8, 8)) : BinaryPrimitives.ReadInt64LittleEndian(span.Slice(i * 8, 8));
                            dst[i] = checked((ushort)val);
                        }
                        return dst;
                }
            }
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"Integer overflow narrowing '{arr.Descr}' to uint16.", ex);
        }

        throw new InvalidDataException($"Expected uint16-compatible dtype, got '{arr.Descr}'.");
    }

    private static short[] ReadInt16Array(NpyArray arr)
    {
        var dst = new short[arr.ElementCount];
        var span = arr.RawBytes.AsSpan(arr.DataOffset);
        var be = IsBigEndian(arr.Descr);
        var kind = GetDtypeKind(arr.Descr);

        try
        {
            if (kind == 'i')
            {
                switch (arr.ItemSize)
                {
                    case 1:
                        for (var i = 0; i < dst.Length; i++) dst[i] = (sbyte)span[i];
                        return dst;
                    case 2:
                        for (var i = 0; i < dst.Length; i++)
                            dst[i] = be ? BinaryPrimitives.ReadInt16BigEndian(span.Slice(i * 2, 2)) : BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2));
                        return dst;
                    case 4:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadInt32BigEndian(span.Slice(i * 4, 4)) : BinaryPrimitives.ReadInt32LittleEndian(span.Slice(i * 4, 4));
                            dst[i] = checked((short)val);
                        }
                        return dst;
                    case 8:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadInt64BigEndian(span.Slice(i * 8, 8)) : BinaryPrimitives.ReadInt64LittleEndian(span.Slice(i * 8, 8));
                            dst[i] = checked((short)val);
                        }
                        return dst;
                }
            }
            else if (kind == 'u')
            {
                switch (arr.ItemSize)
                {
                    case 1:
                        for (var i = 0; i < dst.Length; i++) dst[i] = span[i];
                        return dst;
                    case 2:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadUInt16BigEndian(span.Slice(i * 2, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(i * 2, 2));
                            dst[i] = checked((short)val);
                        }
                        return dst;
                    case 4:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadUInt32BigEndian(span.Slice(i * 4, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(i * 4, 4));
                            dst[i] = checked((short)val);
                        }
                        return dst;
                    case 8:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadUInt64BigEndian(span.Slice(i * 8, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(i * 8, 8));
                            dst[i] = checked((short)val);
                        }
                        return dst;
                }
            }
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"Integer overflow narrowing '{arr.Descr}' to int16.", ex);
        }

        throw new InvalidDataException($"Expected int16-compatible dtype, got '{arr.Descr}'.");
    }

    private static int[] ReadInt32Array(NpyArray arr)
    {
        var dst = new int[arr.ElementCount];
        var span = arr.RawBytes.AsSpan(arr.DataOffset);
        var be = IsBigEndian(arr.Descr);
        var kind = GetDtypeKind(arr.Descr);

        try
        {
            if (kind == 'i')
            {
                switch (arr.ItemSize)
                {
                    case 1:
                        for (var i = 0; i < dst.Length; i++) dst[i] = (sbyte)span[i];
                        return dst;
                    case 2:
                        for (var i = 0; i < dst.Length; i++)
                            dst[i] = be ? BinaryPrimitives.ReadInt16BigEndian(span.Slice(i * 2, 2)) : BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2));
                        return dst;
                    case 4:
                        for (var i = 0; i < dst.Length; i++)
                            dst[i] = be ? BinaryPrimitives.ReadInt32BigEndian(span.Slice(i * 4, 4)) : BinaryPrimitives.ReadInt32LittleEndian(span.Slice(i * 4, 4));
                        return dst;
                    case 8:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadInt64BigEndian(span.Slice(i * 8, 8)) : BinaryPrimitives.ReadInt64LittleEndian(span.Slice(i * 8, 8));
                            dst[i] = checked((int)val);
                        }
                        return dst;
                }
            }
            else if (kind == 'u')
            {
                switch (arr.ItemSize)
                {
                    case 1:
                        for (var i = 0; i < dst.Length; i++) dst[i] = span[i];
                        return dst;
                    case 2:
                        for (var i = 0; i < dst.Length; i++)
                            dst[i] = be ? BinaryPrimitives.ReadUInt16BigEndian(span.Slice(i * 2, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(i * 2, 2));
                        return dst;
                    case 4:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadUInt32BigEndian(span.Slice(i * 4, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(i * 4, 4));
                            dst[i] = checked((int)val);
                        }
                        return dst;
                    case 8:
                        for (var i = 0; i < dst.Length; i++)
                        {
                            var val = be ? BinaryPrimitives.ReadUInt64BigEndian(span.Slice(i * 8, 8)) : BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(i * 8, 8));
                            dst[i] = checked((int)val);
                        }
                        return dst;
                }
            }
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"Integer overflow narrowing '{arr.Descr}' to int32.", ex);
        }

        throw new InvalidDataException($"Expected int32-compatible dtype, got '{arr.Descr}'.");
    }

    private static float[] ReadFloat32Array(NpyArray arr)
    {
        var dst = new float[arr.ElementCount];
        var span = arr.RawBytes.AsSpan(arr.DataOffset);
        var be = IsBigEndian(arr.Descr);
        var kind = GetDtypeKind(arr.Descr);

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
        var kind = GetDtypeKind(arr.Descr);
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
                    if ((uint)cp > 0x10FFFFu || (cp >= 0xD800 && cp <= 0xDFFF))
                        throw new InvalidDataException($"Invalid UTF-32 codepoint 0x{cp:X} in string array.");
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
