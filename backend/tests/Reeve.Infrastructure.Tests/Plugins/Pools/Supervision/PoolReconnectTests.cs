using System.Text.Json;
using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolReconnectTests
{
    private const string PoolId = "pool-a";
    private const string Type = "fixture.plugin";

    private readonly Guid instance = Guid.NewGuid();
    private readonly PooledProxies proxies;
    private readonly PoolInstanceReconciler reconciler;
    private readonly Roster roster = new();
    private readonly IPoolApplies applies = Substitute.For<IPoolApplies>();
    private readonly FixedPluginConfig config = new();

    public PoolReconnectTests()
    {
        var bindings = new PooledBindings();
        var factory = PooledFactories.FactoriesOver(bindings, TimeProvider.System)
            .Create(Type, "1.0.0", new PluginBuildRef.InDirectory("/plugins/Plugin.dll"), PooledFactories.MinimalDeclaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        var callers = new GrainPoolCallers(Substitute.For<IPoolClients>(), bindings, TimeProvider.System);
        proxies = new PooledProxies(registry, () => callers, config, TimeProvider.System);
        Answers(Running());
        var phase = Substitute.For<IReplicaPhase>();
        phase.Current.Returns(ReplicaPhase.Serving);
        var registrations = Substitute.For<IPoolObserverRegistrations>();
        registrations.WhenRegisteredAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var clock = new FakeTimeProvider();
        var observers = new PoolHostObservers(() => [], "replica-a", clock, NullLoggerFactory.Instance);
        reconciler = new PoolInstanceReconciler(
            roster, Substitute.For<IPoolSupervisors>(), applies, registrations, config, proxies, Substitute.For<IPoolObservationSink>(), NoLosses(), new PoolEnsureSignal(),
            new PoolViewerCutoff(() => bindings, () => observers, clock), phase, clock, NullLogger<PoolInstanceReconciler>.Instance);
    }

    private void Answers(PoolObserved observed) =>
        applies.ApplyAsync(PoolId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            proxies.Apply(PoolId, observed);
            return new PoolApplied.Observed(observed, [], [], []);
        });

    private static IPoolLossAlerts NoLosses()
    {
        var alerts = Substitute.For<IPoolLossAlerts>();
        alerts.OpenAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));
        return alerts;
    }

    [Fact]
    public async Task A_pool_that_disconnects_leaves_proxies_that_read_unknown_and_do_not_run_and_the_next_pass_after_it_returns_makes_them_run_with_their_health()
    {
        await reconciler.PassAsync(CancellationToken.None);
        proxies.IsRunning(instance).Should().BeTrue();

        roster.Connected_ = false;
        await reconciler.PassAsync(CancellationToken.None);

        proxies.IsRunning(instance).Should().BeFalse();
        proxies.HealthOf(instance).Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Unknown && report.Message == PooledProxies.PoolUnreachable);
        await applies.Received(1).ApplyAsync(PoolId, Arg.Any<CancellationToken>());

        roster.Connected_ = true;
        Answers(Running(InstanceHealthStatus.Degraded, "slow", DateTimeOffset.UnixEpoch.AddSeconds(30)));
        await reconciler.PassAsync(CancellationToken.None);

        proxies.IsRunning(instance).Should().BeTrue();
        proxies.HealthOf(instance).Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Degraded && report.Message == "slow");
        await applies.Received(2).ApplyAsync(PoolId, Arg.Any<CancellationToken>());
    }

    private PoolObserved Running(InstanceHealthStatus status = InstanceHealthStatus.Healthy, string? message = null, DateTimeOffset? checkedAt = null) =>
        new("build", [new ObservedInstance(instance, 7, new InstanceState.Running(
            [],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(status, message, checkedAt ?? DateTimeOffset.UnixEpoch),
            7))], ObservationStamps.Fixed);

    private sealed class Roster : IPoolClientRoster
    {
        public DateTimeOffset? SinceOf(string poolId) => null;

        private readonly ConnectedPool pool = new(PoolId, Substitute.For<IClusterClient>());

        public bool Connected_ { get; set; } = true;

        public IReadOnlyList<ConnectedPool> Connected() => Connected_ ? [pool] : [];

        public IReadOnlySet<string> Known() => new HashSet<string> { PoolId };

        public Task NextConnectionAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }
}
