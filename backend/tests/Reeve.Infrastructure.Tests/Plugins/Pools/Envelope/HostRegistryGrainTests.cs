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
    public async Task A_registered_replica_is_found_by_its_id_and_an_unknown_one_is_not()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", "10.0.0.1:1080", observer));

        (await grain.Home("replica-a")).Should().BeSameAs(observer);
        (await grain.Home("replica-b")).Should().BeNull();
    }

    [Fact]
    public async Task A_registration_expires_after_three_missed_rounds_and_a_new_one_renews_it()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", null, observer));

        clock.Advance(HostRegistryTimings.Expiry - TimeSpan.FromSeconds(1));
        (await grain.Home("replica-a")).Should().BeSameAs(observer);
        clock.Advance(TimeSpan.FromSeconds(2));
        (await grain.Home("replica-a")).Should().BeNull();
        (await grain.Any()).Should().BeNull();

        await grain.Register(new BackendRegistration("replica-a", null, observer));
        (await grain.Home("replica-a")).Should().BeSameAs(observer);
    }

    [Fact]
    public async Task Any_answers_the_live_replica_that_registered_last_and_never_an_expired_one()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var older = Substitute.For<IPoolHostObserver>();
        var newer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", null, older));
        clock.Advance(TimeSpan.FromSeconds(10));
        await grain.Register(new BackendRegistration("replica-b", null, newer));

        (await grain.Any()).Should().BeSameAs(newer);
        clock.Advance(HostRegistryTimings.Expiry - TimeSpan.FromSeconds(5));
        (await grain.Any()).Should().BeSameAs(newer);
        clock.Advance(TimeSpan.FromSeconds(6));
        (await grain.Any()).Should().BeNull();
    }

    [Fact]
    public async Task A_replica_that_registers_again_replaces_its_observer()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var before = Substitute.For<IPoolHostObserver>();
        var after = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", null, before));
        await grain.Register(new BackendRegistration("replica-a", null, after));

        (await grain.Home("replica-a")).Should().BeSameAs(after);
    }

    [Fact]
    public async Task The_replicas_are_the_ids_of_the_live_registrations_in_ordinal_order_and_an_expired_one_drops_out()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-b", null, observer));
        clock.Advance(HostRegistryTimings.Expiry - TimeSpan.FromSeconds(1));
        await grain.Register(new BackendRegistration("replica-c", null, observer));
        await grain.Register(new BackendRegistration("replica-a", null, observer));

        (await grain.Replicas()).Should().Equal("replica-a", "replica-b", "replica-c");
        clock.Advance(TimeSpan.FromSeconds(2));
        (await grain.Replicas()).Should().Equal("replica-a", "replica-c");
        clock.Advance(HostRegistryTimings.Expiry);
        (await grain.Replicas()).Should().BeEmpty();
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
        (await grain.Home("replica-a")).Should().BeNull();
        (await grain.Home("replica-b")).Should().BeSameAs(observer);
        (await grain.Replicas()).Should().Equal("replica-b");
    }

    [Fact]
    public async Task A_grain_that_has_just_been_activated_does_not_know_who_is_live_until_every_replica_had_a_round_to_register_again()
    {
        var grain = new HostRegistryGrain(clock, new LocalMigrants());
        var observer = Substitute.For<IPoolHostObserver>();
        await grain.Register(new BackendRegistration("replica-a", null, observer));

        (await grain.Replicas()).Should().BeNull();
        clock.Advance(HostRegistryGrain.Warmup - TimeSpan.FromSeconds(1));
        (await grain.Replicas()).Should().BeNull();
        await grain.Register(new BackendRegistration("replica-b", null, observer));
        clock.Advance(TimeSpan.FromSeconds(1));

        (await grain.Replicas()).Should().Equal("replica-a", "replica-b");
        (await grain.Home("replica-a")).Should().BeSameAs(observer);
    }
}
