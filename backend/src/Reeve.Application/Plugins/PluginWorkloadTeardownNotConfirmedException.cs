namespace Reeve.Application.Plugins;

public sealed class PluginWorkloadTeardownNotConfirmedException(
    Guid instanceId, IReadOnlyList<Guid> workloadInstanceIds, int workloadInstanceCount, Exception? innerException = null)
    : Exception(DescribeRefusal(instanceId, workloadInstanceIds.Count, workloadInstanceCount), innerException)
{
    public Guid InstanceId { get; } = instanceId;

    public IReadOnlyList<Guid> WorkloadInstanceIds { get; } = workloadInstanceIds;

    private static string DescribeRefusal(Guid instanceId, int stranded, int total)
    {
        var message = $"Plugin instance '{instanceId}' was not deleted: {stranded} of its {total} workload "
            + "instance(s) did not reach Terminating, and deleting it would orphan them. It is disabled and marked Deleting.";

        return message + " Retry the delete.";
    }
}
