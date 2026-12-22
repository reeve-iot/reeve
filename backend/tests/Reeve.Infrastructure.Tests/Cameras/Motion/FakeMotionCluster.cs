using NSubstitute;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cameras.Motion;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

internal sealed class FakeMotionCluster : IBackendCluster
{
    private readonly Dictionary<Guid, ICameraMotionGrain> grains = [];

    public FakeMotionCluster()
    {
        Grains = Substitute.For<IGrainFactory>();
        Grains.GetGrain<ICameraMotionGrain>(Arg.Any<Guid>(), Arg.Any<string?>()).Returns(call => Of(call.Arg<Guid>()));
    }

    public IGrainFactory Grains { get; }

    public ICameraMotionGrain Of(Guid cameraId)
    {
        if (!grains.TryGetValue(cameraId, out var grain))
        {
            grains[cameraId] = grain = Substitute.For<ICameraMotionGrain>();
        }

        return grain;
    }
}
