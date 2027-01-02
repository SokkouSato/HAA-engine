using System.Runtime.InteropServices;
using System.Text;

namespace Haa.Engine.NativeAgent;

public enum HaaTextMode
{
    Auto = 0,
    Ui = 1,
    General = 2,
    Japanese = 3,
    Digits = 4,
    Wide = 5,
    OpenText = 6,
    External = 7
}

public enum HaaTextLanguage
{
    Any = -1,
    Zh = 0,
    Tw = 1,
    Jp = 2,
    En = 3
}

public enum HaaTextStatus
{
    Failed = -2,
    Invalid = -1,
    Uncertain = 0,
    Accepted = 1
}

[Flags]
public enum HaaTextReasons : uint
{
    None = 0,
    UnknownLabel = 1,
    LowConfidence = 2,
    OutOfVocab = 4,
    ExpectedMismatch = 8,
    ExternalCalled = 16,
    OpenRequest = 32,
    NonText = 64,
    Conflict = 128,
    ContextApplied = 256
}

public readonly record struct HaaTextReadResult(
    HaaTextStatus Status,
    string Text,
    float Confidence,
    float MinimumConfidence,
    HaaTextMode Head,
    HaaTextReasons Reasons,
    int FeaturePasses)
{
    public bool Accepted => Status == HaaTextStatus.Accepted && !string.IsNullOrEmpty(Text);
}

public interface IHaaTextOcrEngine : ITinyOcrEngine
{
    bool IsMultiHead { get; }
    string DeviceInfo { get; }

    HaaTextReadResult ReadLineBgr(
        in TinyOcrCrop crop,
        HaaTextLanguage language = HaaTextLanguage.Any,
        HaaTextMode mode = HaaTextMode.Auto,
        string? expectedLiteral = null);

    IReadOnlyList<HaaTextReadResult> ReadBatchBgr(
        IReadOnlyList<TinyOcrCrop> crops,
        HaaTextLanguage language = HaaTextLanguage.Any,
        HaaTextMode mode = HaaTextMode.Auto,
        string? expectedLiteral = null);

