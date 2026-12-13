using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Xunit;
using static Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.RemoteRoster;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RemotePluginsTests
{
    private readonly RemotePluginRig rig = new();
    private readonly IReplicaRosterReader roster = Substitute.For<IReplicaRosterReader>();
    private readonly Guid hostProcess = Guid.NewGuid();
    private readonly Guid poolReplica = Guid.NewGuid();
    private readonly RemotePoolInstances instances;
    private readonly RemotePlugins plugins;

    public RemotePluginsTests()
    {
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(true);
        var options = Options.Create(new ClusterOptions { StatusReportInterval = RemotePluginRig.Interval });
        instances = new RemotePoolInstances(roster, options, coordination, rig.Time, () => [], NullLogger<RemotePoolInstances>.Instance);
        plugins = new RemotePlugins(instances, () => rig.Registry, rig.Forward.Sender, rig.Sessions, options);
    }

    private async Task HostedAsync(string replicaId, Guid process, Guid replica, HostedInstanceStatus instance)
    {
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(Of(Report(replicaId, process, Pool(PoolForwardRig.PoolId, replica, null, instance)))));
        await instances.RefreshAsync(default);
    }

    [Fact]
    public async Task An_entry_of_a_type_with_a_pooled_factory_is_a_remote_plugin_the_same_object_on_every_lookup()
    {
        var instance = Instance(typeId: RemotePluginRig.TypeId, httpEndpoints: true);
        await HostedAsync("reeve-1", hostProcess, poolReplica, instance);

        var first = plugins.Find(instance.InstanceId)!;
        var second = plugins.Find(instance.InstanceId)!;

        first.Plugin.Should().BeOfType<PooledRemotePlugin>().And.BeSameAs(second.Plugin);
        (first.InstanceId, first.PluginTypeId, first.PoolId, first.HttpEndpoints).Should().Be((instance.InstanceId, RemotePluginRig.TypeId, PoolForwardRig.PoolId, true));
        plugins.All().Should().ContainSingle().Which.Plugin.Should().BeSameAs(first.Plugin);
    }

    [Fact]
    public async Task A_host_that_changes_gives_a_new_object_and_the_old_one_is_not_handed_out_again()
    {
        var instance = Instance(typeId: RemotePluginRig.TypeId);
        await HostedAsync("reeve-1", hostProcess, poolReplica, instance);
        var before = plugins.Find(instance.InstanceId)!.Plugin;

        await HostedAsync("reeve-2", Guid.NewGuid(), Guid.NewGuid(), instance);
        var after = plugins.Find(instance.InstanceId)!.Plugin;

        after.Should().NotBeSameAs(before);
        plugins.All().Should().ContainSingle().Which.Plugin.Should().BeSameAs(after);
    }

    [Fact]
    public async Task A_new_incarnation_gives_a_new_object()
    {
        var id = Guid.NewGuid();
        await HostedAsync("reeve-1", hostProcess, poolReplica, Instance(id, 3, RemotePluginRig.TypeId));
        var before = plugins.Find(id)!.Plugin;

        await HostedAsync("reeve-1", hostProcess, poolReplica, Instance(id, 4, RemotePluginRig.TypeId));

        plugins.Find(id)!.Plugin.Should().NotBeSameAs(before);
    }

    [Fact]
    public async Task The_build_the_host_reports_follows_each_refresh_on_the_same_object_and_is_unknown_where_the_entry_has_none()
    {
        var id = Guid.NewGuid();
        await HostedAsync("reeve-1", hostProcess, poolReplica, Instance(id: id, typeId: RemotePluginRig.TypeId));
        var held = (PooledRemotePlugin)plugins.Find(id)!.Plugin;
        held.Build.Should().Be((null, null));

        await HostedAsync("reeve-1", hostProcess, poolReplica, Instance(id: id, typeId: RemotePluginRig.TypeId, loadedSha: "aaa", pendingSha: "bbb"));

        plugins.Find(id)!.Plugin.Should().BeSameAs(held);
        held.Build.Should().Be(("aaa", "bbb"));
    }

    [Fact]
    public async Task An_entry_of_a_type_without_a_pooled_factory_is_skipped()
    {
        var instance = Instance(typeId: "another-type");
        await HostedAsync("reeve-1", hostProcess, poolReplica, instance);

        plugins.Find(instance.InstanceId).Should().BeNull();
        plugins.All().Should().BeEmpty();
    }

    [Fact]
    public async Task A_remote_plugin_that_learned_the_host_is_gone_is_no_longer_handed_out_until_the_table_changes()
    {
        var instance = Instance(typeId: RemotePluginRig.TypeId);
        await HostedAsync("reeve-1", hostProcess, poolReplica, instance);
        var remote = plugins.Find(instance.InstanceId)!;
        instances.Forget(instances.EntryOf(instance.InstanceId)!.Key);

        plugins.Find(instance.InstanceId).Should().BeNull();
        plugins.All().Should().BeEmpty();

        await HostedAsync("reeve-2", Guid.NewGuid(), Guid.NewGuid(), instance);
        plugins.Find(instance.InstanceId)!.Plugin.Should().NotBeSameAs(remote.Plugin);
    }

    [Fact]
    public void Nothing_is_known_before_the_first_refresh()
    {
        plugins.Find(Guid.NewGuid()).Should().BeNull();
        plugins.All().Should().BeEmpty();
    }
}
