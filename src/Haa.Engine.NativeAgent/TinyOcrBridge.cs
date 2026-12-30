using System.Runtime.InteropServices;
using System.Text;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent;

public readonly record struct TinyOcrCrop(
    byte[] Buffer,
    int OffsetBytes,
    int Height,
    int Width,
    int Stride);

public readonly record struct TinyOcrItemResult(string Text, float Confidence);

public interface ITinyOcrEngine : IDisposable
{
    bool IsAvailable { get; }
    string StatusDetail { get; }
    IReadOnlyList<TinyOcrItemResult> RecognizeBatchBgr(
        IReadOnlyList<TinyOcrCrop> crops,
        int targetWidth = 160,
        bool digitOnly = false);
}

public sealed record TinyOcrAssetPaths(
    bool Found,
    string? DllPath,
    string? WeightsPath,
    string? KeysPath,
    IReadOnlyList<string> SearchedDirectories,
    string Variant = TinyOcrBridge.VariantLegacyTiny);

/// <summary>
/// SafeHandle-based native owner ensuring tiny_destroy always runs before NativeLibrary.Free
/// on both deterministic Dispose and GC finalization, without double-freeing.
/// </summary>
public sealed class TinyOcrNativeHandle : SafeHandle
{
    private nint _libHandle;
    private unsafe delegate* unmanaged[Cdecl]<nint, void> _fnDestroy;
    private readonly Action<nint>? _destroyCallback;
    private readonly Action<nint>? _freeLibraryCallback;

    internal unsafe TinyOcrNativeHandle(
        nint libHandle,
        nint engineHandle,
        delegate* unmanaged[Cdecl]<nint, void> fnDestroy)
        : base(nint.Zero, ownsHandle: true)
    {
        _libHandle = libHandle;
        _fnDestroy = fnDestroy;
        SetHandle(engineHandle);
    }

    public TinyOcrNativeHandle(
        nint libHandle,
        nint engineHandle,
        Action<nint>? destroyEngine,
        Action<nint>? freeLibrary)
        : base(nint.Zero, ownsHandle: true)
    {
        _libHandle = libHandle;
        _destroyCallback = destroyEngine;
        _freeLibraryCallback = freeLibrary;
        SetHandle(engineHandle);
    }

    public nint EngineHandle => handle;
    public nint LibraryHandle => _libHandle;
    public override bool IsInvalid => handle == nint.Zero && _libHandle == nint.Zero;

    protected override bool ReleaseHandle()
    {
        var engine = handle;
        SetHandle(nint.Zero);
        if (engine != nint.Zero)
        {
            if (_destroyCallback is not null)
            {
                try { _destroyCallback(engine); } catch { }
            }
            else
            {
                unsafe
                {
                    if (_fnDestroy != null)
                    {
                        try { _fnDestroy(engine); } catch { }
                    }
                    _fnDestroy = null;
                }
            }
        }

        var lib = _libHandle;
        _libHandle = nint.Zero;
        if (lib != nint.Zero)
        {
            if (_freeLibraryCallback is not null)
            {
                try { _freeLibraryCallback(lib); } catch { }
            }
            else
            {
                try { NativeLibrary.Free(lib); } catch { }
            }
        }

        return true;
    }
}

/// <summary>
/// Direct NativeAOT-safe P/Invoke bridge to haa_ocr_tiny.dll (PP-OCRv6 Tiny AVX2+FMA+F16C)
/// using NativeLibrary.TryLoad + TryGetExport with graceful fallback when DLL, model weights,
/// keys, or CPU AVX2+FMA+F16C instructions are unavailable.
/// </summary>
public sealed class TinyOcrBridge : ITinyOcrEngine
{
    public const string VariantLegacyTiny = "legacy_tiny";
    public const string VariantHaa32Multi = "haa32_multi";
    public const string DllFileName = "haa_ocr_tiny.dll";
    public const string WeightsFileName = "rec_v6_tiny.f16.bin";
    public const string KeysFileName = "keys_v6_tiny.txt";
    public const int RcOk = 0;
    public const int RcRejected = 1;
    public const int RcUnsupportedCpu = -2;
    public const int MaxBatch = 16;
    public const int MaxWidth = 4096;

