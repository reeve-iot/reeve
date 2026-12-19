using System.Collections.Frozen;
using System.Collections.Immutable;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PooledFeedScopesTests
{
    private const string Type = "feed.plugin";
    private const string Read = "devices.read";

    private static readonly Guid Installed = Guid.NewGuid();

    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly PooledFeedScopes scopes;

    public PooledFeedScopesTests()
    {
        var replicas = Substitute.For<IPoolReplicas>();
        var declaration = new PluginDeclaration(
            PluginDeclarationSchema.Current,
            new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [Read], [], [], true),
            new PluginPartsDescriptor([], [], []));
        var factory = PooledFactories.FactoriesOver(replicas, new PoolCalls(() => replicas), new PooledBindings(), TimeProvider.System).Create(Type, "1.0.0", "/plugins/Plugin.dll", declaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        scopes = new PooledFeedScopes(generations, registry);
    }

    [Fact]
    public void A_type_granted_devices_read_with_device_types_sees_those_types_only()
    {
        Arrange(Installed, (Installed, [Read], ["Lock", "Climate"]));

        var scope = scopes.Of(Type)!;

        scope.Admits("lock").Should().BeTrue();
        scope.Admits("light").Should().BeFalse();
    }

    [Fact]
    public void A_type_granted_devices_read_with_no_device_type_list_sees_every_type()
    {
        Arrange(Installed, (Installed, [Read], []));

        scopes.Of(Type)!.IsAllTypes.Should().BeTrue();
    }

    [Fact]
    public void A_device_type_list_that_names_no_known_type_admits_nothing()
    {
        Arrange(Installed, (Installed, [Read], ["not-a-device-type"]));

        var scope = scopes.Of(Type)!;

        scope.IsAllTypes.Should().BeFalse();
        scope.Admits("lock").Should().BeFalse();
        scope.Admits("not-a-device-type").Should().BeFalse();
    }

    [Fact]
    public void A_type_without_devices_read_an_unknown_type_an_uninstalled_type_and_a_replica_before_its_first_generation_get_no_scope()
    {
        Arrange(Installed, (Installed, ["http.endpoints"], []));
        scopes.Of(Type).Should().BeNull();
        scopes.Of("unknown.plugin").Should().BeNull();

        Arrange(null);
        generations.Current.Returns((IGeneration?)null);
        scopes.Of(Type).Should().BeNull();
    }

    [Fact]
    public void A_revoked_grant_ends_the_scope_with_the_next_generation_without_a_new_observation()
    {
        Arrange(Installed, (Installed, [Read], []));
        scopes.Of(Type).Should().NotBeNull();

        Arrange(Installed);

        scopes.Of(Type).Should().BeNull();
    }

    [Fact]
    public void A_scope_is_resolved_once_per_generation()
    {
        Arrange(Installed, (Installed, [Read], []));
        var generation = generations.Current!;

        var first = scopes.Of(Type);
        var second = scopes.Of(Type);

        second.Should().BeSameAs(first);
        generation.Received(1).Get<PluginTypeState>(PluginTypeCatchUp.AggregateType);
    }

    private void Arrange(Guid? installedFrom, params (Guid Repository, string[] Codes, string[] DeviceTypes)[] rows)
    {
        var entries = installedFrom is { } repository
            ? new Dictionary<string, PluginTypeEntry> { [PluginTypeState.Fold(Type)] = new(Type, repository, "1.0.0", null, null) }
            : [];
        var grants = rows.Length == 0
            ? FrozenDictionary<string, PluginGrantTypeState>.Empty
            : new Dictionary<string, PluginGrantTypeState>
            {
                [PluginGrantState.Fold(Type)] = new(rows.ToDictionary(
                    row => row.Repository,
                    row => new PluginGrantRow(row.Repository, [.. row.Codes], [.. row.DeviceTypes], ImmutableArray<string>.Empty)).ToFrozenDictionary()),
            }.ToFrozenDictionary();
        var generation = Substitute.For<IGeneration>();
        generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType).Returns(new PluginTypeState(entries.ToFrozenDictionary()));
        generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).Returns(new PluginGrantState(grants));
        generations.Current.Returns(generation);
    }
}
