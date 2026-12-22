using NSubstitute;
using Orleans;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

internal sealed class FakeBabyMonitorCluster : IBackendCluster
{
    private readonly Dictionary<Guid, IBabyMonitorProfileGrain> rooms = [];

    public FakeBabyMonitorCluster()
    {
        Grains = Substitute.For<IGrainFactory>();
        Grains.GetGrain<IBabyMonitorProfileGrain>(Arg.Any<Guid>(), Arg.Any<string?>()).Returns(call => Of(call.Arg<Guid>()));
    }

    public IGrainFactory Grains { get; }

    public IBabyMonitorProfileGrain Of(Guid profileId)
    {
        if (!rooms.TryGetValue(profileId, out var room))
        {
            rooms[profileId] = room = Substitute.For<IBabyMonitorProfileGrain>();
        }

        return room;
    }
}
