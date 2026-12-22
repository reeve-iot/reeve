using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using Reeve.Tests.Shared;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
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
    private readonly FakePluginConfigView generations = new();
    private readonly PooledProxies proxies;
    private readonly PluginRegistry registry;
    private readonly PooledPluginFactory stored;

    public PooledEndpointGrantTests()
    {
        var bindings = new PooledBindings();
        var declaration = new PluginDeclaration(
            PluginDeclarationSchema.Current,
            new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [Code], [], [], true),
            new PluginPartsDescriptor([], [], []));
        PooledPluginFactory Factory(PluginBuildRef build) => PooledFactories.FactoriesOver(bindings, TimeProvider.System).Create(Type, "1.0.0", build, declaration);
        stored = Factory(new PluginBuildRef.Artifact(Type, new string('a', 64), Installed, "1.0.0", "Plugin.dll", new string('b', 64)));
        registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = Factory(new PluginBuildRef.InDirectory("/plugins/Plugin.dll")) },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        var callers = new GrainPoolCallers(Substitute.For<IPoolClients>(), bindings, TimeProvider.System);
        proxies = new PooledProxies(registry, () => callers, generations, TimeProvider.System);
        proxies.Apply(Pool, new PoolObserved(1, "build", [new ObservedInstance(instance, 1, Running())], ObservationStamps.Fixed));
    }

    private static readonly Guid Installed = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    [Fact]
    public void A_development_build_with_no_grant_row_is_granted_what_it_requests()
    {
        Arrange(installedFrom: null);

        proxies.Find(instance)!.HttpEndpoints.Should().BeTrue();
    }

    [Fact]
    public void An_installed_type_serves_endpoints_with_the_grant_row_of_its_repository()
    {
        Arrange(Installed, (Installed, [Code]));

        proxies.Find(instance)!.HttpEndpoints.Should().BeTrue();
    }

    [Fact]
    public void An_installed_type_without_the_grant_serves_no_endpoint_whether_it_has_no_row_or_a_row_for_other_codes()
    {
        Arrange(Installed);
        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();

        Arrange(Installed, (Installed, ["devices.read"]));
        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();
    }

    [Fact]
    public void A_grant_row_of_another_repository_is_ignored()
    {
        Arrange(Installed, (Other, [Code]));

        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();
    }

    [Fact]
    public void An_uninstalled_type_whose_instance_still_runs_serves_no_endpoint()
    {
        registry.Register(stored, "1.0.0");
        Arrange(installedFrom: null);

        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();
    }

    [Fact]
    public void A_replica_before_its_first_generation_serves_no_endpoint()
    {
        generations.Unload();

        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();
    }

    [Fact]
    public void The_grant_is_read_at_each_lookup_so_that_a_revoked_grant_ends_the_endpoint_without_a_new_observation()
    {
        Arrange(Installed, (Installed, [Code]));
        proxies.Find(instance)!.HttpEndpoints.Should().BeTrue();

        Arrange(Installed);

        proxies.Find(instance)!.HttpEndpoints.Should().BeFalse();
    }

    private void Arrange(Guid? installedFrom, params (Guid Repository, string[] Codes)[] rows)
    {
        var entries = installedFrom is { } repository
            ? new Dictionary<string, PluginTypeEntry> { [PluginTypeState.Fold(Type)] = new(Type, repository, "1.0.0", null, SignatureStatus.Verified) }
            : [];
        var grants = rows.Length == 0
            ? FrozenDictionary<string, PluginGrantTypeState>.Empty
            : new Dictionary<string, PluginGrantTypeState>
            {
                [PluginGrantState.Fold(Type)] = new(rows.ToDictionary(
                    row => row.Repository,
                    row => new PluginGrantRow(row.Repository, [.. row.Codes], ImmutableArray<string>.Empty, ImmutableArray<string>.Empty)).ToFrozenDictionary()),
            }.ToFrozenDictionary();
        generations.Publish(
            types: new PluginTypeState(entries.ToFrozenDictionary()),
            grants: new PluginGrantState(grants));
    }

    private static InstanceState.Running Running() =>
        new(
            [InstanceContracts.HttpEndpoint],
            new InstanceBuild(Type, "sha", "digest", 1),
            JsonSerializer.SerializeToUtf8Bytes(new InstanceFacts(null, null, null, "1.0.0"), PoolPluginJson.Default.InstanceFacts),
            new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch),
            1);
}
