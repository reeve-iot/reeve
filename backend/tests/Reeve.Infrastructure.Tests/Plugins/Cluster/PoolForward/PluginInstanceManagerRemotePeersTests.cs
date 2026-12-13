using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PluginInstanceManagerRemotePeersTests : PluginInstanceManagerExitTestBase
{
    private readonly RemotePluginRig rig = new(InstanceContracts.Input, InstanceContracts.PeerCalls);
    private readonly FakeRemotePlugins remotes = new();
    private readonly FixedPoolHostRule hostRule = FixedPoolHostRule.Never().HostedElsewhere(PoolForwardRig.PoolId);
    private readonly Guid remoteId;
    private readonly PooledRemotePlugin remotePlugin;
    private PluginInstanceManager? manager;

    public PluginInstanceManagerRemotePeersTests()
    {
        remoteId = rig.Forward.InstanceId;
        remotePlugin = rig.Plugin;
    }

    private PluginInstanceManager Manager => manager ??= NewManager(poolHostRule: hostRule, remotePlugins: () => remotes);

    private void RemoteRuns(PooledRemotePlugin? plugin = null, Guid? id = null, string typeId = RemotePluginRig.TypeId) =>
        remotes.Add(new RemotePlugin(id ?? remoteId, typeId, PoolForwardRig.PoolId, true, plugin ?? remotePlugin));

    private IPeerCallHandler LocalPeerRuns(Guid id, string typeId)
    {
        var plugin = Substitute.For<IReevePlugin, IPeerCallHandler>();
        ((IPeerCallHandler)plugin).ExposesPeerCalls.Returns(true);
        Manager.RegisterTestPlugin(id, plugin, typeId);
        return (IPeerCallHandler)plugin;
    }

    [Fact]
    public void A_remote_instance_with_the_peer_calls_contract_is_listed_with_its_type_and_its_handler()
    {
        RemoteRuns();

        var peer = Manager.GetPeerCallableInstances().Should().ContainSingle().Subject;

        (peer.InstanceId, peer.PluginTypeId).Should().Be((remoteId, RemotePluginRig.TypeId));
        peer.Handler.Should().BeSameAs(remotePlugin.TryGetCapability<IPeerCallHandler>());
        peer.Handler.ExposesPeerCalls.Should().BeTrue();
    }

    [Fact]
    public void A_remote_instance_without_the_peer_calls_contract_is_not_listed()
    {
        var withoutPeers = new RemotePluginRig(InstanceContracts.Input);
        RemoteRuns(withoutPeers.Plugin, withoutPeers.Forward.InstanceId);

        Manager.GetPeerCallableInstances().Should().BeEmpty();
    }

    [Fact]
    public void A_local_instance_and_a_remote_one_of_another_id_are_both_listed_and_a_local_copy_of_a_remote_id_wins_without_a_duplicate()
    {
        RemoteRuns();
        var localId = Guid.NewGuid();
        var local = LocalPeerRuns(localId, "local-type");
        var shadow = LocalPeerRuns(remoteId, RemotePluginRig.TypeId);

        var peers = Manager.GetPeerCallableInstances();

        peers.Select(peer => peer.InstanceId).Should().BeEquivalentTo([localId, remoteId]);
        peers.Single(peer => peer.InstanceId == localId).Handler.Should().BeSameAs(local);
        peers.Single(peer => peer.InstanceId == remoteId).Handler.Should().BeSameAs(shadow);
    }

    [Fact]
    public void An_instance_two_remote_entries_name_is_listed_once()
    {
        RemoteRuns();
        remotes.Extra.Add(new RemotePlugin(remoteId, RemotePluginRig.TypeId, PoolForwardRig.PoolId, true, remotePlugin));

        Manager.GetPeerCallableInstances().Should().ContainSingle();
    }

    [Fact]
    public async Task The_ambiguity_of_a_type_counts_distinct_instance_ids()
    {
        var second = new RemotePluginRig(InstanceContracts.Input, InstanceContracts.PeerCalls);
        RemoteRuns();
        remotes.Extra.Add(new RemotePlugin(remoteId, RemotePluginRig.TypeId, PoolForwardRig.PoolId, true, remotePlugin));
        var access = new PluginPeerInvokeAccess(Guid.NewGuid(), "consumer", Manager, Substitute.For<IPluginAuditSink>());
        rig.Forward.PoolAnswers("{\"result\":\"one\"}");

        (await access.InvokeAsync(RemotePluginRig.TypeId, "{}")).Should().Be("one");

        RemoteRuns(second.Plugin, second.Forward.InstanceId);
        var ambiguous = await Assert.ThrowsAsync<PeerPluginAmbiguousException>(() => access.InvokeAsync(RemotePluginRig.TypeId, "{}"));
        ambiguous.MatchCount.Should().Be(2);
    }

    [Fact]
    public void Nothing_remote_is_listed_while_the_replica_is_ineligible_or_the_pool_is_hosted_here()
    {
        RemoteRuns();
        _eligibility.Fence();
        Manager.GetPeerCallableInstances().Should().BeEmpty("an ineligible replica hands out nothing remote");
        _eligibility.TryReadmit(_eligibility.Fences).Should().BeTrue();
        hostRule.HostedHere(PoolForwardRig.PoolId);
        Manager.GetPeerCallableInstances().Should().BeEmpty("the rule no longer holds");
    }
}