    IReadOnlyList<HaaTextReadResult> ReadAllHeadsBgr(in TinyOcrCrop crop);
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeHaaImage
{
    public byte* Data;
    public int Width;
    public int Height;
    public int Stride;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeHaaResult
{
    public fixed byte Text[1024];
    public float Confidence;
    public float Minimum;
    public int Head;
    public uint Reasons;
    public int FeaturePasses;
}

/// <summary>
/// Direct NativeAOT-safe P/Invoke bridge to haa_text.dll + multi.bin (HAA32-multi).
/// Provides single-pass 5-head OCR (UI, General, Japanese, Digits, Wide) with 258 built-in
/// 4-language UI lexicon entries, default CUDA execution, and automatic AVX2/FMA/F16C SIMD CPU fallback.
/// </summary>
public sealed class HaaTextOcrBridge : IHaaTextOcrEngine
{
    public const string DllFileName = "haa_text.dll";
    public const string ModelFileName = "multi.bin";
    public const string CudaEnvVar = "HAA_OCR_CUDA";
    public const int HeadCount = 5;
    public const int MinWidth = 3;
    public const int MaxWidth = 8192;
    public const int MinHeight = 3;
    public const int MaxHeight = 2048;
    public const int MaxStride = 1 << 20;

    private readonly object _lock = new();
    private TinyOcrNativeHandle? _nativeHandle;
    private unsafe delegate* unmanaged[Cdecl]<nint, int, byte*, int, nint> _fnOpen;
    private unsafe delegate* unmanaged[Cdecl]<nint, void> _fnClose;
    private unsafe delegate* unmanaged[Cdecl]<nint, NativeHaaImage*, int, int, byte*, NativeHaaResult*, int> _fnRead;
    private unsafe delegate* unmanaged[Cdecl]<nint, NativeHaaImage*, NativeHaaResult*, int, int> _fnAll;
    private bool _disposed;

    public bool IsAvailable { get; }
    public bool IsMultiHead => true;
    public string StatusDetail { get; }
    public string DeviceInfo { get; }
    public TinyOcrAssetPaths AssetPaths { get; }

    public HaaTextOcrBridge(
        string workspaceRoot,
        string? explicitDirectory = null,
        string? assetsDirectory = null,
        bool? preferCuda = null)
    {
        AssetPaths = new NativeAssetLocator(workspaceRoot, assetsDirectory).ResolveHaaTextOcrAssets(explicitDirectory);
        if (!AssetPaths.Found || AssetPaths.DllPath is null || AssetPaths.WeightsPath is null)
        {
            IsAvailable = false;
            DeviceInfo = "unavailable";
            StatusDetail = $"HaaTextOCR assets not found (searched: {string.Join("; ", AssetPaths.SearchedDirectories)}).";
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            IsAvailable = false;
            DeviceInfo = "non-windows";
            StatusDetail = $"{DllFileName} is Windows-only; falling back to pipeline OCR.";
            return;
        }

        nint libHandle = nint.Zero;
        try
        {
            if (!NativeLibrary.TryLoad(AssetPaths.DllPath, out libHandle))
            {
                IsAvailable = false;
                DeviceInfo = "load-failed";
                StatusDetail = $"NativeLibrary.TryLoad failed for '{AssetPaths.DllPath}'.";
                return;
            }

            if (!TryBindExports(libHandle, out var exportError))
            {
                ReleaseUnownedLibrary(ref libHandle);
                ClearFunctionPointers();
                IsAvailable = false;
                DeviceInfo = "missing-exports";
                StatusDetail = exportError;
                return;
            }

            var wantCuda = preferCuda ?? IsCudaEnvEnabled();
            var infoBuf = new byte[512];
            var readerHandle = TryOpenReader(AssetPaths.WeightsPath, wantCuda, infoBuf, out var openMessage);
            string? cudaFallbackReason = null;
            if (readerHandle == nint.Zero && wantCuda)
            {
                cudaFallbackReason = string.IsNullOrWhiteSpace(openMessage)
                    ? "CUDA initialization returned null handle"
                    : openMessage;
                Array.Clear(infoBuf);
                readerHandle = TryOpenReader(AssetPaths.WeightsPath, useCuda: false, infoBuf, out openMessage);
            }

            if (readerHandle == nint.Zero)
            {
                ReleaseUnownedLibrary(ref libHandle);
                ClearFunctionPointers();
                IsAvailable = false;
                DeviceInfo = "open-failed";
                var reasonDetail = cudaFallbackReason is not null
                    ? $"cuda='{cudaFallbackReason}', cpu='{openMessage}'"
                    : openMessage;
                StatusDetail = string.IsNullOrWhiteSpace(reasonDetail)
                    ? $"haa_text_open failed for '{AssetPaths.WeightsPath}'."
                    : $"haa_text_open failed: {reasonDetail}";
                return;
            }

            unsafe
            {
                _nativeHandle = new TinyOcrNativeHandle(libHandle, readerHandle, _fnClose);
                libHandle = nint.Zero;
            }

            DeviceInfo = string.IsNullOrWhiteSpace(openMessage) ? "CPU AVX2/FMA" : openMessage;
            IsAvailable = true;
            var fallbackNote = cudaFallbackReason is not null
                ? $", cuda_fallback={cudaFallbackReason}"
                : "";
            StatusDetail = $"Loaded {AssetPaths.DllPath} (variant={TinyOcrBridge.VariantHaa32Multi}, model={Path.GetFileName(AssetPaths.WeightsPath)}, device={DeviceInfo}{fallbackNote}).";
        }
        catch (Exception ex)
        {
            ReleaseUnownedLibrary(ref libHandle);
            ReleaseNativeHandles();
            IsAvailable = false;
            DeviceInfo = "error";
            StatusDetail = $"HaaTextOCR initialization failed: {ex.Message}";
        }
    }

    public static bool IsCudaEnvEnabled()
    {
        var raw = Environment.GetEnvironmentVariable(CudaEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        var trimmed = raw.Trim().ToLowerInvariant();
        return trimmed is not ("0" or "false" or "off" or "no" or "cpu");
    }

    public static HaaTextLanguage MapLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return HaaTextLanguage.Any;
        return code.Trim().ToLowerInvariant() switch
        {
            "cn" or "zh" or "zh_cn" or "zh-cn" or "chs" or "hans" => HaaTextLanguage.Zh,
            "tw" or "hk" or "zh_tw" or "zh-tw" or "zh_hk" or "cht" or "hant" => HaaTextLanguage.Tw,
            "jp" or "ja" or "ja_jp" or "ja-jp" => HaaTextLanguage.Jp,
            "en" or "en_us" or "en-us" or "en_gb" => HaaTextLanguage.En,
            _ => HaaTextLanguage.Any
        };
    }

    public static bool IsSupportedGeometry(in TinyOcrCrop crop)
        => crop.Width is >= MinWidth and <= MaxWidth &&
           crop.Height is >= MinHeight and <= MaxHeight &&
           crop.Stride >= crop.Width * 3 &&
           crop.Stride <= MaxStride;

    public IReadOnlyList<TinyOcrItemResult> RecognizeBatchBgr(
        IReadOnlyList<TinyOcrCrop> crops,
        int targetWidth = 160,
        bool digitOnly = false)
    {
        var mode = digitOnly ? HaaTextMode.Digits : HaaTextMode.Wide;
        var reads = ReadBatchBgr(crops, HaaTextLanguage.Any, mode, expectedLiteral: null);
        if (reads.Count == 0)
            return [];

        var results = new TinyOcrItemResult[reads.Count];
        for (var i = 0; i < reads.Count; i++)
        {
            var r = reads[i];
            results[i] = r.Accepted ? new TinyOcrItemResult(r.Text, r.Confidence) : new TinyOcrItemResult("", 0f);
        }
        return results;
    }

    public HaaTextReadResult ReadLineBgr(
        in TinyOcrCrop crop,
        HaaTextLanguage language = HaaTextLanguage.Any,
        HaaTextMode mode = HaaTextMode.Auto,
        string? expectedLiteral = null)
    {
        TinyOcrBridge.ValidateCrop(in crop, 0);
        if (!IsSupportedGeometry(in crop))
            return new HaaTextReadResult(HaaTextStatus.Invalid, "", 0f, 0f, mode, HaaTextReasons.None, 0);

        if (!IsAvailable)
            return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.None, 0);

        byte[]? expectedBytes = null;
        if (!string.IsNullOrEmpty(expectedLiteral))
        {
            expectedBytes = Encoding.UTF8.GetBytes(expectedLiteral + "\0");
            if (expectedBytes.Length > 1024)
                return new HaaTextReadResult(HaaTextStatus.Invalid, "", 0f, 0f, mode, HaaTextReasons.OutOfVocab, 0);
        }

        lock (_lock)
        {
            if (_disposed || _nativeHandle is null || _nativeHandle.IsInvalid || _nativeHandle.IsClosed)
                return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.None, 0);

            var addedRef = false;
            try
            {
                _nativeHandle.DangerousAddRef(ref addedRef);
                var readerHandle = _nativeHandle.EngineHandle;
                if (readerHandle == nint.Zero)
                    return new HaaTextReadResult(HaaTextStatus.Uncertain, "", 0f, 0f, mode, HaaTextReasons.None, 0);

                return ReadLineLocked(readerHandle, in crop, language, mode, expectedBytes);
            }
            finally
            {
                if (addedRef)
                    _nativeHandle.DangerousRelease();
            }
        }
    }

