using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 1 native parity for Python Debug (src/agent/custom/action/debug.py).
/// Supports Debug.OCR, Debug.Match, Debug.Do, and fallback node logging.
/// </summary>
public sealed class DebugAction : IMaaCustomAction
{
    public const string HandlerName = "Debug";
    public string Name => HandlerName;

    private readonly AtomicStateStore _stateStore;
    private readonly Action<string>? _log;

    public DebugAction(AtomicStateStore stateStore, Action<string>? log = null)
    {
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _log = log;
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        switch (param.NodeName)
        {
            case "Debug.OCR":
            {
                var detail = param.RecognitionDetail?.RawDetailJson ?? "";
                _stateStore.AppendOcrDebugLog(param.NodeName, detail);
                _log?.Invoke($"[Debug.OCR] wrote ocr_detail.log ({detail.Length} chars)");
                break;
            }
            case "Debug.Match":
                _log?.Invoke($"[Debug.Match] {param.RecognitionDetail?.RawDetailJson ?? ""}");
                break;
            case "Debug.Do":
                context.TouchDown(0, 330, 550);
                context.SleepMs(500);
                context.TouchMove(0, 330, 15);
                context.SleepMs(1000);
                context.TouchUp(0);
                break;
            default:
                _log?.Invoke($"[Debug] node={param.NodeName}");
                break;
        }

        return true;
    }
}
