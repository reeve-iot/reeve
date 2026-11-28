namespace Reeve.Application.Devices.ModelChanges;

public interface IDeviceReferenceMap
{
    Guid? MapDevice(Guid oldDeviceId);

    (Guid DeviceId, string Key)? MapDeviceKey(Guid oldDeviceId, string key);
}

public interface IWorkflowDraftRewriter
{
    Task<IReadOnlyList<Guid>> CandidatesAsync(IReadOnlyCollection<Guid> oldDeviceIds, CancellationToken cancellationToken);

    Task<WorkflowDraftRewriteResult> RewriteAsync(IDeviceReferenceMap map, IReadOnlyCollection<Guid> oldDeviceIds,
        IReadOnlyCollection<Guid> lockedWorkflowIds, CancellationToken cancellationToken);
}

public interface IWorkflowInputDeclarations
{
    Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> PropertyParametersAsync(IReadOnlyCollection<Guid> workflowIds,
        CancellationToken cancellationToken);
}

public sealed record WorkflowDraftKeyChange(Guid WorkflowId, string OldReference, string NewReference);

public sealed record WorkflowDraftRewriteResult(IReadOnlyList<Guid> RewrittenWorkflowIds, IReadOnlyList<string> Skipped,
    IReadOnlyList<WorkflowDraftKeyChange>? KeyChanges = null)
{
    public static readonly WorkflowDraftRewriteResult None = new([], []);

    public IReadOnlyList<WorkflowDraftKeyChange> KeyChanges { get; } = KeyChanges ?? [];
}
