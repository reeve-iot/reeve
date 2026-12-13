using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class PluginDataFrameRouterRemoteTests : PluginInstanceManagerExitTestBase
{
    private readonly RemotePluginRig rig = new(InstanceContracts.AdapterTelemetry, InstanceContracts.AdapterDataFrames, InstanceContracts.Observation);
    private readonly FakeRemotePlugins remotes = new();
    private readonly PooledRemotePlugin remotePlugin;
    private readonly Guid owner;
    private PluginInstanceManager? manager;

    public PluginDataFrameRouterRemoteTests()
    {
        owner = rig.Forward.InstanceId;
        remotePlugin = rig.Plugin;
    }

    private PluginInstanceManager Manager => manager ??= NewManager(
        poolHostRule: FixedPoolHostRule.Never().HostedElsewhere(PoolForwardRig.PoolId), remotePlugins: () => remotes);

    private PluginDataFrameRouter Router => new(Manager, () => FixedPoolHostRefusals.Never());

    private void RemoteRuns() =>
        remotes.Add(new RemotePlugin(owner, RemotePluginRig.TypeId, PoolForwardRig.PoolId, false, remotePlugin));

    private IReevePlugin LocalRuns()
    {
        var plugin = Substitute.For<IReevePlugin, IAdapterTelemetryIngestor, IAdapterDataFrameIngestor>();
        Manager.RegisterTestPlugin(owner, plugin, RemotePluginRig.TypeId);
        return plugin;
    }

    [Fact]
    public void A_local_copy_resolves_its_ingestors_and_counts_as_running()
    {
        var local = LocalRuns();

        Router.ResolveIngestor(owner).Should().BeSameAs(local);
        Router.ResolveDataFrameIngestor(owner).Should().BeSameAs(local);
        Router.IsInstanceLoaded(owner).Should().BeTrue();
    }

    [Fact]
    public void A_remote_copy_resolves_the_forwarding_ingestors_and_counts_as_running()
    {
        RemoteRuns();

        Router.ResolveIngestor(owner).Should().BeSameAs(remotePlugin.TryGetCapability<IAdapterTelemetryIngestor>()).And.NotBeNull();
        Router.ResolveDataFrameIngestor(owner).Should().BeSameAs(remotePlugin.TryGetCapability<IAdapterDataFrameIngestor>()).And.NotBeNull();
        Router.IsInstanceLoaded(owner).Should().BeTrue();
    }

    [Fact]
    public void When_a_local_and_a_remote_copy_both_exist_the_local_copy_answers()
    {
        RemoteRuns();
        var local = LocalRuns();

        Router.ResolveIngestor(owner).Should().BeSameAs(local);
        Router.ResolveDataFrameIngestor(owner).Should().BeSameAs(local);
    }

    [Fact]
    public async Task An_owner_with_a_local_copy_is_not_unreachable_even_when_its_pool_is_refused()
    {
        LocalRuns();
        var router = new PluginDataFrameRouter(Manager, () => FixedPoolHostRefusals.Never().RefusingInstance(owner, "no host"));

        (await router.UnreachableAsync(owner, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public void With_no_copy_nothing_resolves_and_the_owner_is_not_running()
    {
        Router.ResolveIngestor(owner).Should().BeNull();
        Router.ResolveDataFrameIngestor(owner).Should().BeNull();
        Router.IsInstanceLoaded(owner).Should().BeFalse();
    }

    [Fact]
    public void The_incarnation_and_version_stay_local_for_a_remote_only_owner()
    {
        RemoteRuns();

        Router.ResolvePluginIncarnation(owner).Should().BeNull();
        Router.GetPluginVersion(owner).Should().BeNull();
    }
}
