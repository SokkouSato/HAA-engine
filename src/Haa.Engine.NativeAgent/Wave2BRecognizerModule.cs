using Haa.Engine.Maa;
using Haa.Engine.NativeAgent.Recognizers;
using Haa.Engine.NativeAgent.Vision;

namespace Haa.Engine.NativeAgent;

/// <summary>
/// Wave 2B NativeAOT-safe recognizer module registering TraverseMatch and GroupAvatarInfo
/// with exact MaaFramework @AgentServer.custom_recognition handler name parity.
/// </summary>
public sealed class Wave2BRecognizerModule : INativeHandlerModule
{
    public const string Id = "wave2b";
    public string ModuleId => Id;
    public string Wave => Id;

    public static readonly MaaHandlerDependencyMetadata GroupAvatarInfoDependencies = new(
        DirectRecognitionHandlers: [TraverseMatchRecognizer.HandlerName]);

    public IReadOnlyList<NativeHandlerDescriptor> Handlers { get; } =
    [
        new(GroupAvatarInfoRecognizer.HandlerName, NativeHandlerKind.Recognizer, Id),
        new(TraverseMatchRecognizer.HandlerName, NativeHandlerKind.Recognizer, Id)
    ];

    public bool TryRegister(
        string handlerName,
        MaaCustomHandlerRegistry registry,
        NativeHandlerRegistrationContext context)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(context);

        Func<AvatarIndexV2?> indexProvider = context.GetAvatarIndex;
        switch (handlerName)
        {
            case GroupAvatarInfoRecognizer.HandlerName:
                registry.RegisterRecognition(
                    new GroupAvatarInfoRecognizer(context.WorkspaceRoot, indexProvider),
                    GroupAvatarInfoDependencies);
                return true;
            case TraverseMatchRecognizer.HandlerName:
                registry.RegisterRecognition(
                    new TraverseMatchRecognizer(
                        context.WorkspaceRoot,
                        avatarIndexProvider: indexProvider,
                        metadataProvider: context.GetTraverseMetadata,
                        assetsDirectory: context.AssetsDirectory));
                return true;
            default:
                return false;
        }
    }
}
