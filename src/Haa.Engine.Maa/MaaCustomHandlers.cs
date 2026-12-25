using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Haa.Engine.Maa;

public readonly record struct MaaRect(int X, int Y, int Width, int Height);

public sealed class MaaBgrFrame
{
    public byte[] Data { get; }
    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public int Stride { get; }

    public MaaBgrFrame(byte[] data, int width, int height, int channels = 3, int? stride = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        var effectiveStride = stride ?? checked(width * channels);
        if (effectiveStride < checked(width * channels))
            throw new ArgumentOutOfRangeException(nameof(stride));
        if (data.Length < checked(effectiveStride * height))
            throw new ArgumentException("Frame buffer is smaller than height * stride.", nameof(data));

        Data = data;
        Width = width;
        Height = height;
        Channels = channels;
        Stride = effectiveStride;
    }

    public ReadOnlySpan<byte> AsSpan() => Data.AsSpan();

    public bool IsStandard720pBgr => Width == 1280 && Height == 720 && Channels == 3;
}

public sealed record MaaOcrItem(string Text, MaaRect Box, double Score);

public sealed record MaaRecognitionDetail(
    long RecoId,
    string Name,
    string Algorithm,
    bool Hit,
    MaaRect? Box,
    string RawDetailJson,
    IReadOnlyList<MaaOcrItem> FilteredResults,
    IReadOnlyList<MaaOcrItem> AllResults);

public sealed record MaaActionParam(
    long TaskId,
    string NodeName,
    string CustomActionName,
    string CustomActionParam,
    long RecoId,
    MaaRect Box,
    MaaRecognitionDetail? RecognitionDetail = null);

public sealed record MaaRecognitionParam(
    long TaskId,
    string NodeName,
    string CustomRecognitionName,
    string CustomRecognitionParam,
    MaaBgrFrame Frame,
    MaaRect Roi);

public sealed record MaaRecognitionResult(
    bool Matched,
    MaaRect Box,
    string DetailJson = "{}");

public interface IMaaActionContext
{
    string SessionKey { get; }
    bool IsStopping { get; }
    bool RunTask(string entry, string pipelineOverrideJson = "{}");
    MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}");
    bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}");
    string? GetNodeDataJson(string nodeName);
    MaaBgrFrame? GetCachedImage();
    MaaBgrFrame? CaptureScreen();
    bool Click(int x, int y, int contact = 0, int pressure = 1);
    bool TouchDown(int contact, int x, int y, int pressure = 1);
    bool TouchMove(int contact, int x, int y, int pressure = 1);
    bool TouchUp(int contact);
    MaaRecognitionDetail? GetRecognitionDetail(long recoId);
    void SleepMs(int milliseconds);
}

public interface IMaaCustomAction
{
    string Name { get; }
    bool Run(IMaaActionContext context, MaaActionParam param);
}

public interface IMaaCustomRecognizer
{
    string Name { get; }
    MaaRecognitionResult Analyze(IMaaActionContext context, MaaRecognitionParam param);
}

/// <summary>
/// Wraps a live MaaContext* handle inside an in-process custom action/recognition callback.
/// </summary>
public sealed class NativeMaaActionContext : IMaaActionContext
{
    private const int Cv8UC3 = 16;

    private readonly nint _contextHandle;
    private readonly nint _taskerHandle;

    public NativeMaaActionContext(nint contextHandle)
    {
        if (contextHandle == nint.Zero)
            throw new ArgumentException("MaaContext handle must be non-zero.", nameof(contextHandle));
        _contextHandle = contextHandle;
        _taskerHandle = MaaNativeInterop.MaaContextGetTasker(contextHandle);
    }

    public string SessionKey => _taskerHandle != nint.Zero
        ? $"tasker:0x{_taskerHandle.ToInt64():x}"
        : $"ctx:0x{_contextHandle.ToInt64():x}";

    public bool IsStopping => _taskerHandle != nint.Zero && MaaNativeInterop.MaaTaskerStopping(_taskerHandle) != 0;

