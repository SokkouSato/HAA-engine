using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 1 native parity for Python MissionLogic (src/agent/custom/action/missions_logic.py).
/// Handles reset_battle, check_weekly_stop, and mark_run_complete operations with timeout guard.
/// </summary>
public sealed class MissionLogicAction : IMaaCustomAction
{
    public const string HandlerName = "MissionLogic";
    public string Name => HandlerName;

    private readonly NativeSessionStore _sessions;
    private readonly NativeTimeoutGuard _timeoutGuard;

    public MissionLogicAction(NativeSessionStore sessions, NativeTimeoutGuard? timeoutGuard = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _timeoutGuard = timeoutGuard ?? new NativeTimeoutGuard();
    }

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(param);

        try
        {
            if (_timeoutGuard.CheckTimeout(param.NodeName))
                return false;

            var session = _sessions.GetOrCreate(context.SessionKey);
            var op = ResolveOperation(param);

            switch (op)
            {
                case "reset_battle":
                    session.ResetBattleState();
                    _sessions.Save(context.SessionKey);
                    return true;
                case "check_weekly_stop":
                    if (session.IsFirstRun)
                    {
                        session.ShowSupport = false;
                        _sessions.Save(context.SessionKey);
                    }
                    return session.ShowSupport;
                case "mark_run_complete":
                    session.IsFirstRun = false;
                    _sessions.Save(context.SessionKey);
                    return true;
                default:
                    return true;
            }
        }
        finally
        {
            _timeoutGuard.StopMonitoring(param.NodeName);
        }
    }

    public static string ResolveOperation(MaaActionParam param)
    {
        if (!string.IsNullOrWhiteSpace(param.CustomActionParam))
        {
            try
            {
                if (JsonNode.Parse(param.CustomActionParam) is JsonObject obj &&
                    obj["op"] is JsonValue opVal &&
                    opVal.GetValueKind() == JsonValueKind.String)
                {
                    var op = opVal.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(op))
                        return op.Trim();
                }
            }
            catch
            {
                // Fallback to node-name mapping.
            }
        }

        return param.NodeName switch
        {
            "Dungeon.Entry" => "reset_battle",
            "CheckWeeklyMissions.Stop" => "check_weekly_stop",
            "ShowSupporterScreen.SetRun" => "mark_run_complete",
            _ => ""
        };
    }
}