    private readonly object _lock = new();
    private TinyOcrNativeHandle? _nativeHandle;
    private string[] _vocab = [];
    private unsafe delegate* unmanaged[Cdecl]<int> _fnCpuSupported;
    private unsafe delegate* unmanaged[Cdecl]<nint, int, int*, nint> _fnCreate;
    private unsafe delegate* unmanaged[Cdecl]<nint, int, nint*, int*, int*, int*, int*, uint, int*, float*, int*, int> _fnRunBatchEx;
    private unsafe delegate* unmanaged[Cdecl]<nint, int, nint*, int*, int*, int*, int, int, int*, float*, int*, int> _fnRunBatch;
    private unsafe delegate* unmanaged[Cdecl]<nint, void> _fnDestroy;
    private bool _disposed;

    public bool IsAvailable { get; }
    public string StatusDetail { get; }
    public TinyOcrAssetPaths AssetPaths { get; }
    public int InitializedMaxWidth { get; }

    public TinyOcrBridge(string workspaceRoot, string? explicitDirectory = null, int maxWidth = 560, string? assetsDirectory = null)
    {
        InitializedMaxWidth = AlignWidth(Math.Clamp(maxWidth, 96, MaxWidth), MaxWidth);
        AssetPaths = new NativeAssetLocator(workspaceRoot, assetsDirectory).ResolveLegacyTinyOcrAssets(explicitDirectory);
        if (!AssetPaths.Found || AssetPaths.DllPath is null || AssetPaths.WeightsPath is null || AssetPaths.KeysPath is null)
        {
            IsAvailable = false;
            StatusDetail = $"TinyOCR assets not found (searched: {string.Join("; ", AssetPaths.SearchedDirectories)}).";
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            IsAvailable = false;
            StatusDetail = "haa_ocr_tiny.dll is Windows-only; falling back to pipeline OCR.";
            return;
        }

        nint libHandle = nint.Zero;
        try
        {
            if (!NativeLibrary.TryLoad(AssetPaths.DllPath, out libHandle))
            {
                IsAvailable = false;
                StatusDetail = $"NativeLibrary.TryLoad failed for '{AssetPaths.DllPath}'.";
                return;
            }

            if (!TryBindExports(libHandle, out var exportError))
            {
                ReleaseUnownedLibrary(ref libHandle);
                ClearFunctionPointers();
                IsAvailable = false;
                StatusDetail = exportError;
                return;
            }

            nint engineHandle;
            unsafe
            {
                if (_fnCpuSupported() == 0)
                {
                    ReleaseUnownedLibrary(ref libHandle);
                    ClearFunctionPointers();
                    IsAvailable = false;
                    StatusDetail = "CPU lacks required AVX2+FMA+F16C support for haa_ocr_tiny.dll.";
                    return;
                }

                var weightBytes = Encoding.UTF8.GetBytes(AssetPaths.WeightsPath + "\0");
                int err = 0;
                fixed (byte* wp = weightBytes)
                {
                    engineHandle = _fnCreate((nint)wp, InitializedMaxWidth, &err);
                }

                if (engineHandle == nint.Zero)
                {
                    ReleaseUnownedLibrary(ref libHandle);
                    ClearFunctionPointers();
                    IsAvailable = false;
                    StatusDetail = $"tiny_create failed with rc={err}.";
                    return;
                }

                _nativeHandle = new TinyOcrNativeHandle(libHandle, engineHandle, _fnDestroy);
                libHandle = nint.Zero; // Ownership transferred to SafeHandle.
            }

            var lines = File.ReadAllLines(AssetPaths.KeysPath, new UTF8Encoding(false));
            _vocab = new string[lines.Length + 2];
            _vocab[0] = "";
            for (var i = 0; i < lines.Length; i++)
                _vocab[i + 1] = lines[i];
            _vocab[^1] = " ";

            IsAvailable = true;
            StatusDetail = $"Loaded {AssetPaths.DllPath} (vocab={_vocab.Length}, maxWidth={InitializedMaxWidth}).";
        }
        catch (Exception ex)
        {
            ReleaseUnownedLibrary(ref libHandle);
            ReleaseNativeHandles();
            IsAvailable = false;
            StatusDetail = $"TinyOCR initialization failed: {ex.Message}";
        }
    }

