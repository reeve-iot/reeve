using Orleans;
using Orleans.Concurrency;

namespace Reeve.Infrastructure.Discovery;

[Alias("reeve.discovery.IDiscoveryCandidatesGrain")]
public interface IDiscoveryCandidatesGrain : IGrainWithIntegerKey
{
    [Alias("Seen"), ResponseTimeout("00:02:00")]
    Task<SightingsOutcome> SeenAsync(DeviceSighting[] sightings);

    [Alias("List"), AlwaysInterleave]
    Task<HeldCandidate[]> ListAsync();

    [Alias("Dismiss")]
    Task<HeldCandidate?> DismissAsync(Guid id);
}
