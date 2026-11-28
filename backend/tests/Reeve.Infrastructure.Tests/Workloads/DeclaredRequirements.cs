using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;

namespace Reeve.Infrastructure.Tests.Workloads;

internal sealed class DeclaredRequirements(Func<string, DeploymentManifest?> deploymentOf) : IWorkloadRequirementsService
{
    public const string Fingerprint = "fp-judged";

    public Task<WorkloadRequirementsResult> ForInstallAsync(
        WorkloadInstallRequirementsQuery query, CancellationToken cancellationToken = default)
    {
        if (deploymentOf(query.GroupId) is not { } deployment)
        {
            return Task.FromResult(WorkloadRequirementsResult.NotFound("no deployment (test)"));
        }

        var after = deployment.Workloads.ToDictionary(
            w => w.Id,
            w => WorkloadPrivilegeRequirements.FromWorkload(w, new Dictionary<string, string>()),
            StringComparer.Ordinal);
        return Task.FromResult(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
        {
            After = after,
            Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
            AddedWorkloadIds = [.. after.Keys],
            RemovedWorkloadIds = [],
            Fingerprint = Fingerprint,
        }));
    }

    public Task<WorkloadRequirementsResult> ForParameterEditAsync(
        Guid workloadInstanceId, IReadOnlyDictionary<string, string?> newValues, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<WorkloadRequirementsResult> ForUpdateAsync(
        Guid moduleInstanceId,
        string targetVersion,
        IReadOnlyDictionary<string, string?>? operatorParameters = null,
        IReadOnlyCollection<string>? adoptDeclaredResourceWorkloadIds = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
