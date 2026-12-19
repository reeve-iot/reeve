using System.Collections.Concurrent;

namespace Reeve.PluginHost.Envelope;

internal sealed class BindingHomes
{
    private readonly ConcurrentDictionary<Guid, HomeKey> homes = new();
    private readonly ConcurrentDictionary<HomeKey, CancellationTokenSource> losses = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> refusals = new();

    public void Remember(Guid bindingId, string homeReplicaId, string? incarnation = null)
    {
        var key = new HomeKey(homeReplicaId, incarnation);
        homes[bindingId] = key;
        refusals.TryAdd(bindingId, new CancellationTokenSource());
        if (losses.TryGetValue(key, out var source) && source.IsCancellationRequested)
        {
            losses.TryUpdate(key, new CancellationTokenSource(), source);
        }
    }

    public void Forget(Guid bindingId)
    {
        homes.TryRemove(bindingId, out _);
        refusals.TryRemove(bindingId, out _);
    }

    public void Refused(Guid bindingId)
    {
        if (refusals.TryGetValue(bindingId, out var source))
        {
            source.Cancel();
        }
    }

    public CancellationToken RefusedOf(Guid bindingId) =>
        refusals.TryGetValue(bindingId, out var source) ? source.Token : CancellationToken.None;

    public string? HomeOf(Guid bindingId) => homes.GetValueOrDefault(bindingId)?.ReplicaId;

    public CancellationToken LostOf(string home, string? incarnation = null) =>
        losses.GetOrAdd(new HomeKey(home, incarnation), _ => new CancellationTokenSource()).Token;

    public CancellationToken LostOfBinding(Guid bindingId) =>
        homes.TryGetValue(bindingId, out var key) ? LostOf(key.ReplicaId, key.Incarnation) : CancellationToken.None;

    public void Settle(IReadOnlyDictionary<string, string> live)
    {
        foreach (var key in homes.Values.Distinct())
        {
            losses.GetOrAdd(key, _ => new CancellationTokenSource());
        }

        foreach (var (key, source) in losses)
        {
            var isLive = live.TryGetValue(key.ReplicaId, out var incarnation) && (key.Incarnation is null || key.Incarnation == incarnation);
            switch (isLive, source.IsCancellationRequested)
            {
                case (false, false):
                    source.Cancel();
                    break;
                case (true, true):
                    losses.TryUpdate(key, new CancellationTokenSource(), source);
                    break;
            }
        }
    }

    private sealed record HomeKey(string ReplicaId, string? Incarnation);
}
