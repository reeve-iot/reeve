namespace Reeve.Infrastructure.Cluster;

public sealed class ReplicaIdClaimPruner(TimeProvider timeProvider)
{
    private sealed record Observation(long LastSeen, long LastChangedAt);

    private readonly Dictionary<string, Observation> observed = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> FindStale(IReadOnlyCollection<ReplicaIdClaim> claims, string ownNonce, TimeSpan staleAfter)
    {
        var now = timeProvider.GetTimestamp();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stale = new List<string>();
        foreach (var claim in claims)
        {
            seen.Add(claim.Nonce);
            if (!observed.TryGetValue(claim.Nonce, out var prior))
            {
                observed[claim.Nonce] = new Observation(claim.LastSeen, now);
                continue;
            }

            if (prior.LastSeen != claim.LastSeen)
            {
                observed[claim.Nonce] = new Observation(claim.LastSeen, now);
                continue;
            }

            if (!string.Equals(claim.Nonce, ownNonce, StringComparison.Ordinal)
                && timeProvider.GetElapsedTime(prior.LastChangedAt, now) >= staleAfter)
                stale.Add(claim.Nonce);
        }

        foreach (var missing in observed.Keys.Where(nonce => !seen.Contains(nonce)).ToArray())
            observed.Remove(missing);
        return stale;
    }
}
