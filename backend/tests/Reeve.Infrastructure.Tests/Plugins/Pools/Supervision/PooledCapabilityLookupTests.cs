using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PooledCapabilityLookupTests
{
    private const string Pool = "pool-a";
    private const string Type = "fixture.plugin";
    private const string OtherType = "other.plugin";

    private readonly DiscoveringGrains grains = new();
    private readonly PooledProxies proxies;
    private readonly PluginRegistry registry;
    private readonly PluginInstanceManager manager;

    public PooledCapabilityLookupTests()
    {
        var bindings = new PooledBindings();
        var factories = PooledFactories.FactoriesOver(bindings, TimeProvider.System);
        registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
            {
                [Type] = factories.Create(Type, "1.0.0", new Reeve.Infrastructure.Plugins.Builds.PluginBuildRef.InDirectory("/plugins/Plugin.dll"), PooledFactories.MinimalDeclaration),
                [OtherType] = factories.Create(OtherType, "1.0.0", new Reeve.Infrastructure.Plugins.Builds.PluginBuildRef.InDirectory("/plugins/Other.dll"), PooledFactories.MinimalDeclaration),
            },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0", [OtherType] = "1.0.0" });
        var clients = Substitute.For<IPoolClients>();
        clients.For(Pool).Returns(new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>()));
        var callers = new GrainPoolCallers(clients, bindings, TimeProvider.System, _ => grains);
        proxies = new PooledProxies(registry, () => callers, new FakePluginConfigView(), TimeProvider.System);
        manager = TestPluginInstanceManagers.Build(remote: proxies, registry: registry);
    }

    [Fact]
    public async Task A_discovery_run_keeps_the_device_a_pooled_plugin_found()
    {
        var instance = Guid.NewGuid();
        Runs(Running(instance, Type, InstanceContracts.Discovery));
        await using var services = Services();
        var discovery = new DiscoveryService(
            services.GetRequiredService<IServiceScopeFactory>(), [], registry, manager, Options.Create(new DiscoveryOptions()),
            TestDomainMetrics.Create(), services.GetRequiredService<ISystemClock>(), NullLogger<DiscoveryService>.Instance);

        await discovery.RunScanAsync(actorUserId: null, CancellationToken.None);

        using var scope = services.CreateScope();
        var found = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DiscoveredCandidates.AsNoTracking().ToListAsync();
        found.Should().ContainSingle().Which.Identifier.Should().Be("lamp-1");
        grains.Asked.Should().Equal(new PoolCallRoute.Instance(instance));
    }

    [Fact]
    public void The_output_plugins_of_a_type_are_the_pooled_instances_of_that_type()
    {
        var own = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        Runs(Running(own, Type, InstanceContracts.Output), Running(foreign, OtherType, InstanceContracts.Output), Running(Guid.NewGuid(), Type));

        ((IOutputPluginsByType)manager).GetOutputPluginsOf(Type).Select(item => item.InstanceId).Should().Equal(own);
        manager.GetOutputPlugins().Select(item => item.InstanceId).Should().BeEquivalentTo([own, foreign]);
    }

    private void Runs(params ObservedInstance[] instances) =>
        proxies.Apply(Pool, new PoolObserved(1, "build", instances, ObservationStamps.Fixed));

    private static ObservedInstance Running(Guid instance, string type, params string[] contracts) => new(
        instance, 7,
        new InstanceState.Running(
            contracts,
            new InstanceBuild(type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts("fixture", null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch),
            7));

    private static ServiceProvider Services()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 7, 14, 12, 0, 0, TimeSpan.Zero));
        var database = "pooled-discovery-" + Guid.NewGuid().ToString("N");
        return new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database))
            .AddSingleton(clock)
            .AddSingleton(Substitute.For<IAuditWriter>())
            .AddSingleton<IObjectStorageProvider>(TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend()))
            .BuildServiceProvider();
    }

    private sealed class DiscoveringGrains : IPoolGrains
    {
        public List<PoolCallRoute> Asked { get; } = [];

        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => Task.CompletedTask;

        public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken)
        {
            Asked.Add(route);
            call.Target.Should().Be(DiscoveryTargets.Discover);
            var found = new Candidates([new CandidateWire("fixture", "lamp-1", null, new Dictionary<string, JsonElement>())]);
            return Task.FromResult<CallResult>(new CallResult.Ok(JsonSerializer.SerializeToUtf8Bytes(found, PoolPluginJson.Default.Candidates)));
        }
    }
}
