using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class HostedInstanceStatusTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly IPoolPresence presence = Substitute.For<IPoolPresence>();
    private readonly IPoolPlacements placements = Substitute.For<IPoolPlacements>();
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginAssemblyChangeStore changes = Substitute.For<IPluginAssemblyChangeStore>();

    private HostedInstanceStatus Listed(Guid instanceId, IReevePlugin plugin, long incarnation = 5, string? assemblyPath = null)
    {
        presence.Live().Returns([new PoolPresence(
            new PoolReplica("garage", PoolReplicaId.New(), 4242, Substitute.For<IPoolCaller>(), CancellationToken.None), Start, true)]);
        placements.RunningPools().Returns(new Dictionary<Guid, string> { [instanceId] = "garage" });
        manager.GetPluginIncarnation(instanceId).Returns(new PluginIncarnation(plugin, incarnation));
        manager.GetLoadedAssemblyPath(instanceId).Returns(assemblyPath);
        return new LocalHostedPools(presence, TestPoolLaunches.Child(), placements, manager, changes).Current().Single().Instances.Single();
    }

    [Fact]
    public void A_pooled_instance_is_listed_with_its_type_sorted_contracts_facts_and_endpoint_grant()
    {
        var instanceId = Guid.NewGuid();
        var pooled = Substitute.For<IPooledInstance>();
        pooled.Contracts.Returns(new HashSet<string> { InstanceContracts.Views, InstanceContracts.Input, InstanceContracts.Onboarding });
        pooled.Facts.Returns(new InstanceFacts("Provider", "kind", "Display", ["ignored"], 3, "1.2.3"));
        manager.GetPluginTypeId(instanceId).Returns("pool-fixture");
        manager.IsPermissionGranted(instanceId, PluginPermissions.HttpEndpoints).Returns(true);

        var listed = Listed(instanceId, pooled);

        listed.Should().BeEquivalentTo(new HostedInstanceStatus(
            instanceId, 5, "pool-fixture", [InstanceContracts.Input, InstanceContracts.Onboarding, InstanceContracts.Views], "Provider", "kind", "Display", "1.2.3", true),
            options => options.WithStrictOrdering());
    }

    [Fact]
    public void The_loaded_and_pending_build_of_the_assembly_the_instance_runs_from_are_listed_with_it()
    {
        var instanceId = Guid.NewGuid();
        var pooled = Substitute.For<IPooledInstance>();
        pooled.Contracts.Returns(new HashSet<string>());
        pooled.Facts.Returns(new InstanceFacts(null, null, null, null, null, null));
        manager.GetPluginTypeId(instanceId).Returns("pool-fixture");
        manager.GetLoadedAssemblySha("/plugins/a.dll").Returns("loaded-sha");
        changes.GetPendingSha("/plugins/a.dll").Returns("pending-sha");

        var listed = Listed(instanceId, pooled, assemblyPath: "/plugins/a.dll");

        (listed.LoadedSha, listed.PendingSha).Should().Be(("loaded-sha", "pending-sha"));
    }

    [Fact]
    public void An_instance_without_an_assembly_path_lists_no_build_and_reads_neither_store()
    {
        var instanceId = Guid.NewGuid();
        var pooled = Substitute.For<IPooledInstance>();
        pooled.Contracts.Returns(new HashSet<string>());
        pooled.Facts.Returns(new InstanceFacts(null, null, null, null, null, null));
        manager.GetPluginTypeId(instanceId).Returns("pool-fixture");

        var listed = Listed(instanceId, pooled);

        (listed.LoadedSha, listed.PendingSha).Should().Be((null, null));
        manager.DidNotReceiveWithAnyArgs().GetLoadedAssemblySha(default!);
        manager.DidNotReceiveWithAnyArgs().GetHealthSnapshot(default);
    }

    [Fact]
    public void An_instance_without_the_endpoint_grant_is_listed_with_the_grant_false()
    {
        var instanceId = Guid.NewGuid();
        var pooled = Substitute.For<IPooledInstance>();
        pooled.Contracts.Returns(new HashSet<string>());
        pooled.Facts.Returns(new InstanceFacts(null, null, null, null, null, null));
        manager.GetPluginTypeId(instanceId).Returns("pool-fixture");

        Listed(instanceId, pooled).HttpEndpoints.Should().BeFalse();
    }

    [Fact]
    public void An_instance_whose_plugin_is_not_pooled_or_has_no_type_is_listed_with_nothing_but_its_incarnation()
    {
        var instanceId = Guid.NewGuid();

        var listed = Listed(instanceId, Substitute.For<IReevePlugin>());

        listed.Should().BeEquivalentTo(new HostedInstanceStatus(instanceId, 5));
    }

    [Fact]
    public void The_members_survive_the_status_section_and_a_section_without_them_still_reads()
    {
        var instance = new HostedInstanceStatus(Guid.NewGuid(), 4, "pool-fixture", [InstanceContracts.Input], null, null, null, "1.0", false, "loaded-sha", "pending-sha");
        var legacy = new HostedInstanceStatus(Guid.NewGuid(), 2);
        var pool = new HostedPoolStatus("garage", Guid.NewGuid(), Start, "build-1", [instance, legacy]);
        var values = new ReeveStatusValues
        {
            ProcessId = Guid.NewGuid(),
            ProcessStartedAtUtc = Start,
            SafeMode = false,
            PluginFaultsKnown = true,
            FaultedPlugins = [],
            PluginsWaitingForSecret = [],
            SecretProvidersKnown = true,
            SecretProviders = [],
            HeldUnitKinds = [],
            HostedPools = [pool],
        };
        var written = JsonSerializer.SerializeToElement(values.ToSectionValues());

        var read = ReeveStatusValues.Parse(written)!.HostedPools!.Single().Instances;

        read[0].Should().BeEquivalentTo(instance);
        read[1].Should().BeEquivalentTo(legacy);

        var olderText = written.GetRawText().Replace("\"pluginTypeId\":\"pool-fixture\",", string.Empty, StringComparison.Ordinal);
        ReeveStatusValues.Parse(JsonDocument.Parse(olderText).RootElement)!.HostedPools!.Single().Instances[0].PluginTypeId.Should().BeNull();
    }

    [Fact]
    public void The_feed_subscription_flag_survives_the_status_section_and_a_section_without_it_reads_as_unknown()
    {
        var values = new ReeveStatusValues
        {
            ProcessId = Guid.NewGuid(),
            ProcessStartedAtUtc = Start,
            SafeMode = false,
            PluginFaultsKnown = true,
            FaultedPlugins = [],
            PluginsWaitingForSecret = [],
            SecretProvidersKnown = true,
            SecretProviders = [],
            HeldUnitKinds = [],
            HostedPools = [new HostedPoolStatus("garage", Guid.NewGuid(), Start, "build-1", [], true), new HostedPoolStatus("cellar", Guid.NewGuid(), Start, "build-1", [])],
        };
        var written = JsonSerializer.SerializeToElement(values.ToSectionValues());

        ReeveStatusValues.Parse(written)!.HostedPools!.Select(pool => pool.FeedSubscribed).Should().Equal(new bool?[] { true, null });

        var olderText = written.GetRawText().Replace("\"feedSubscribed\":true", "\"x\":1", StringComparison.Ordinal).Replace(",\"feedSubscribed\":null", string.Empty, StringComparison.Ordinal);
        olderText.Should().NotContain("feedSubscribed");
        ReeveStatusValues.Parse(JsonDocument.Parse(olderText).RootElement)!.HostedPools!.Select(pool => pool.FeedSubscribed).Should().Equal(new bool?[] { null, null });
    }
}
