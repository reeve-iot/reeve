namespace Reeve.Infrastructure.Workflows.Waking;

internal sealed class WorkflowRunWaitSources(DevicePropertyWaits properties, HelperValueWaits helpers)
{
    public IReadOnlyList<IWorkflowRunWaitSource> All { get; } = [properties, helpers];

    public bool Owns(string key) => All.Any(source => source.Claim([key]) is not null);

    public void Detach(Guid executionId, string key, long waitSequence)
    {
        foreach (var source in All)
        {
            source.Detach(executionId, key, waitSequence);
        }
    }
}
