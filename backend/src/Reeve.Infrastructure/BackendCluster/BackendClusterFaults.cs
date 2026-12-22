using Reeve.Application.Workflows;

namespace Reeve.Infrastructure.BackendCluster;

internal static class BackendClusterFaults
{
    public static bool IsUnreadable(Exception exception) =>
        exception is WorkflowHostStartingException or TimeoutException or global::Orleans.Runtime.OrleansException;
}
