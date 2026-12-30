using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

internal sealed class WorkloadObservationView(
    Guid pluginInstanceId,
    IConfigView<DeploymentState> deployments,
    IWorkloadInstanceRepository instanceRepository,
    IWorkloadSessionRegistry sessionRegistry) : IWorkloadObservationView
{
    private static readonly ObservationFreshness Live = new(ObservationAvailability.Local, Complete: true, BehindOwner: null, OwnerPaused: false);

    private static readonly ObservationFreshness Unavailable = new(ObservationAvailability.Unavailable, Complete: false, BehindOwner: null, OwnerPaused: false);

    public async ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default)
    {
        if (!await OwnsAsync(instanceId, ct).ConfigureAwait(false))
        {
            return Unavailable;
        }

        var location = await sessionRegistry.LocateAsync(instanceId, ct).ConfigureAwait(false);
        return location is AdapterSessionLocation.Here or AdapterSessionLocation.At ? Live : Unavailable;
    }

    private async ValueTask<bool> OwnsAsync(Guid instanceId, CancellationToken ct)
    {
        if (deployments.TryGet()?.Workload(instanceId) is { } held)
        {
            return held.GroupInstanceId == pluginInstanceId;
        }

        var stored = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, ct).ConfigureAwait(false);
        return stored.Any(instance => instance.Id == instanceId);
    }

    public ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout, CancellationToken ct = default) =>
        GetFreshnessAsync(instanceId, ct);

    public ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default) => ValueTask.CompletedTask;
}
