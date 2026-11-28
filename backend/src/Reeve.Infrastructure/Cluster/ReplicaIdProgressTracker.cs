namespace Reeve.Infrastructure.Cluster;

public sealed record ReplicaIdClaim(string Nonce, long LastSeen);

public sealed record ReplicaIdProgressSnapshot(IReadOnlySet<string> ProgressingNonces, bool HasSustainedForeignProgress);

public sealed class ReplicaIdProgressTracker(TimeProvider timeProvider, TimeSpan peerGrace)
{
    private sealed record Progress(long LastSeen, long LastChangedAt, long ProgressStartedAt);

    private readonly Dictionary<string, Progress> progressByNonce = new(StringComparer.Ordinal);

    public void Reset() => progressByNonce.Clear();

    public ReplicaIdProgressSnapshot Observe(IReadOnlyCollection<ReplicaIdClaim> claims, string? ownNonce = null)
    {
        var now = timeProvider.GetTimestamp();
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var claim in claims)
        {
            seen.Add(claim.Nonce);
            if (!progressByNonce.TryGetValue(claim.Nonce, out var previous))
            {
                progressByNonce[claim.Nonce] = new Progress(claim.LastSeen, now, now);
                changed.Add(claim.Nonce);
                continue;
            }

            if (previous.LastSeen == claim.LastSeen)
                continue;

            var continuous = timeProvider.GetElapsedTime(previous.LastChangedAt, now) < peerGrace;
            progressByNonce[claim.Nonce] = new Progress(claim.LastSeen, now, continuous ? previous.ProgressStartedAt : now);
            changed.Add(claim.Nonce);
        }

        foreach (var missing in progressByNonce.Keys.Where(nonce => !seen.Contains(nonce)).ToArray())
            progressByNonce.Remove(missing);

        var progressing = progressByNonce
            .Where(pair => timeProvider.GetElapsedTime(pair.Value.LastChangedAt, now) < peerGrace)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.Ordinal);
        var conflict = progressByNonce.Any(pair =>
            !string.Equals(pair.Key, ownNonce, StringComparison.Ordinal)
            && changed.Contains(pair.Key)
            && timeProvider.GetElapsedTime(pair.Value.ProgressStartedAt, now) > peerGrace);

        return new ReplicaIdProgressSnapshot(progressing, conflict);
    }
}
