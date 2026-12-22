using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class ObservationThroughProxyTests
{
    private const string Pool = "pool-a";
    private const string Type = "fixture.plugin";
    private const long Incarnation = 9;

    private readonly Guid instance = Guid.NewGuid();
    private readonly Recording grains = new();
    private readonly PluginInstanceManager manager;
    private readonly PluginDataFrameRouter router;

    public ObservationThroughProxyTests()
    {
        var bindings = new PooledBindings();
        var factory = PooledFactories.FactoriesOver(bindings, TimeProvider.System)
            .Create(Type, "1.0.0", new PluginBuildRef.InDirectory("/plugins/Plugin.dll"), PooledFactories.MinimalDeclaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        var clients = Substitute.For<IPoolClients>();
        clients.For(Pool).Returns(new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>()));
        var callers = new GrainPoolCallers(clients, bindings, TimeProvider.System, _ => grains);
        var proxies = new PooledProxies(registry, () => callers, Substitute.For<Reeve.Cluster.IClusterGenerations>(), TimeProvider.System);
        proxies.Apply(Pool, new PoolObserved(1, "build", [new ObservedInstance(instance, Incarnation, Running())], ObservationStamps.Fixed));
        manager = SupervisionManagers.Build(TestPluginRuntimeRecords.Create(), remote: proxies);
        router = new PluginDataFrameRouter(manager);
    }

    [Fact]
    public void The_router_resolves_the_observation_consumer_and_the_incarnation_of_a_pooled_instance_from_its_proxy()
    {
        router.ResolveObservationConsumer(instance).Should().NotBeNull();
        router.ResolvePluginIncarnation(instance).Should().Match<PluginIncarnation>(loaded => loaded.Number == Incarnation);
        router.GetPluginVersion(instance).Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_gap_notice_given_to_the_resolved_consumer_reaches_the_instance_grain_of_its_key()
    {
        var consumer = router.ResolveObservationConsumer(instance)!;

        await consumer.OnObservationGapAsync(new AdapterObservationGap(new WorkloadInstanceRef(Guid.NewGuid(), "wl-1"), ObservationGapReason.OwnerIncomplete), CancellationToken.None).AsTask();

        var (route, call) = grains.Calls.Should().ContainSingle().Which;
        route.Should().Be(new PoolCallRoute.Instance(instance));
        call.Target.Should().Be(AdapterTargets.Gap);
    }

    private static InstanceState.Running Running() =>
        new(
            [InstanceContracts.Observation],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(
                new InstanceFacts(null, null, null, ["frames"], 0, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch),
            Incarnation);

    private sealed class Recording : IPoolGrains
    {
        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => Task.CompletedTask;

        public List<(PoolCallRoute Route, PoolCall Call)> Calls { get; } = [];

        public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken)
        {
            Calls.Add((route, call));
            return Task.FromResult<CallResult>(new CallResult.Ok(Encoding.UTF8.GetBytes("{}")));
        }
    }
}
