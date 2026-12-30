using NSubstitute;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Discovery;

namespace Reeve.Infrastructure.Tests.Discovery;

internal sealed class RecordingDiscoveryCandidates : IDiscoveryCandidatesGrain
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string Type, string Identifier), DeviceSighting> seen = [];

    public RecordingDiscoveryCandidates()
    {
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IDiscoveryCandidatesGrain>(0).Returns(this);
        Cluster = Substitute.For<IBackendCluster>();
        Cluster.Grains.Returns(grains);
    }

    public IBackendCluster Cluster { get; }

    public Func<DeviceSighting[], SightingsOutcome> Answer { get; set; } = _ => new SightingsOutcome(0, null);

    public IReadOnlyList<DeviceSighting> Seen
    {
        get
        {
            lock (gate)
            {
                return [.. seen.Values];
            }
        }
    }

    public void Forget()
    {
        lock (gate)
        {
            seen.Clear();
        }
    }

    public Task<SightingsOutcome> SeenAsync(DeviceSighting[] sightings)
    {
        var outcome = Answer(sightings);
        lock (gate)
        {
            foreach (var sighting in sightings)
            {
                seen[(sighting.Type, sighting.Identifier)] = sighting;
            }
        }

        return Task.FromResult(outcome);
    }

    public Task<HeldCandidate[]> ListAsync() => throw new NotSupportedException();

    public Task<HeldCandidate?> DismissAsync(Guid id) => throw new NotSupportedException();
}
