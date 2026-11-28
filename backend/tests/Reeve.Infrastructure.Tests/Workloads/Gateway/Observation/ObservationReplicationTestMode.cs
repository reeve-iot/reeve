using NSubstitute;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

internal static class ObservationReplicationTestMode
{
    public static IObservationReplicationMode Create(bool enabled)
    {
        var mode = Substitute.For<IObservationReplicationMode>();
        mode.Enabled.Returns(enabled);
        mode.AnnouncesSessions.Returns(enabled);
        mode.Source.Returns(ObservationReplicationSettingSource.Explicit);
        return mode;
    }
}
