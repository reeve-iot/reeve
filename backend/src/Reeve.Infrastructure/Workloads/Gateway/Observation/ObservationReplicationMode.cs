using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal enum ObservationReplicationSettingSource
{
    Explicit,
    Default,
}

internal interface IObservationReplicationMode
{
    bool Enabled { get; }
    ObservationReplicationSettingSource Source { get; }
}

internal sealed class ObservationReplicationMode : IObservationReplicationMode
{
    public ObservationReplicationMode(IOptions<WorkloadObservationReplicationOptions> options)
    {
        if (options.Value.Enabled is { } configured)
        {
            Enabled = configured;
            Source = ObservationReplicationSettingSource.Explicit;
        }
        else
        {
            Enabled = true;
            Source = ObservationReplicationSettingSource.Default;
        }
    }

    public bool Enabled { get; }
    public ObservationReplicationSettingSource Source { get; }
}
