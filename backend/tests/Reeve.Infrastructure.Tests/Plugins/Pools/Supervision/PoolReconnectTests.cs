using System.Collections.Frozen;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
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
    private readonly Supervisors supervisors;

    public PoolReconnectTests()
    {
        var bindings = new PooledBindings();
        var factory = PooledFactories.FactoriesOver(bindings, TimeProvider.System)
            .Create(Type, "1.0.0", "/plugins/Plugin.dll", PooledFactories.MinimalDeclaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        var callers = new GrainPoolCallers(Substitute.For<IPoolClients>(), bindings, TimeProvider.System);
        proxies = new PooledProxies(registry, () => callers, Substitute.For<IClusterGenerations>(), TimeProvider.System);
        supervisors = new Supervisors(Running());
        var generation = Substitute.For<IGeneration>();
        generation.Head.Returns(5);
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Returns(new PluginInstanceState(new Dictionary<Guid, PluginInstanceRowState> { [instance] = new(Type, true, 1) }.ToFrozenDictionary()));
        generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType).Returns(new PluginPoolAssignmentState(new Dictionary<string, string> { [Type] = PoolId }.ToFrozenDictionary()));
        generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType).Returns(new PluginTypeState(FrozenDictionary<string, PluginTypeEntry>.Empty));
        generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).Returns(new PluginGrantState(FrozenDictionary<string, PluginGrantTypeState>.Empty));
        var generations = Substitute.For<IClusterGenerations>();
        generations.Current.Returns(generation);
        var phase = Substitute.For<IReplicaPhase>();
        phase.Current.Returns(ReplicaPhase.Serving);
        var builds = Substitute.For<IPooledTypeBuilds>();
        builds.LoadOf(Arg.Any<string>(), Arg.Any<string?>()).Returns(new PooledTypeLoad.Loaded("1.0.0"));
        builds.BuildAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new PooledTypeBuild("sha", "digest", "Plugin.dll"));
        var registrations = Substitute.For<IPoolObserverRegistrations>();
        registrations.WhenRegisteredAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        reconciler = new PoolInstanceReconciler(
            roster, supervisors, registrations, builds, generations, proxies, Substitute.For<IPoolObservationSink>(), NoLosses(), new PoolEnsureSignal(), new PoolBackoffResets(), NoReaping(), Substitute.For<IPoolHomes>(), Substitute.For<IPoolOperations>(),
            phase, Substitute.For<ISafeModeState>(), new FakeTimeProvider(), NullLogger<PoolInstanceReconciler>.Instance);
    }

    private static IPoolBindingReaper NoReaping()
    {
        var reaper = Substitute.For<IPoolBindingReaper>();
        reaper.PassAsync(Arg.Any<IReadOnlySet<string>>(), Arg.Any<IReadOnlySet<string>>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReapedInstance>>([]));
        return reaper;
    }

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
        supervisors.Ensures.Should().Be(1, "nothing is sent to a pool this replica has no client for");

        roster.Connected_ = true;
        supervisors.Observed = Running(InstanceHealthStatus.Degraded, "slow", DateTimeOffset.UnixEpoch.AddSeconds(30));
        await reconciler.PassAsync(CancellationToken.None);

        proxies.IsRunning(instance).Should().BeTrue();
        proxies.HealthOf(instance).Should().Match<PluginHealthReport>(report => report.Status == PluginHealthStatus.Degraded && report.Message == "slow");
        supervisors.Ensures.Should().Be(2);
    }

    private PoolObserved Running(InstanceHealthStatus status = InstanceHealthStatus.Healthy, string? message = null, DateTimeOffset? checkedAt = null) =>
        new(5, "build", [new ObservedInstance(instance, 7, new InstanceState.Running(
            [],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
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

    private sealed class Supervisors(PoolObserved first) : IPoolSupervisors
    {
        public PoolObserved Observed { get; set; } = first;

        public int Ensures { get; private set; }

        public Task<PoolObserved> EnsureAsync(ConnectedPool pool, DesiredInstances desired, CancellationToken cancellationToken)
        {
            Ensures++;
            return Task.FromResult(Observed);
        }

        public Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken) => Task.FromResult(Observed);

        public Task<OperatorAnswer> OperateAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, long generation, CancellationToken cancellationToken) =>
            Task.FromResult<OperatorAnswer>(new OperatorAnswer.Accepted());
    }
}
