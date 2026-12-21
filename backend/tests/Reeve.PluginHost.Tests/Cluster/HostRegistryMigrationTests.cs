using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Orleans;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class HostRegistryMigrationTests
{
    private const string PoolId = "registry-move";

    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Every_registry_answers_from_its_carried_table_on_the_remaining_silo_when_its_silo_stops_gracefully()
    {
        await using var silos = await InstanceMoveSilos.StartAsync();
        var client = await silos.Staying.ClientAsync();
        var observer = client.CreateObjectReference<IPoolHostObserver>(new UnreachedObserver());
        var pools = Enumerable.Range(0, 16).Select(index => $"{PoolId}-{index}").ToList();
        foreach (var pool in pools)
        {
            var leaving = silos.Leaving.Grains.GetGrain<IHostRegistryGrain>(pool);
            await Guarded.For(InstanceMoveSilos.PlacedAsync(silos.Leaving, () => leaving.Replicas()), "the activation of the registry on the leaving silo");
            await Guarded.For(leaving.Register(new BackendRegistration("replica-a", "10.0.0.1:1080", observer, "incarnation-1")), "the registration");
        }

        await Guarded.For(silos.Leaving.StopGracefullyAsync(), "the graceful stop of the leaving silo");

        foreach (var pool in pools)
        {
            var registry = silos.Staying.Grains.GetGrain<IHostRegistryGrain>(pool);
            (await Guarded.For(registry.Home("replica-a"), "the home lookup")).Should().Be(observer);
            (await Guarded.For(registry.Any(), "the any lookup")).Should().Be(observer);
            (await Guarded.For(registry.Replicas(), "the replicas")).Should().Equal("replica-a");
            (await Guarded.For(registry.Incarnations(), "the incarnations")).Should().BeEquivalentTo(new Dictionary<string, string> { ["replica-a"] = "incarnation-1" });
        }
    }

    [Fact]
    public async Task A_registry_that_arrives_with_its_table_is_warm_and_one_that_arrives_empty_still_waits_out_its_warmup()
    {
        var carried = new HostRegistryGrain(clock, new LocalMigrants());
        await carried.Register(new BackendRegistration("replica-a", null, new UnreachedObserver(), "incarnation-1"));
        var emptied = new HostRegistryGrain(clock, new LocalMigrants());
        var written = new HeldDehydrationContext();
        carried.OnDehydrate(written);
        var emptyWritten = new HeldDehydrationContext();
        emptied.OnDehydrate(emptyWritten);
        clock.Advance(TimeSpan.FromSeconds(1));
        var arrivedWithTable = new HostRegistryGrain(clock, new LocalMigrants());
        var arrivedEmpty = new HostRegistryGrain(clock, new LocalMigrants());

        arrivedWithTable.OnRehydrate(HeldRehydrationContext.Of(written));
        arrivedEmpty.OnRehydrate(HeldRehydrationContext.Of(emptyWritten));

        (await arrivedWithTable.Replicas()).Should().Equal("replica-a");
        (await arrivedEmpty.Replicas()).Should().BeNull();
        clock.Advance(HostRegistryGrain.Warmup);
        (await arrivedEmpty.Replicas()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_carried_registration_expires_when_it_would_have_expired_on_the_silo_that_took_it_whatever_the_clock_of_the_new_silo_says()
    {
        var before = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = new UnreachedObserver();
        await before.Register(new BackendRegistration("replica-a", null, observer, "incarnation-1"));
        clock.Advance(HostRegistryTimings.Expiry - TimeSpan.FromSeconds(10));
        var written = new HeldDehydrationContext();
        before.OnDehydrate(written);
        var skewed = new FakeTimeProvider(clock.GetUtcNow() + TimeSpan.FromHours(2));
        var after = new HostRegistryGrain(skewed, new LocalMigrants());
        after.OnRehydrate(HeldRehydrationContext.Of(written));

        (await after.Home("replica-a")).Should().BeSameAs(observer);
        skewed.Advance(TimeSpan.FromSeconds(11));

        (await after.Home("replica-a")).Should().BeNull();
        (await after.Any()).Should().BeNull();
    }

    [Fact]
    public async Task A_table_whose_registrations_all_expire_on_arrival_leaves_the_registry_cold()
    {
        var written = new HeldDehydrationContext();
        written.TryAddValue(
            HostRegistryGrain.CarryKey,
            new HostRegistryGrain.CarriedTable([new HostRegistryGrain.CarriedEntry(new BackendRegistration("replica-a", null, new UnreachedObserver(), "incarnation-1"), HostRegistryTimings.Expiry + TimeSpan.FromSeconds(1))]));
        var after = new HostRegistryGrain(clock, new LocalMigrants());

        after.OnRehydrate(HeldRehydrationContext.Of(written));

        (await after.Home("replica-a")).Should().BeNull();
        (await after.Replicas()).Should().BeNull();
    }

    [Fact]
    public async Task A_registration_that_had_expired_before_the_move_is_not_carried()
    {
        var before = new HostRegistryGrain(clock, new LocalMigrants());
        await before.Register(new BackendRegistration("replica-a", null, new UnreachedObserver(), "incarnation-1"));
        clock.Advance(HostRegistryTimings.Expiry + TimeSpan.FromSeconds(1));
        var written = new HeldDehydrationContext();
        before.OnDehydrate(written);
        var after = new HostRegistryGrain(clock, new LocalMigrants());

        after.OnRehydrate(HeldRehydrationContext.Of(written));

        (await after.Home("replica-a")).Should().BeNull();
    }

    private sealed class UnreachedObserver : IPoolHostObserver
    {
        public Task<CallResult> HostCall(HostCall call, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The registry never calls its observers.");
    }
}
