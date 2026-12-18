using System.Collections.Concurrent;

namespace Reeve.PluginHost.Envelope;

internal sealed class BindingHomes
{
    private readonly ConcurrentDictionary<Guid, string> homes = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> losses = new(StringComparer.Ordinal);

    public void Remember(Guid bindingId, string homeReplicaId)
    {
        homes[bindingId] = homeReplicaId;
        if (losses.TryGetValue(homeReplicaId, out var source) && source.IsCancellationRequested)
        {
            losses.TryUpdate(homeReplicaId, new CancellationTokenSource(), source);
        }
    }

    public void Forget(Guid bindingId) => homes.TryRemove(bindingId, out _);

    public string? HomeOf(Guid bindingId) => homes.GetValueOrDefault(bindingId);

    public CancellationToken LostOf(string home) => losses.GetOrAdd(home, _ => new CancellationTokenSource()).Token;

    public void Settle(IReadOnlySet<string> live)
    {
        foreach (var home in homes.Values.Distinct(StringComparer.Ordinal))
        {
            losses.GetOrAdd(home, _ => new CancellationTokenSource());
        }

        foreach (var (home, source) in losses)
        {
            switch (live.Contains(home), source.IsCancellationRequested)
            {
                case (false, false):
                    source.Cancel();
                    break;
                case (true, true):
                    losses.TryUpdate(home, new CancellationTokenSource(), source);
                    break;
            }
        }
    }
}