    public bool RunTask(string entry, string pipelineOverrideJson = "{}")
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;
        var overrideText = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
        var taskId = MaaNativeInterop.MaaContextRunTask(_contextHandle, entry, overrideText);
        return taskId != 0;
    }

    public MaaRecognitionDetail? RunRecognition(string entry, MaaBgrFrame frame, string pipelineOverrideJson = "{}")
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (string.IsNullOrWhiteSpace(entry) || frame.Channels != 3)
            return null;

        var imgBuf = MaaNativeInterop.MaaImageBufferCreate();
        if (imgBuf == nint.Zero)
            return null;

        try
        {
            var packed = PackContiguousBgr(frame);
            unsafe
            {
                fixed (byte* ptr = packed)
                {
                    if (MaaNativeInterop.MaaImageBufferSetRawData(imgBuf, (nint)ptr, frame.Width, frame.Height, Cv8UC3) == 0)
                        return null;
                }
            }

            var overrideText = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
            var recoId = MaaNativeInterop.MaaContextRunRecognition(_contextHandle, entry, overrideText, imgBuf);
            return recoId == 0 ? null : GetRecognitionDetail(recoId);
        }
        finally
        {
            MaaNativeInterop.MaaImageBufferDestroy(imgBuf);
        }
    }

    public bool RunAction(string entry, MaaRect box, string recoDetail = "", string pipelineOverrideJson = "{}")
    {
        if (string.IsNullOrWhiteSpace(entry))
            return false;

        var rectBuf = MaaNativeInterop.MaaRectCreate();
        if (rectBuf == nint.Zero)
            return false;

        try
        {
            MaaNativeInterop.MaaRectSet(rectBuf, box.X, box.Y, box.Width, box.Height);
            var overrideText = string.IsNullOrWhiteSpace(pipelineOverrideJson) ? "{}" : pipelineOverrideJson;
            var actId = MaaNativeInterop.MaaContextRunAction(_contextHandle, entry, overrideText, rectBuf, recoDetail ?? "");
            return actId != 0;
        }
        finally
        {
            MaaNativeInterop.MaaRectDestroy(rectBuf);
        }
    }

    public string? GetNodeDataJson(string nodeName)
    {
        if (string.IsNullOrWhiteSpace(nodeName))
            return null;

        var strBuf = MaaNativeInterop.MaaStringBufferCreate();
        if (strBuf == nint.Zero)
            return null;

        try
        {
            if (MaaNativeInterop.MaaContextGetNodeData(_contextHandle, nodeName, strBuf) == 0)
                return null;
            return MaaNativeInterop.ReadStringBuffer(strBuf);
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(strBuf);
        }
    }

    public MaaBgrFrame? GetCachedImage()
    {
        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return null;

        var imgBuf = MaaNativeInterop.MaaImageBufferCreate();
        if (imgBuf == nint.Zero)
            return null;

        try
        {
            if (MaaNativeInterop.MaaControllerCachedImage(ctrl, imgBuf) == 0)
                return null;
            return CopyImageBuffer(imgBuf);
        }
        finally
        {
            MaaNativeInterop.MaaImageBufferDestroy(imgBuf);
        }
    }

    public MaaBgrFrame? CaptureScreen()
    {
        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return null;

        var id = MaaNativeInterop.MaaControllerPostScreencap(ctrl);
        if (id == 0)
            return null;
        var status = MaaNativeInterop.MaaControllerWait(ctrl, id);
        if (status != MaaStatus.Succeeded)
            return null;

        return GetCachedImage();
    }

    public bool Click(int x, int y, int contact = 0, int pressure = 1)
    {
        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return false;

        var id = MaaNativeInterop.MaaControllerPostClickV2(ctrl, x, y, contact, pressure);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool TouchDown(int contact, int x, int y, int pressure = 1)
    {
        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return false;

        var id = MaaNativeInterop.MaaControllerPostTouchDown(ctrl, contact, x, y, pressure);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool TouchMove(int contact, int x, int y, int pressure = 1)
    {
        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return false;

        var id = MaaNativeInterop.MaaControllerPostTouchMove(ctrl, contact, x, y, pressure);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public bool TouchUp(int contact)
    {
        var ctrl = GetControllerHandle();
        if (ctrl == nint.Zero)
            return false;

        var id = MaaNativeInterop.MaaControllerPostTouchUp(ctrl, contact);
        return id != 0 && MaaNativeInterop.MaaControllerWait(ctrl, id) == MaaStatus.Succeeded;
    }

    public MaaRecognitionDetail? GetRecognitionDetail(long recoId)
    {
        if (_taskerHandle == nint.Zero || recoId == 0)
            return null;

        var nameBuf = MaaNativeInterop.MaaStringBufferCreate();
        var algoBuf = MaaNativeInterop.MaaStringBufferCreate();
        var boxBuf = MaaNativeInterop.MaaRectCreate();
        var detailBuf = MaaNativeInterop.MaaStringBufferCreate();

        if (nameBuf == nint.Zero || algoBuf == nint.Zero || boxBuf == nint.Zero || detailBuf == nint.Zero)
        {
            if (nameBuf != nint.Zero) MaaNativeInterop.MaaStringBufferDestroy(nameBuf);
            if (algoBuf != nint.Zero) MaaNativeInterop.MaaStringBufferDestroy(algoBuf);
            if (boxBuf != nint.Zero) MaaNativeInterop.MaaRectDestroy(boxBuf);
            if (detailBuf != nint.Zero) MaaNativeInterop.MaaStringBufferDestroy(detailBuf);
            return null;
        }

        try
        {
            var ok = MaaNativeInterop.MaaTaskerGetRecognitionDetail(
                _taskerHandle,
                recoId,
                nameBuf,
                algoBuf,
                out var hitByte,
                boxBuf,
                detailBuf,
                nint.Zero,
                nint.Zero);

            if (ok == 0)
                return null;

            var name = MaaNativeInterop.ReadStringBuffer(nameBuf);
            var algo = MaaNativeInterop.ReadStringBuffer(algoBuf);
            var rawJson = MaaNativeInterop.ReadStringBuffer(detailBuf);
            var hit = hitByte != 0;
            var box = hit ? MaaNativeInterop.ReadRect(boxBuf) : (MaaRect?)null;

            return ParseRecognitionDetail(recoId, name, algo, hit, box, rawJson);
        }
        finally
        {
            MaaNativeInterop.MaaStringBufferDestroy(nameBuf);
            MaaNativeInterop.MaaStringBufferDestroy(algoBuf);
            MaaNativeInterop.MaaRectDestroy(boxBuf);
            MaaNativeInterop.MaaStringBufferDestroy(detailBuf);
        }
    }

    public void SleepMs(int milliseconds)
    {
        if (milliseconds > 0)
            Thread.Sleep(milliseconds);
    }

    public static MaaRecognitionDetail ParseRecognitionDetail(
        long recoId,
        string name,
        string algorithm,
        bool hit,
        MaaRect? box,
        string rawDetailJson)
    {
        var filtered = new List<MaaOcrItem>();
        var all = new List<MaaOcrItem>();

        if (!string.IsNullOrWhiteSpace(rawDetailJson))
        {
            try
            {
                if (JsonNode.Parse(rawDetailJson) is JsonObject obj)
                {
                    ParseResultArray(obj["filtered"] as JsonArray, filtered);
                    ParseResultArray(obj["all"] as JsonArray, all);
                }
            }
            catch
            {
                // Keep raw JSON even if malformed.
            }
        }

        return new MaaRecognitionDetail(recoId, name, algorithm, hit, box, rawDetailJson, filtered, all);
    }

    internal static MaaBgrFrame? CopyImageBuffer(nint imgBuf)
    {
        if (imgBuf == nint.Zero || MaaNativeInterop.MaaImageBufferIsEmpty(imgBuf) != 0)
            return null;

        var width = MaaNativeInterop.MaaImageBufferWidth(imgBuf);
        var height = MaaNativeInterop.MaaImageBufferHeight(imgBuf);
        var channels = MaaNativeInterop.MaaImageBufferChannels(imgBuf);
        var rawPtr = MaaNativeInterop.MaaImageBufferGetRawData(imgBuf);
        if (width <= 0 || height <= 0 || channels <= 0 || rawPtr == nint.Zero)
            return null;

        var byteCount = checked(width * height * channels);
        var copy = new byte[byteCount];
        Marshal.Copy(rawPtr, copy, 0, byteCount);
        return new MaaBgrFrame(copy, width, height, channels, checked(width * channels));
    }

    private nint GetControllerHandle()
        => _taskerHandle != nint.Zero ? MaaNativeInterop.MaaTaskerGetController(_taskerHandle) : nint.Zero;

    private static byte[] PackContiguousBgr(MaaBgrFrame frame)
    {
        var rowBytes = checked(frame.Width * frame.Channels);
        if (frame.Stride == rowBytes && frame.Data.Length == checked(rowBytes * frame.Height))
            return frame.Data;

        var packed = new byte[checked(rowBytes * frame.Height)];
        for (var y = 0; y < frame.Height; y++)
        {
            Buffer.BlockCopy(frame.Data, y * frame.Stride, packed, y * rowBytes, rowBytes);
        }
        return packed;
    }

    private static void ParseResultArray(JsonArray? arr, List<MaaOcrItem> target)
    {
        if (arr is null)
            return;

        foreach (var node in arr)
        {
            if (node is not JsonObject item)
                continue;

            var text = item["text"]?.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? item["text"]!.GetValue<string>()
                : "";
            var score = 0.0;
            if (item["score"] is JsonValue sv && sv.TryGetValue<double>(out var s))
                score = s;

            var rect = default(MaaRect);
            if (item["box"] is JsonArray boxArr && boxArr.Count >= 4)
            {
                rect = new MaaRect(
                    ReadInt(boxArr[0]),
                    ReadInt(boxArr[1]),
                    ReadInt(boxArr[2]),
                    ReadInt(boxArr[3]));
            }

            target.Add(new MaaOcrItem(text, rect, score));
        }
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
}
