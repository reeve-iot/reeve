using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Providers.Docker;

namespace Reeve.Infrastructure.Workloads;

public sealed record DockerSingleInstanceRefusal(bool SelectionIsDocker, int DockerRowCount)
{
    public string Message { get; } =
        "The Docker workload provider runs on a single backend instance, and this backend is clustered "
        + "(Coordination:Clustered=true). "
        + (SelectionIsDocker ? "The orchestrator settings select Docker, or automatic detection resolves to it. " : string.Empty)
        + (DockerRowCount > 0 ? $"{DockerRowCount} workload(s) are still managed on Docker. " : string.Empty)
        + "Run one backend with Coordination:Clustered unset or false and the Docker socket mounted; that works whatever "
        + "state the workloads are in. To cluster, first switch each Healthy or Degraded Docker workload to Manual, "
        + "uninstall the others, and set the workload provider to Automatic. See docs/operations/troubleshooting.md.";
}

public static class DockerSingleInstanceRule
{
    public static DockerSingleInstanceRefusal? Evaluate(
        bool clustered,
        WorkloadProviderId? selected,
        IEnumerable<WorkloadInstance> instances)
    {
        if (!clustered)
        {
            return null;
        }

        var selectionIsDocker = selected == DockerProvider.Id;
        var rows = instances.Count(row =>
            row.Provider == DockerProvider.Id
            && !(row.IsReconcileFrozen && row.State != WorkloadInstanceState.Switching));

        return selectionIsDocker || rows > 0 ? new DockerSingleInstanceRefusal(selectionIsDocker, rows) : null;
    }
}