    public static TinyOcrAssetPaths ResolveAssetPaths(string? workspaceRoot, string? explicitDirectory = null, string? assetsDirectory = null)
        => new NativeAssetLocator(workspaceRoot, assetsDirectory).ResolveTinyOcrAssets(explicitDirectory);

    public static ITinyOcrEngine CreateBestAvailable(
        string workspaceRoot,
        string? explicitDirectory = null,
        int maxWidth = 560,
        string? assetsDirectory = null)
    {
        var locator = new NativeAssetLocator(workspaceRoot, assetsDirectory);
        var resolved = locator.ResolveTinyOcrAssets(explicitDirectory);
        if (resolved.Found && string.Equals(resolved.Variant, VariantHaa32Multi, StringComparison.Ordinal))
        {
            var multi = new HaaTextOcrBridge(workspaceRoot, explicitDirectory, assetsDirectory);
            if (multi.IsAvailable || !OperatingSystem.IsWindows())
                return multi;

            var legacyPaths = locator.ResolveLegacyTinyOcrAssets(explicitDirectory);
            if (legacyPaths.Found)
            {
                var legacy = new TinyOcrBridge(workspaceRoot, explicitDirectory, maxWidth, assetsDirectory);
                if (legacy.IsAvailable)
                {
                    multi.Dispose();
                    return legacy;
                }
                legacy.Dispose();
            }
            return multi;
        }

        return new TinyOcrBridge(workspaceRoot, explicitDirectory, maxWidth, assetsDirectory);
    }

