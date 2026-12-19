using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PooledProxiesTests
{
    private const string Pool = "pool-a";
    private const string Type = "fixture.plugin";

    private readonly Guid instance = Guid.NewGuid();
    private readonly PooledProxies proxies;

    public PooledProxiesTests()
    {
        var replicas = Substitute.For<IPoolReplicas>();
        var calls = new PoolCalls(() => replicas);
        var bindings = new PooledBindings();
        var factory = PooledFactories.FactoriesOver(replicas, calls, bindings, TimeProvider.System).Create(Type, "1.0.0", "/plugins/Plugin.dll", PooledFactories.MinimalDeclaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        var callers = new GrainPoolCallers(Substitute.For<IPoolClients>(), bindings, TimeProvider.System);
        proxies = new PooledProxies(registry, () => callers, Substitute.For<Reeve.Cluster.IClusterGenerations>(), TimeProvider.System);
    }

    [Fact]
    public void A_running_instance_of_the_pool_gets_a_proxy_every_replica_can_find_with_the_health_the_supervisor_observed()
    {
        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Degraded, "slow")));

        var found = proxies.Find(instance).Should().NotBeNull().And.Subject.As<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemotePlugin>();
        found.PoolId.Should().Be(Pool);
        found.PluginTypeId.Should().Be(Type);
        found.Plugin.GetHealth().Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Degraded && report.Message == "slow");
        proxies.IsRunning(instance).Should().BeTrue();
    }

    [Fact]
    public void The_same_incarnation_keeps_the_proxy_and_only_refreshes_its_health()
    {
        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Healthy, null)));
        var before = proxies.Find(instance)!.Plugin;

        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Unhealthy, "late", DateTimeOffset.UnixEpoch.AddSeconds(30))));

        proxies.Find(instance)!.Plugin.Should().BeSameAs(before);
        before.GetHealth().Status.Should().Be(PluginHealthStatus.Unhealthy);
    }

    [Theory]
    [InlineData(8L)]
    [InlineData(3L)]
    public void Any_other_incarnation_than_the_held_one_replaces_the_proxy_whether_it_is_higher_or_lower(long incarnation)
    {
        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Healthy, null)));
        var before = proxies.Find(instance)!.Plugin;

        proxies.Apply(Pool, Observed(Running(incarnation, InstanceHealthStatus.Healthy, null)));

        proxies.Find(instance)!.Plugin.Should().NotBeSameAs(before);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("stopped")]
    [InlineData("absent")]
    public void An_instance_that_is_no_longer_running_in_the_pool_loses_its_proxy(string state)
    {
        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Healthy, null)));

        proxies.Apply(Pool, state switch
        {
            "failed" => Observed(new ObservedInstance(instance, 0, new InstanceState.Failed(new Fault("x", "broke", new Dictionary<string, string>())))),
            "stopped" => Observed(new ObservedInstance(instance, 0, new InstanceState.Stopped())),
            _ => Observed(),
        });

        proxies.Find(instance).Should().BeNull();
        proxies.IsRunning(instance).Should().BeFalse();
    }

    [Fact]
    public void A_pool_the_replica_no_longer_knows_takes_its_proxies_with_it_and_another_pool_keeps_its_own()
    {
        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Healthy, null)));
        var other = Guid.NewGuid();
        proxies.Apply("pool-b", Observed(RunningOf(other, 1, InstanceHealthStatus.Healthy, null)));

        proxies.Retain(new HashSet<string> { "pool-b" });

        proxies.Find(instance).Should().BeNull();
        proxies.Find(other).Should().NotBeNull();
    }

    [Fact]
    public void The_proxies_of_a_pool_this_replica_cannot_reach_do_not_count_as_running_and_read_unknown_with_the_reason()
    {
        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Healthy, null)));

        proxies.Reach(new HashSet<string>());

        proxies.IsRunning(instance).Should().BeFalse();
        proxies.Running().Should().BeEmpty();
        proxies.HealthOf(instance).Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Unknown && report.Message == PooledProxies.PoolUnreachable);
        proxies.Find(instance)!.Plugin.GetHealth().Message.Should().Be(PooledProxies.PoolUnreachable);

        proxies.Reach(new HashSet<string> { Pool });

        proxies.IsRunning(instance).Should().BeTrue();
        proxies.HealthOf(instance)!.Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Theory]
    [InlineData("starting", "starting")]
    [InlineData("stopping", "stopping")]
    public void An_instance_the_pool_lists_starting_or_stopping_reads_unknown_with_the_state_and_is_no_proxy(string state, string text)
    {
        InstanceState observed = state == "starting" ? new InstanceState.Starting() : new InstanceState.Stopping();

        proxies.Apply(Pool, Observed(new ObservedInstance(instance, 0, observed)));

        proxies.IsRunning(instance).Should().BeFalse();
        proxies.HealthOf(instance).Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Unknown && report.Message!.Contains(text));
    }

    [Fact]
    public async Task A_wait_for_a_start_ends_running_when_the_observation_lists_the_instance_running()
    {
        var waiting = proxies.WhenStartedAsync(instance, 1, CancellationToken.None);
        waiting.IsCompleted.Should().BeFalse();

        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Healthy, null)));

        (await waiting).Should().BeOfType<PooledStart.Running>();
        (await proxies.WhenStartedAsync(instance, 1, CancellationToken.None)).Should().BeOfType<PooledStart.Running>();
    }

    [Fact]
    public async Task A_wait_for_a_start_ends_at_once_with_the_failure_an_observation_at_or_after_its_generation_lists()
    {
        var fault = new Fault(InstanceFaults.TypeNotFound, "type_not_found: no such type", new Dictionary<string, string>());
        var waiting = proxies.WhenStartedAsync(instance, 3, CancellationToken.None);

        proxies.Apply(Pool, new PoolObserved(2, "build", [new ObservedInstance(instance, 0, new InstanceState.Failed(fault))], ObservationStamps.Fixed));
        var beforeItsGeneration = waiting.IsCompleted;
        proxies.Apply(Pool, new PoolObserved(3, "build", [new ObservedInstance(instance, 0, new InstanceState.Failed(fault))], ObservationStamps.Fixed));

        beforeItsGeneration.Should().BeFalse();
        (await waiting).Should().Be(new PooledStart.Failed(fault));
        (await proxies.WhenStartedAsync(instance, 3, CancellationToken.None)).Should().Be(new PooledStart.Failed(fault));
        proxies.WhenStartedAsync(instance, 4, CancellationToken.None).IsCompleted.Should().BeFalse();
    }

    [Fact]
    public void A_pool_is_settling_while_it_lists_an_instance_starting_or_stopping_and_not_once_the_instance_runs_whatever_its_health()
    {
        var connected = ConnectedPools.Of(Pool);
        proxies.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Starting())));
        proxies.Settling(connected).Select(pool => pool.PoolId).Should().Equal(Pool);

        proxies.Apply(Pool, Observed(Running(7, InstanceHealthStatus.Degraded, "connecting")));
        proxies.Settling(connected).Should().BeEmpty();

        proxies.Apply(Pool, Observed(new ObservedInstance(instance, 7, new InstanceState.Stopping())));
        proxies.Settling(connected).Select(pool => pool.PoolId).Should().Equal(Pool);

        proxies.Apply(Pool, Observed());
        proxies.Settling(connected).Should().BeEmpty();
    }

    [Fact]
    public void A_pool_this_replica_is_not_connected_to_is_not_settling_though_its_last_observation_lists_an_instance_starting()
    {
        proxies.Apply(Pool, Observed(new ObservedInstance(instance, 0, new InstanceState.Starting())));

        proxies.Settling(ConnectedPools.Of("pool-b")).Should().BeEmpty();
        proxies.Settling(ConnectedPools.Of()).Should().BeEmpty();
        proxies.Settling(ConnectedPools.Of("pool-b", Pool)).Select(pool => pool.PoolId).Should().Equal(Pool);
    }

    [Fact]
    public void An_observation_older_than_the_last_applied_of_its_pool_changes_nothing_and_a_later_epoch_starts_a_new_sequence()
    {
        proxies.Apply(Pool, new PoolObserved(1, "build", [new ObservedInstance(instance, 0, new InstanceState.Stopped())], ObservationStamps.At(5)));

        proxies.Apply(Pool, new PoolObserved(1, "build", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.At(4)));
        proxies.Settling(ConnectedPools.Of(Pool)).Should().BeEmpty();

        proxies.Apply(Pool, new PoolObserved(1, "build", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.InEpoch(2, 1)));
        proxies.Settling(ConnectedPools.Of(Pool)).Select(pool => pool.PoolId).Should().Equal(Pool);
    }

    [Fact]
    public void A_type_this_replica_has_no_pooled_factory_for_gets_no_proxy()
    {
        proxies.Apply(Pool, Observed(new ObservedInstance(instance, 7, RunningState("unknown.plugin", 7, InstanceHealthStatus.Healthy, null))));

        proxies.Find(instance).Should().BeNull();
    }

    [Fact]
    public void A_running_instance_that_subscribed_to_a_feed_is_a_feed_target_with_the_scope_it_published()
    {
        var all = Guid.NewGuid();
        var none = Guid.NewGuid();
        proxies.Apply(Pool, Observed(
            Subscribed(instance, new DeviceFeeds(true, false, false, ["Lock", "Climate"])),
            Subscribed(all, new DeviceFeeds(false, true, true, [])),
            Subscribed(none, new DeviceFeeds(true, true, false, []))));

        var targets = proxies.FeedTargets;

        targets.Select(target => target.InstanceId).Should().BeEquivalentTo([instance, all, none]);
        targets.Should().OnlyContain(target => target.PoolId == Pool);
        var named = targets.Single(target => target.InstanceId == instance);
        named.Feeds.Should().BeEquivalentTo(new DeviceFeeds(true, false, false, ["Lock", "Climate"]));
        named.Scope.Admits("lock").Should().BeTrue();
        named.Scope.Admits("light").Should().BeFalse();
        targets.Single(target => target.InstanceId == all).Scope.IsAllTypes.Should().BeTrue();
        var denied = targets.Single(target => target.InstanceId == none).Scope;
        denied.IsAllTypes.Should().BeFalse();
        denied.Admits("lock").Should().BeFalse();
    }

    [Fact]
    public void An_instance_without_feeds_one_that_is_not_running_and_one_a_later_observation_drops_are_no_feed_targets()
    {
        var starting = Guid.NewGuid();
        var silent = Guid.NewGuid();
        proxies.Apply(Pool, Observed(
            Subscribed(instance, new DeviceFeeds(true, false, true, [])),
            new ObservedInstance(starting, 0, new InstanceState.Starting()),
            Subscribed(silent, null)));
        proxies.FeedTargets.Select(target => target.InstanceId).Should().Equal(instance);

        proxies.Apply(Pool, new PoolObserved(2, "build", [new ObservedInstance(instance, 0, new InstanceState.Stopped())], ObservationStamps.At(2)));

        proxies.FeedTargets.Should().BeEmpty();
    }

    [Fact]
    public void A_feed_target_follows_the_feeds_of_the_latest_observation_and_an_older_observation_changes_nothing()
    {
        proxies.Apply(Pool, new PoolObserved(1, "build", [Subscribed(instance, new DeviceFeeds(true, false, true, []))], ObservationStamps.At(5)));

        proxies.Apply(Pool, new PoolObserved(1, "build", [Subscribed(instance, null)], ObservationStamps.At(4)));
        var older = proxies.FeedTargets.Count;
        proxies.Apply(Pool, new PoolObserved(1, "build", [Subscribed(instance, new DeviceFeeds(false, true, true, []))], ObservationStamps.At(6)));

        older.Should().Be(1);
        proxies.FeedTargets.Single().Feeds.Should().BeEquivalentTo(new DeviceFeeds(false, true, true, []));
    }

    [Fact]
    public void The_feed_targets_of_a_pool_the_replica_no_longer_knows_go_with_it_and_another_pool_keeps_its_own()
    {
        var other = Guid.NewGuid();
        proxies.Apply(Pool, Observed(Subscribed(instance, new DeviceFeeds(true, false, true, []))));
        proxies.Apply("pool-b", Observed(Subscribed(other, new DeviceFeeds(true, false, true, []))));

        proxies.Retain(new HashSet<string> { "pool-b" });

        proxies.FeedTargets.Select(target => target.InstanceId).Should().Equal(other);
    }

    private static ObservedInstance Subscribed(Guid id, DeviceFeeds? feeds) =>
        new(id, 1, RunningState(Type, 1, InstanceHealthStatus.Healthy, null) with { Feeds = feeds });

    private PoolObserved Observed(params ObservedInstance[] instances) => new(1, "build", instances, ObservationStamps.Fixed);

    private ObservedInstance Running(long incarnation, InstanceHealthStatus status, string? message, DateTimeOffset? checkedAt = null) =>
        new(instance, incarnation, RunningState(Type, incarnation, status, message, checkedAt));

    private static ObservedInstance RunningOf(Guid id, long incarnation, InstanceHealthStatus status, string? message) =>
        new(id, incarnation, RunningState(Type, incarnation, status, message));

    private static InstanceState.Running RunningState(string type, long incarnation, InstanceHealthStatus status, string? message, DateTimeOffset? checkedAt = null) =>
        new(
            [],
            new InstanceBuild(type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(status, message, checkedAt ?? DateTimeOffset.UnixEpoch),
            incarnation);
}
