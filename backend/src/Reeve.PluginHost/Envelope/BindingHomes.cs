using System.Collections.Concurrent;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Envelope;

internal sealed class BindingHomes : IBindingHomes
{
    private readonly ConcurrentDictionary<Guid, HomeKey> homes = new();
    private readonly ConcurrentDictionary<HomeKey, CancellationTokenSource> losses = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> refusals = new();
    private readonly Dictionary<Guid, Lent> lent = [];
    private readonly object lentGate = new();

    public int TrackedHomes => losses.Count;

    public void Remember(Guid bindingId, string homeReplicaId, string? incarnation = null)
    {
        var key = new HomeKey(homeReplicaId, incarnation);
        homes[bindingId] = key;
        refusals.TryAdd(bindingId, new CancellationTokenSource());
        Revive(key);
    }

    public IDisposable Lend(Guid bindingId, string homeReplicaId, string? incarnation)
    {
        var key = new HomeKey(homeReplicaId, incarnation);
        lock (lentGate)
        {
            if (lent.TryGetValue(bindingId, out var existing))
            {
                existing.Loans++;
                existing.Key = key;
            }
            else
            {
                lent[bindingId] = new Lent(key);
            }
        }

        Revive(key);
        return new Loan(this, bindingId);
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

    public (string ReplicaId, string? Incarnation)? HomeKeyOf(Guid bindingId) =>
        KeyOf(bindingId) is { } key ? (key.ReplicaId, key.Incarnation) : null;

    public Task<BindingHome?> HomeAsync(Guid bindingId, CancellationToken cancellationToken) =>
        Task.FromResult(KeyOf(bindingId) is { } key ? new BindingHome(key.ReplicaId, key.Incarnation) : null);

    public string? HomeOf(Guid bindingId) => KeyOf(bindingId)?.ReplicaId;

    public CancellationToken LostOf(string home, string? incarnation = null) =>
        losses.GetOrAdd(new HomeKey(home, incarnation), _ => new CancellationTokenSource()).Token;

    public CancellationToken LostOfBinding(Guid bindingId) =>
        KeyOf(bindingId) is { } key ? LostOf(key.ReplicaId, key.Incarnation) : CancellationToken.None;

    public void Settle(LiveReplicas read)
    {
        var live = read.Replicas.ToDictionary(replica => replica.ReplicaId, replica => replica.Incarnation, StringComparer.Ordinal);
        var used = homes.Values.Concat(LentKeys()).ToHashSet();
        foreach (var key in used)
        {
            losses.GetOrAdd(key, _ => new CancellationTokenSource());
        }

        foreach (var (key, source) in losses)
        {
            var isLive = live.TryGetValue(key.ReplicaId, out var incarnation) && (key.Incarnation is null || key.Incarnation == incarnation);
            switch (isLive, source.IsCancellationRequested)
            {
                case (false, false) when read.Complete:
                    source.Cancel();
                    break;
                case (false, true) when read.Complete && !used.Contains(key):
                    losses.TryRemove(new KeyValuePair<HomeKey, CancellationTokenSource>(key, source));
                    break;
                case (true, true):
                    losses.TryUpdate(key, new CancellationTokenSource(), source);
                    break;
            }
        }
    }

    private HomeKey? KeyOf(Guid bindingId)
    {
        if (homes.TryGetValue(bindingId, out var key))
        {
            return key;
        }

        lock (lentGate)
        {
            return lent.TryGetValue(bindingId, out var loaned) ? loaned.Key : null;
        }
    }

    private HomeKey[] LentKeys()
    {
        lock (lentGate)
        {
            return [.. lent.Values.Select(loaned => loaned.Key)];
        }
    }

    private void Revive(HomeKey key)
    {
        if (losses.TryGetValue(key, out var source) && source.IsCancellationRequested)
        {
            losses.TryUpdate(key, new CancellationTokenSource(), source);
        }
    }

    private void Return(Guid bindingId)
    {
        lock (lentGate)
        {
            if (lent.TryGetValue(bindingId, out var loaned) && --loaned.Loans == 0)
            {
                lent.Remove(bindingId);
            }
        }
    }

    private sealed class Loan(BindingHomes owner, Guid bindingId) : IDisposable
    {
        private int returned;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref returned, 1) == 0)
            {
                owner.Return(bindingId);
            }
        }
    }

    private sealed class Lent(HomeKey key)
    {
        public HomeKey Key { get; set; } = key;

        public int Loans { get; set; } = 1;
    }

    private sealed record HomeKey(string ReplicaId, string? Incarnation);
}
