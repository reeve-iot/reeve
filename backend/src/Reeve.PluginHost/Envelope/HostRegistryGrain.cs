using Orleans;
using Orleans.Concurrency;
using Orleans.Runtime;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

internal sealed class HostRegistryGrain(TimeProvider clock, LocalMigrants migrants) : Grain, IHostRegistryGrain, IGrainMigrationParticipant
{
    internal const string CarryKey = "reeve.pool.registry.table.v1";

    public static readonly TimeSpan Warmup = HostRegistryTimings.RegisterInterval + TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, Entry> entries = [];
    private DateTimeOffset activatedAt = clock.GetUtcNow();

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        migrants.Add(((IGrainBase)this).GrainContext);
        return Task.CompletedTask;
    }

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        migrants.Remove(this.GetGrainId());
        return Task.CompletedTask;
    }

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

    public Task<LiveReplicas> Live() =>
        Task.FromResult(new LiveReplicas(
            !WarmingUp,
            [
                .. entries.Values.Where(Live).Select(entry => entry.Registration).OrderBy(registration => registration.ReplicaId, StringComparer.Ordinal)
                    .Select(registration => new LiveReplica(registration.ReplicaId, registration.Incarnation, registration.EgressProxyAddress, registration.Observer)),
            ]));

    public Task<IReadOnlyList<string>?> Replicas() =>
        Task.FromResult<IReadOnlyList<string>?>(WarmingUp
            ? null
            : [.. entries.Where(pair => Live(pair.Value)).Select(pair => pair.Key).Order(StringComparer.Ordinal)]);

    public Task<IReadOnlyDictionary<string, string>?> Incarnations() =>
        Task.FromResult<IReadOnlyDictionary<string, string>?>(WarmingUp
            ? null
            : entries.Where(pair => Live(pair.Value)).ToDictionary(pair => pair.Key, pair => pair.Value.Registration.Incarnation, StringComparer.Ordinal));

    public Task<IPoolHostObserver?> Home(string replicaId) =>
        Task.FromResult(entries.TryGetValue(replicaId, out var entry) && Live(entry) ? entry.Registration.Observer : null);

    public Task<IPoolHostObserver?> Any() =>
        Task.FromResult(entries.Values.Where(Live).OrderByDescending(entry => entry.RegisteredAt).FirstOrDefault()?.Registration.Observer);

    public void OnDehydrate(IDehydrationContext context)
    {
        var now = clock.GetUtcNow();
        var live = entries.Where(pair => Live(pair.Value)).Select(pair => new CarriedEntry(pair.Value.Registration, now - pair.Value.RegisteredAt)).ToList();
        if (live.Count > 0)
        {
            context.TryAddValue(CarryKey, new CarriedTable(live));
        }
    }

    public void OnRehydrate(IRehydrationContext context)
    {
        if (!context.TryGetValue<CarriedTable>(CarryKey, out var table) || table is null)
        {
            return;
        }

        var now = clock.GetUtcNow();
        foreach (var carried in table.Entries.Where(carried => carried.Age < HostRegistryTimings.Expiry))
        {
            entries[carried.Registration.ReplicaId] = new Entry(carried.Registration, now - carried.Age);
        }

        if (entries.Count > 0)
        {
            activatedAt = now - Warmup;
        }
    }

    private bool WarmingUp => clock.GetUtcNow() - activatedAt < Warmup;

    private bool Live(Entry entry) => clock.GetUtcNow() - entry.RegisteredAt < HostRegistryTimings.Expiry;

    [GenerateSerializer, Immutable, Alias("reeve.pool.CarriedTable")]
    internal sealed record CarriedTable([property: Id(0)] List<CarriedEntry> Entries);

    [GenerateSerializer, Immutable, Alias("reeve.pool.CarriedEntry")]
    internal sealed record CarriedEntry([property: Id(0)] BackendRegistration Registration, [property: Id(1)] TimeSpan Age);

    private sealed record Entry(BackendRegistration Registration, DateTimeOffset RegisteredAt);
}
