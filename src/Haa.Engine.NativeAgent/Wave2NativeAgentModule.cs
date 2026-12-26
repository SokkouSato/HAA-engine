using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Actions;

namespace Haa.Engine.NativeAgent;

/// <summary>
/// Wave 2A NativeAOT-safe handler module registering GoBack, WeeklyMission, TeamSelect,
/// CloseTeamSelect, and QuestSelect with exact MaaFramework handler name parity.
/// </summary>
public sealed class Wave2NativeAgentModule : INativeHandlerModule
{
    public const string Id = "wave2";
    public string ModuleId => Id;
    public string Wave => Id;

    public IReadOnlyList<NativeHandlerDescriptor> Handlers { get; } =
    [
        new(CloseTeamSelectAction.HandlerName, NativeHandlerKind.Action, Id),
        new(GoBackAction.HandlerName, NativeHandlerKind.Action, Id),
        new(QuestSelectAction.HandlerName, NativeHandlerKind.Action, Id),
        new(TeamSelectAction.HandlerName, NativeHandlerKind.Action, Id),
        new(WeeklyMissionAction.HandlerName, NativeHandlerKind.Action, Id)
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
            CloseTeamSelectAction.HandlerName => new CloseTeamSelectAction(context.TimeoutGuard),
            GoBackAction.HandlerName => new GoBackAction(context.TimeoutGuard, context.Log),
            QuestSelectAction.HandlerName => new QuestSelectAction(
                context.SessionStore,
                context.StateStore,
                timeoutGuard: context.TimeoutGuard,
                clock: context.Clock,
                log: context.Log,
                tinyOcrProvider: context.GetTinyOcrEngine),
            TeamSelectAction.HandlerName => new TeamSelectAction(context.TimeoutGuard, context.Log),
            WeeklyMissionAction.HandlerName => new WeeklyMissionAction(
                context.SessionStore,
                context.StateStore,
                context.TimeoutGuard,
                context.Log),
            _ => null
        };

        if (action is null)
            return false;

        registry.RegisterAction(action);
        return true;
    }
}
