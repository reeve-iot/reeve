using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

internal sealed class WorkloadObservationView(
    Guid pluginInstanceId,
    IWorkloadInstanceRepository instanceRepository,
    IWorkloadSessionRegistry sessionRegistry) : IWorkloadObservationView
{
    private static readonly ObservationFreshness Live = new(ObservationAvailability.Local, Complete: true, BehindOwner: null, OwnerPaused: false);

    private static readonly ObservationFreshness Unavailable = new(ObservationAvailability.Unavailable, Complete: false, BehindOwner: null, OwnerPaused: false);

    public async ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default)
    {
        var owned = await instanceRepository.ListByPluginInstanceAsync(pluginInstanceId, ct).ConfigureAwait(false);
        if (owned.All(instance => instance.Id != instanceId))
        {
            return Unavailable;
        }

        var locality = await sessionRegistry.GetLocalityAsync(instanceId, ct).ConfigureAwait(false);
        return locality is WorkloadSessionLocality.Local or WorkloadSessionLocality.Remote ? Live : Unavailable;
    }

    public ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout, CancellationToken ct = default) =>
        GetFreshnessAsync(instanceId, ct);

    public ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default) => ValueTask.CompletedTask;
}
