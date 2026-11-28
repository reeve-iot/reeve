using Reeve.Application.Workloads;
using Reeve.Domain.Workloads;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Providers;

using Reeve.Workloads.Domain;
namespace Reeve.Infrastructure.Plugins;

internal sealed class WorkloadEndpointResolver(
    Guid pluginInstanceId,
    IWorkloadInstanceRepository instanceRepository) : IWorkloadEndpointResolver
{
    public async Task<string?> TryResolveWorkloadHostAsync(string workloadId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workloadId);

        var owned = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken).ConfigureAwait(false);

        var target = owned.FirstOrDefault(i => string.Equals(i.WorkloadId, workloadId, StringComparison.Ordinal));
        if (target is null)
        {
            return null;
        }

        return DefaultWorkloadResourceNamer.Instance.ObjectName(
            new WorkloadNamingSubject { GroupId = target.GroupId, WorkloadId = target.WorkloadId, Inst8 = target.Inst8 });
    }
}
