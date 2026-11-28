using Reeve.Contracts;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class SceneNotDeliveredException(Guid sceneId, IReadOnlyCollection<SkippedSceneAction> skipped)
    : InvalidOperationException(Describe(sceneId, skipped)), IWorkflowCodedException
{
    public const string NothingDelivered = "scene.nothing-delivered";

    public string Code => NothingDelivered;

    public Guid SceneId { get; } = sceneId;

    public IReadOnlyCollection<SkippedSceneAction> Skipped { get; } = skipped;

    public bool EveryTargetOffline => skipped.All(skip =>
        skip.Reason is SkippedSceneActionReason.DeviceOffline or SkippedSceneActionReason.DeviceTimeout);

    public bool EveryTargetRemoved => skipped.All(skip => skip.Reason is SkippedSceneActionReason.DeviceNotFound);

    public static string Describe(Guid sceneId, IReadOnlyCollection<SkippedSceneAction> skipped) =>
        $"Scene '{sceneId}' reached no device: all {skipped.Count} of its action(s) were skipped ({SkipSummary(skipped)}).";

    public static string SkipSummary(IReadOnlyCollection<SkippedSceneAction> skipped) =>
        string.Join(", ", skipped.GroupBy(skip => skip.Reason).OrderBy(group => group.Key)
            .Select(group => $"{group.Key} x{group.Count()}"));
}
