using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Discovery;

[KeepAlive]
internal sealed class DiscoveryCandidatesGrain(
    IApplicationScopes scopes, IApplicationClock clock, ILogger<DiscoveryCandidatesGrain> logger) : Grain, IDiscoveryCandidatesGrain
{
    private DiscoveryCandidateList candidates = null!;

    public override async Task OnActivateAsync(CancellationToken cancellationToken) =>
        candidates = await DiscoveryCandidateList.ReadAsync(scopes, clock.Time, logger, cancellationToken);

    public async Task<SightingsOutcome> SeenAsync(DeviceSighting[] sightings)
    {
        var outcome = await candidates.SeenAsync(sightings);
        if (candidates.MissesStoredRows)
        {
            DeactivateOnIdle();
        }

        return outcome;
    }

    public Task<HeldCandidate[]> ListAsync() => Task.FromResult(candidates.Current());

    public Task<HeldCandidate?> DismissAsync(Guid id) => candidates.DismissAsync(id);
}
