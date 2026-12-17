using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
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
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PooledEndpointGrantTests
{
    private const string Pool = "pool-a";
    private const string Type = "endpoint.plugin";
    private const string Code = "http.endpoints";

    private readonly Guid instance = Guid.NewGuid();
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly PooledProxies proxies;

    public PooledEndpointGrantTests()
    {
        var replicas = Substitute.For<IPoolReplicas>();
        var bindings = new PooledBindings();
        var declaration = new PluginDeclaration(
            PluginDeclarationSchema.Current,
            new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [Code], [], [], true),
            new PluginPartsDescriptor([], [], []));
        var factory = PooledFactories.FactoriesOver(replicas, new PoolCalls(() => replicas), bindings, TimeProvider.System).Create(Type, "1.0.0", "/plugins/Plugin.dll", declaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        var callers = new GrainPoolCallers(Substitute.For<IPoolClients>(), bindings, TimeProvider.System);
        proxies = new PooledProxies(registry, () => callers, generations, TimeProvider.System);
        proxies.Apply(Pool, new PoolObserved(1, "build", [new ObservedInstance(instance, 1, Running(), [])]));
    }

    [Fact]
    public void An_instance_exposing_the_endpoint_contract_serves_endpoints_only_with_the_grant_of_its_type()
    {
        Grant(Code);

        proxies.Find(instance)!.HttpEndpoints.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_instance_without_the_grant_serves_no_endpoint_whether_the_type_has_no_grant_at_all_or_one_for_other_codes(bool otherCodes)
    {
        Grant(otherCodes ? ["devices.read"] : []);

        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();
    }

    [Fact]
    public void A_replica_before_its_first_generation_serves_no_endpoint()
    {
        generations.Current.Returns((IGeneration?)null);

        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();
    }

    [Fact]
    public void The_grant_is_read_at_each_lookup_so_that_a_revoked_grant_ends_the_endpoint_without_a_new_observation()
    {
        Grant(Code);
        proxies.Find(instance)!.HttpEndpoints.Should().BeTrue();

        Grant();

        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();
    }

    private void Grant(params string[] codes)
    {
        var types = codes.Length == 0
            ? FrozenDictionary<string, PluginGrantTypeState>.Empty
            : new Dictionary<string, PluginGrantTypeState>
            {
                [PluginGrantState.Fold(Type)] = new(new Dictionary<Guid, PluginGrantRow>
                {
                    [Guid.NewGuid()] = new(Guid.NewGuid(), [.. codes], ImmutableArray<string>.Empty, ImmutableArray<string>.Empty),
                }.ToFrozenDictionary()),
            }.ToFrozenDictionary();
        var generation = Substitute.For<IGeneration>();
        generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).Returns(new PluginGrantState(types));
        generations.Current.Returns(generation);
    }

    private static InstanceState.Running Running() =>
        new(
            [InstanceContracts.HttpEndpoint],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch),
            1);
}
