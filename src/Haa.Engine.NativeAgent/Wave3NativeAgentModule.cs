using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;

namespace Haa.Engine.NativeAgent;

/// <summary>
/// Wave 3 NativeAOT-safe handler module registering AutoCombat, CombatDrink, Formation,
/// and SelectSupport with exact MaaFramework handler name parity (bringing active native
/// coverage to 17/17 = 100% zero-Python cutover).
/// </summary>
public sealed class Wave3NativeAgentModule : INativeHandlerModule
{
    public const string Id = "wave3";
    public string ModuleId => Id;
    public string Wave => Id;

    public IReadOnlyList<NativeHandlerDescriptor> Handlers { get; } =
    [
        new(AutoCombatAction.HandlerName, NativeHandlerKind.Action, Id),
        new(CombatDrinkAction.HandlerName, NativeHandlerKind.Action, Id),
        new(FormationAction.HandlerName, NativeHandlerKind.Action, Id),
        new(SelectSupportAction.HandlerName, NativeHandlerKind.Action, Id)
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
            FormationAction.HandlerName => new FormationAction(
                context.WorkspaceRoot,
                context.SessionStore,
                context.TinyOcrEngine,
                context.TimeoutGuard,
                context.GetAvatarIndex,
                context.GetTraverseMetadata,
                context.Log),
            SelectSupportAction.HandlerName => new SelectSupportAction(
                context.WorkspaceRoot,
                context.SessionStore,
                context.TinyOcrEngine,
                context.TimeoutGuard,
                context.GetAvatarIndex,
                context.GetTraverseMetadata,
                context.Clock,
                log: context.Log),
            _ => null
        };

        if (action is null)
            return false;

        registry.RegisterAction(action);
        return true;
    }
}
