using Orleans;
using Orleans.Concurrency;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

internal sealed class HostRegistryGrain(TimeProvider clock) : Grain, IHostRegistryGrain
{
    public static readonly TimeSpan Warmup = HostRegistryTimings.RegisterInterval + TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, Entry> entries = [];
    private readonly DateTimeOffset activatedAt = clock.GetUtcNow();

    public Task Register(BackendRegistration registration)
    {
        foreach (var expired in entries.Where(pair => !Live(pair.Value)).Select(pair => pair.Key).ToList())
        {
            entries.Remove(expired);
        }

        entries[registration.ReplicaId] = new Entry(registration, clock.GetUtcNow());
        return Task.CompletedTask;
    }

    public Task Unregister(string replicaId)
    {
        entries.Remove(replicaId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>?> Replicas() =>
        Task.FromResult<IReadOnlyList<string>?>(clock.GetUtcNow() - activatedAt < Warmup
            ? null
            : [.. entries.Where(pair => Live(pair.Value)).Select(pair => pair.Key).Order(StringComparer.Ordinal)]);

    public Task<IReadOnlyDictionary<string, string>?> Incarnations() =>
        Task.FromResult<IReadOnlyDictionary<string, string>?>(clock.GetUtcNow() - activatedAt < Warmup
            ? null
            : entries.Where(pair => Live(pair.Value)).ToDictionary(pair => pair.Key, pair => pair.Value.Registration.Incarnation, StringComparer.Ordinal));

    public Task<IPoolHostObserver?> Home(string replicaId) =>
        Task.FromResult(entries.TryGetValue(replicaId, out var entry) && Live(entry) ? entry.Registration.Observer : null);

    public Task<IPoolHostObserver?> Any() =>
        Task.FromResult(entries.Values.Where(Live).OrderByDescending(entry => entry.RegisteredAt).FirstOrDefault()?.Registration.Observer);

    private bool Live(Entry entry) => clock.GetUtcNow() - entry.RegisteredAt < HostRegistryTimings.Expiry;

    private sealed record Entry(BackendRegistration Registration, DateTimeOffset RegisteredAt);
}
