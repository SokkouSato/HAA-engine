using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Actions;

/// <summary>
/// Wave 1 native parity for Python DungeonFail (src/agent/custom/action/dungeon_fail.py).
/// Aborts entered mismatched dungeon, attempts Global.GoBackToHomePage unless stopping, and returns false.
/// </summary>
public sealed class DungeonFailAction : IMaaCustomAction
{
    public const string HandlerName = "DungeonFail";
    public string Name => HandlerName;

    public bool Run(IMaaActionContext context, MaaActionParam param)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            if (!context.IsStopping)
                context.RunTask("Global.GoBackToHomePage");
        }
        catch
        {
            // Match Python parity: never propagate teardown navigation error.
        }
        return false;
    }
}
