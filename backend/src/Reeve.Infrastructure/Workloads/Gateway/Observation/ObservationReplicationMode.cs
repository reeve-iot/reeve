using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal enum ObservationReplicationSettingSource
{
    Explicit,
    Coordination,
    Default,
}

internal interface IObservationReplicationMode
{
    bool Enabled { get; }
    bool AnnouncesSessions { get; }
    ObservationReplicationSettingSource Source { get; }
}

internal sealed class ObservationReplicationMode : IObservationReplicationMode
{
    public ObservationReplicationMode(IOptions<WorkloadObservationReplicationOptions> options,
        IOptions<CoordinationOptions> coordination, IOwnershipCoordinationMode ownership)
    {
        IsClustered = ownership.IsClustered;
        if (options.Value.Enabled is { } configured)
        {
            Enabled = configured;
            Source = ObservationReplicationSettingSource.Explicit;
        }
        else
        {
            Enabled = IsClustered;
            Source = coordination.Value.Clustered is null
                ? ObservationReplicationSettingSource.Default
                : ObservationReplicationSettingSource.Coordination;
        }
    }

    public bool Enabled { get; }
    public bool IsClustered { get; }
    public bool AnnouncesSessions => Enabled || IsClustered;
    public ObservationReplicationSettingSource Source { get; }
}