    public static TinyOcrCrop SliceFrameRoi(MaaBgrFrame frame, MaaRect roi)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Channels != 3)
            throw new ArgumentException($"TinyOCR requires 3-channel BGR frames, got {frame.Channels} channels.", nameof(frame));
        if (roi.X < 0 || roi.Y < 0 || roi.Width <= 0 || roi.Height <= 0 ||
            (long)roi.X + roi.Width > frame.Width || (long)roi.Y + roi.Height > frame.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(roi), "ROI exceeds frame bounds.");
        }

        var offset = checked(roi.Y * frame.Stride + roi.X * frame.Channels);
        return new TinyOcrCrop(frame.Data, offset, roi.Height, roi.Width, frame.Stride);
    }

    public static void ValidateCrop(in TinyOcrCrop crop, int index = 0)
    {
        if (crop.Buffer is null)
            throw new ArgumentException($"Crop[{index}].Buffer must not be null.", nameof(crop));
        if (crop.Width <= 0)
            throw new ArgumentOutOfRangeException(nameof(crop), crop.Width, $"Crop[{index}].Width must be positive.");
        if (crop.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(crop), crop.Height, $"Crop[{index}].Height must be positive.");
        if (crop.OffsetBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(crop), crop.OffsetBytes, $"Crop[{index}].OffsetBytes must be non-negative.");

        var rowBytes = (long)crop.Width * 3L;
        if (crop.Stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(crop), crop.Stride, $"Crop[{index}].Stride ({crop.Stride}) must be at least Width * 3 ({rowBytes}).");

        long requiredEnd;
        try
        {
            requiredEnd = checked((long)crop.OffsetBytes + (long)(crop.Height - 1) * crop.Stride + rowBytes);
        }
        catch (OverflowException ex)
        {
            throw new ArgumentOutOfRangeException($"Crop[{index}] byte span overflows 64-bit bounds.", ex);
        }

        if (requiredEnd > crop.Buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(crop), $"Crop[{index}] byte span ({requiredEnd}) exceeds Buffer.Length ({crop.Buffer.Length}).");
    }

    public int ResolveAlignedTargetWidth(int targetWidth)
        => AlignWidth(targetWidth, MaxWidth);

    public IReadOnlyList<TinyOcrItemResult> RecognizeBatchBgr(
        IReadOnlyList<TinyOcrCrop> crops,
        int targetWidth = 160,
        bool digitOnly = false)
    {
        ArgumentNullException.ThrowIfNull(crops);
        if (crops.Count == 0)
            return [];

        for (var i = 0; i < crops.Count; i++)
        {
            var crop = crops[i];
            ValidateCrop(in crop, i);
        }

        if (!IsAvailable)
            return [];

        var alignedWidth = ResolveAlignedTargetWidth(targetWidth);
        var results = new List<TinyOcrItemResult>(crops.Count);

        lock (_lock)
        {
            if (_disposed || _nativeHandle is null || _nativeHandle.IsInvalid || _nativeHandle.IsClosed)
                return [];

            var addedRef = false;
            try
            {
                _nativeHandle.DangerousAddRef(ref addedRef);
                var engineHandle = _nativeHandle.EngineHandle;
                if (engineHandle == nint.Zero)
                    return [];

                for (var start = 0; start < crops.Count; start += MaxBatch)
                {
                    var batchCount = Math.Min(MaxBatch, crops.Count - start);
                    var stepsPerItem = alignedWidth / 8;
                    var totalSteps = batchCount * stepsPerItem;

                    var ids = new int[totalSteps];
                    var conf = new float[totalSteps];
                    var boxRc = new int[batchCount];
                    var hs = new int[batchCount];
                    var ws = new int[batchCount];
                    var strides = new int[batchCount];
                    var outWs = new int[batchCount];
                    var ptrs = new nint[batchCount];
                    var pins = new GCHandle[batchCount];

                    try
                    {
                        uint digitMask = 0;
                        for (var i = 0; i < batchCount; i++)
                        {
                            var crop = crops[start + i];
                            pins[i] = GCHandle.Alloc(crop.Buffer, GCHandleType.Pinned);
                            ptrs[i] = pins[i].AddrOfPinnedObject() + crop.OffsetBytes;
                            hs[i] = crop.Height;
                            ws[i] = crop.Width;
                            strides[i] = crop.Stride;
                            outWs[i] = alignedWidth;
                            if (digitOnly)
                                digitMask |= 1u << i;
                        }

                        int rc;
                        unsafe
                        {
                            fixed (nint* pPtrs = ptrs)
                            fixed (int* pHs = hs)
                            fixed (int* pWs = ws)
                            fixed (int* pStrides = strides)
                            fixed (int* pOutWs = outWs)
                            fixed (int* pIds = ids)
                            fixed (float* pConf = conf)
                            fixed (int* pRc = boxRc)
                            {
                                if (_fnRunBatchEx != null)
                                {
                                    rc = _fnRunBatchEx(
                                        engineHandle,
                                        batchCount,
                                        pPtrs,
                                        pHs,
                                        pWs,
                                        pStrides,
                                        pOutWs,
                                        digitMask,
                                        pIds,
                                        pConf,
                                        pRc);
                                }
                                else
                                {
                                    rc = _fnRunBatch(
                                        engineHandle,
                                        batchCount,
                                        pPtrs,
                                        pHs,
                                        pWs,
                                        pStrides,
                                        alignedWidth,
                                        digitOnly ? 1 : 0,
                                        pIds,
                                        pConf,
                                        pRc);
                                }
                            }
                        }

                        if (rc != RcOk)
                            return [];

                        for (var i = 0; i < batchCount; i++)
                        {
                            if (boxRc[i] == RcRejected)
                            {
                                results.Add(new TinyOcrItemResult("", 0f));
                            }
                            else
                            {
                                results.Add(DecodeCtc(ids.AsSpan(i * stepsPerItem, stepsPerItem), conf.AsSpan(i * stepsPerItem, stepsPerItem), _vocab));
                            }
                        }
                    }
                    finally
                    {
                        for (var i = 0; i < batchCount; i++)
                        {
                            if (pins[i].IsAllocated)
                                pins[i].Free();
                        }
                    }
                }
            }
            finally
            {
                if (addedRef)
                    _nativeHandle.DangerousRelease();
            }
        }

        return results;
    }

    public static TinyOcrItemResult DecodeCtc(ReadOnlySpan<int> ids, ReadOnlySpan<float> confidences, IReadOnlyList<string> vocab)
    {
        var sb = new StringBuilder();
        double confSum = 0.0;
        var count = 0;
        var prev = 0;
        var len = Math.Min(ids.Length, confidences.Length);

        for (var i = 0; i < len; i++)
        {
            var cid = ids[i];
            if (cid > 0 && cid != prev && cid < vocab.Count)
            {
                sb.Append(vocab[cid]);
                confSum += confidences[i];
                count++;
            }
            prev = cid;
        }

        return count == 0
            ? new TinyOcrItemResult("", 0f)
            : new TinyOcrItemResult(sb.ToString(), (float)(confSum / count));
    }

    private static int AlignWidth(int width, int maxAllowedWidth)
    {
        var effectiveMax = Math.Max(16, (Math.Min(maxAllowedWidth, MaxWidth) / 16) * 16);
        var clamped = Math.Clamp(width, 16, effectiveMax);
        var aligned = ((clamped + 15) / 16) * 16;
        return Math.Min(aligned, effectiveMax);
    }

    private unsafe bool TryBindExports(nint handle, out string error)
    {
        if (!NativeLibrary.TryGetExport(handle, "tiny_cpu_supported", out var pCpu) ||
            !NativeLibrary.TryGetExport(handle, "tiny_create", out var pCreate) ||
            !NativeLibrary.TryGetExport(handle, "tiny_destroy", out var pDestroy))
        {
            error = "haa_ocr_tiny.dll missing required exports (tiny_cpu_supported/tiny_create/tiny_destroy).";
            return false;
        }

        NativeLibrary.TryGetExport(handle, "tiny_run_batch_bgr_ex", out var pBatchEx);
        NativeLibrary.TryGetExport(handle, "tiny_run_batch_bgr", out var pBatch);
        if (pBatchEx == nint.Zero && pBatch == nint.Zero)
        {
            error = "haa_ocr_tiny.dll missing batch exports (tiny_run_batch_bgr_ex / tiny_run_batch_bgr).";
            return false;
        }

        _fnCpuSupported = (delegate* unmanaged[Cdecl]<int>)pCpu;
        _fnCreate = (delegate* unmanaged[Cdecl]<nint, int, int*, nint>)pCreate;
        _fnRunBatchEx = (delegate* unmanaged[Cdecl]<nint, int, nint*, int*, int*, int*, int*, uint, int*, float*, int*, int>)pBatchEx;
        _fnRunBatch = (delegate* unmanaged[Cdecl]<nint, int, nint*, int*, int*, int*, int, int, int*, float*, int*, int>)pBatch;
        _fnDestroy = (delegate* unmanaged[Cdecl]<nint, void>)pDestroy;
        error = "";
        return true;
    }

    private static void ReleaseUnownedLibrary(ref nint libHandle)
    {
        if (libHandle != nint.Zero)
        {
            try { NativeLibrary.Free(libHandle); } catch { }
            libHandle = nint.Zero;
        }
    }

    private void ClearFunctionPointers()
    {
        unsafe
        {
            _fnCpuSupported = null;
            _fnCreate = null;
            _fnRunBatchEx = null;
            _fnRunBatch = null;
            _fnDestroy = null;
        }
    }

    private void ReleaseNativeHandles()
    {
        var nativeHandle = _nativeHandle;
        _nativeHandle = null;
        ClearFunctionPointers();
        if (nativeHandle is not null)
        {
            try { nativeHandle.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseNativeHandles();
        }
    }
}