    public IReadOnlyList<HaaTextReadResult> ReadBatchBgr(
        IReadOnlyList<TinyOcrCrop> crops,
        HaaTextLanguage language = HaaTextLanguage.Any,
        HaaTextMode mode = HaaTextMode.Auto,
        string? expectedLiteral = null)
    {
        ArgumentNullException.ThrowIfNull(crops);
        if (crops.Count == 0)
            return [];

        for (var i = 0; i < crops.Count; i++)
        {
            var crop = crops[i];
            TinyOcrBridge.ValidateCrop(in crop, i);
        }

        if (!IsAvailable)
            return [];

        byte[]? expectedBytes = null;
        if (!string.IsNullOrEmpty(expectedLiteral))
        {
            expectedBytes = Encoding.UTF8.GetBytes(expectedLiteral + "\0");
            if (expectedBytes.Length > 1024)
                return [];
        }

        var results = new HaaTextReadResult[crops.Count];
        lock (_lock)
        {
            if (_disposed || _nativeHandle is null || _nativeHandle.IsInvalid || _nativeHandle.IsClosed)
                return [];

            var addedRef = false;
            try
            {
                _nativeHandle.DangerousAddRef(ref addedRef);
                var readerHandle = _nativeHandle.EngineHandle;
                if (readerHandle == nint.Zero)
                    return [];

                for (var i = 0; i < crops.Count; i++)
                {
                    var crop = crops[i];
                    if (!IsSupportedGeometry(in crop))
                    {
                        results[i] = new HaaTextReadResult(HaaTextStatus.Invalid, "", 0f, 0f, mode, HaaTextReasons.None, 0);
                        continue;
                    }
                    results[i] = ReadLineLocked(readerHandle, in crop, language, mode, expectedBytes);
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

    public IReadOnlyList<HaaTextReadResult> ReadAllHeadsBgr(in TinyOcrCrop crop)
    {
        TinyOcrBridge.ValidateCrop(in crop, 0);
        if (!IsSupportedGeometry(in crop) || !IsAvailable)
            return [];

        lock (_lock)
        {
            if (_disposed || _nativeHandle is null || _nativeHandle.IsInvalid || _nativeHandle.IsClosed)
                return [];

            var addedRef = false;
            try
            {
                _nativeHandle.DangerousAddRef(ref addedRef);
                var readerHandle = _nativeHandle.EngineHandle;
                if (readerHandle == nint.Zero)
                    return [];

                unsafe
                {
                    var nativeResults = stackalloc NativeHaaResult[HeadCount];
                    int status;
                    fixed (byte* pData = crop.Buffer)
                    {
                        var img = new NativeHaaImage
                        {
                            Data = pData + crop.OffsetBytes,
                            Width = crop.Width,
                            Height = crop.Height,
                            Stride = crop.Stride
                        };
                        status = _fnAll(readerHandle, &img, nativeResults, HeadCount);
                    }

                    if (status != (int)HaaTextStatus.Accepted)
                        return [];

                    var output = new HaaTextReadResult[HeadCount];
                    for (var i = 0; i < HeadCount; i++)
                    {
                        var decoded = ConvertNativeResult(HaaTextStatus.Accepted, in nativeResults[i]);
                        output[i] = decoded;
                    }
                    return output;
                }
            }
            finally
            {
                if (addedRef)
                    _nativeHandle.DangerousRelease();
            }
        }
    }

    private unsafe HaaTextReadResult ReadLineLocked(
        nint readerHandle,
        in TinyOcrCrop crop,
        HaaTextLanguage language,
        HaaTextMode mode,
        byte[]? expectedUtf8)
    {
        NativeHaaResult nativeOut = default;
        int status;
        fixed (byte* pData = crop.Buffer)
        fixed (byte* pExpected = expectedUtf8)
        {
            var img = new NativeHaaImage
            {
                Data = pData + crop.OffsetBytes,
                Width = crop.Width,
                Height = crop.Height,
                Stride = crop.Stride
            };
            status = _fnRead(readerHandle, &img, (int)language, (int)mode, pExpected, &nativeOut);
        }

        return ConvertNativeResult((HaaTextStatus)status, in nativeOut);
    }

    private static unsafe HaaTextReadResult ConvertNativeResult(HaaTextStatus status, in NativeHaaResult raw)
    {
        var text = "";
        fixed (byte* pText = raw.Text)
        {
            var len = 0;
            while (len < 1024 && pText[len] != 0)
                len++;
            if (len > 0)
                text = Encoding.UTF8.GetString(pText, len);
        }

        var head = Enum.IsDefined(typeof(HaaTextMode), raw.Head)
            ? (HaaTextMode)raw.Head
            : HaaTextMode.Auto;

        return new HaaTextReadResult(
            Status: status,
            Text: text,
            Confidence: raw.Confidence,
            MinimumConfidence: raw.Minimum,
            Head: head,
            Reasons: (HaaTextReasons)raw.Reasons,
            FeaturePasses: raw.FeaturePasses);
    }

    private unsafe nint TryOpenReader(string modelPath, bool useCuda, byte[] infoBuf, out string infoMessage)
    {
        nint handle;
        fixed (char* pModel = modelPath)
        fixed (byte* pInfo = infoBuf)
        {
            handle = _fnOpen((nint)pModel, useCuda ? 1 : 0, pInfo, infoBuf.Length);
        }
        infoMessage = ReadNullTerminatedUtf8(infoBuf);
        return handle;
    }

    private static string ReadNullTerminatedUtf8(byte[] buffer)
    {
        var len = Array.IndexOf(buffer, (byte)0);
        if (len < 0)
            len = buffer.Length;
        return len == 0 ? "" : Encoding.UTF8.GetString(buffer, 0, len).Trim();
    }

    private unsafe bool TryBindExports(nint handle, out string error)
    {
        if (!NativeLibrary.TryGetExport(handle, "haa_text_open", out var pOpen) ||
            !NativeLibrary.TryGetExport(handle, "haa_text_close", out var pClose) ||
            !NativeLibrary.TryGetExport(handle, "haa_text_read", out var pRead) ||
            !NativeLibrary.TryGetExport(handle, "haa_text_all", out var pAll))
        {
            error = $"{DllFileName} missing required exports (haa_text_open/haa_text_close/haa_text_read/haa_text_all).";
            return false;
        }

        _fnOpen = (delegate* unmanaged[Cdecl]<nint, int, byte*, int, nint>)pOpen;
        _fnClose = (delegate* unmanaged[Cdecl]<nint, void>)pClose;
        _fnRead = (delegate* unmanaged[Cdecl]<nint, NativeHaaImage*, int, int, byte*, NativeHaaResult*, int>)pRead;
        _fnAll = (delegate* unmanaged[Cdecl]<nint, NativeHaaImage*, NativeHaaResult*, int, int>)pAll;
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
            _fnOpen = null;
            _fnClose = null;
            _fnRead = null;
            _fnAll = null;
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
