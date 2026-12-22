using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class HostRegistryGrainTests
{
    private readonly FakeTimeProvider clock = new();

    [Fact]
    public async Task A_registered_replica_is_live_with_its_observer()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", "10.0.0.1:1080", observer));

        (await grain.Live()).Replicas.Should().ContainSingle().Which.Observer.Should().BeSameAs(observer);
    }

    [Fact]
    public async Task A_registration_expires_after_three_missed_rounds_and_a_new_one_renews_it()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", null, observer));

        clock.Advance(HostRegistryTimings.Expiry - TimeSpan.FromSeconds(1));
        (await grain.Live()).Replicas.Should().ContainSingle().Which.Observer.Should().BeSameAs(observer);
        clock.Advance(TimeSpan.FromSeconds(2));
        (await grain.Live()).Replicas.Should().BeEmpty();

        await grain.Register(new BackendRegistration("replica-a", null, observer));
        (await grain.Live()).Replicas.Should().ContainSingle().Which.Observer.Should().BeSameAs(observer);
    }

    [Fact]
    public async Task A_replica_that_registers_again_replaces_its_observer()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var before = Substitute.For<IPoolHostObserver>();
        var after = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", null, before));
        await grain.Register(new BackendRegistration("replica-a", null, after));

        (await grain.Live()).Replicas.Should().ContainSingle().Which.Observer.Should().BeSameAs(after);
    }

    [Fact]
    public async Task The_live_list_names_each_replica_with_its_proxy_address_drops_an_expired_one_and_says_when_it_is_complete()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-b", "10.0.0.2:1080", observer, "second"));
        (await grain.Live()).Complete.Should().BeFalse();
        clock.Advance(HostRegistryTimings.Expiry - TimeSpan.FromSeconds(1));
        await grain.Register(new BackendRegistration("replica-a", null, observer, "first"));

        var both = await grain.Live();
        both.Complete.Should().BeTrue();
        both.Replicas.Should().Equal(new LiveReplica("replica-a", "first", null, observer), new LiveReplica("replica-b", "second", "10.0.0.2:1080", observer));

        clock.Advance(TimeSpan.FromSeconds(2));
        (await grain.Live()).Replicas.Should().Equal(new LiveReplica("replica-a", "first", null, observer));
    }

    [Fact]
    public async Task An_unregistered_replica_is_gone_at_once_and_unregistering_an_unknown_one_changes_nothing()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", null, observer));
        await grain.Register(new BackendRegistration("replica-b", null, observer));

        await grain.Unregister("replica-a");
        await grain.Unregister("replica-z");

        clock.Advance(HostRegistryGrain.Warmup);
        (await grain.Live()).Replicas.Select(live => live.ReplicaId).Should().Equal("replica-b");
    }

    [Fact]
    public async Task A_grain_that_has_just_been_activated_does_not_know_who_is_live_until_every_replica_had_a_round_to_register_again()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", null, observer));

        (await grain.Live()).Complete.Should().BeFalse();
        clock.Advance(HostRegistryGrain.Warmup - TimeSpan.FromSeconds(1));
        (await grain.Live()).Complete.Should().BeFalse();
        await grain.Register(new BackendRegistration("replica-b", null, observer));
        clock.Advance(TimeSpan.FromSeconds(1));

        var live = await grain.Live();
        live.Complete.Should().BeTrue();
        live.Replicas.Select(replica => replica.ReplicaId).Should().Equal("replica-a", "replica-b");
    }
}
