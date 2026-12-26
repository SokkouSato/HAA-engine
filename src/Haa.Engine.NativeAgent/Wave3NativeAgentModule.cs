using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;

namespace Haa.Engine.NativeAgent;

/// <summary>
/// Wave 3A NativeAOT-safe handler module registering AutoCombat and CombatDrink
/// with exact MaaFramework handler name parity (bringing active native coverage to 15/17).
/// </summary>
public sealed class Wave3NativeAgentModule : INativeHandlerModule
{
    public const string Id = "wave3";
    public string ModuleId => Id;
    public string Wave => Id;

    public IReadOnlyList<NativeHandlerDescriptor> Handlers { get; } =
    [
        new(AutoCombatAction.HandlerName, NativeHandlerKind.Action, Id),
        new(CombatDrinkAction.HandlerName, NativeHandlerKind.Action, Id)
    ];

    public bool TryRegister(
        string handlerName,
        MaaCustomHandlerRegistry registry,
        NativeHandlerRegistrationContext context)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(context);

        IMaaCustomAction? action = handlerName switch
        {
            AutoCombatAction.HandlerName => new AutoCombatAction(
                context.WorkspaceRoot,
                context.SessionStore,
                context.StateStore,
                context.TinyOcrEngine,
                context.TimeoutGuard,
                context.Clock,
                context.Log),
            CombatDrinkAction.HandlerName => new CombatDrinkAction(
                context.SessionStore,
                context.TinyOcrEngine,
                context.TimeoutGuard,
                context.Clock,
                context.Log),
            _ => null
        };

        if (action is null)
            return false;

        registry.RegisterAction(action);
        return true;
    }
}
