using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PooledRemoteMenuTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private const string MenuJson = "{\"views\":[{\"viewId\":\"v1\",\"label\":\"View\"}],\"navigation\":null,\"actions\":null,\"failures\":[]}";

    [Fact]
    public async Task The_first_read_of_a_remote_menu_returns_nothing_and_fetches_by_a_forward_of_the_menu_target()
    {
        var rig = new RemotePluginRig(InstanceContracts.Views);
        rig.Forward.PoolAnswers(MenuJson);
        var plugin = rig.Plugin;

        var first = plugin.Menu.Read();
        await plugin.Menu.Settled.WaitAsync(Guard);

        first.Views.Should().BeNull();
        plugin.Menu.Read().Views.Should().ContainSingle().Which.ViewId.Should().Be("v1");
        rig.Forward.PoolCalls().Select(call => call.GetArguments()[0]).Should().Equal(LifecycleTargets.Menu);
    }

    [Fact]
    public async Task A_remote_menu_is_fetched_again_only_after_a_status_interval_has_passed()
    {
        var rig = new RemotePluginRig(InstanceContracts.Navigation);
        rig.Forward.PoolAnswers(MenuJson);
        var plugin = rig.Plugin;
        plugin.Menu.Read();
        await plugin.Menu.Settled.WaitAsync(Guard);

        plugin.Menu.Read();
        rig.Time.Advance(RemotePluginRig.Interval - TimeSpan.FromMilliseconds(1));
        plugin.Menu.Read();
        await plugin.Menu.Settled.WaitAsync(Guard);
        rig.Forward.PoolCalls().Should().HaveCount(1);

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        plugin.Menu.Read();
        await plugin.Menu.Settled.WaitAsync(Guard);
        rig.Forward.PoolCalls().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_remote_menu_whose_fetch_failed_is_not_fetched_again_within_the_interval()
    {
        var rig = new RemotePluginRig(InstanceContracts.Actions);
        rig.Forward.PoolFails(new Reeve.PluginHost.Protocol.Session.PoolCallException("plugin_failed", "no"));
        var plugin = rig.Plugin;

        plugin.Menu.Read();
        await plugin.Menu.Settled.WaitAsync(Guard);
        plugin.Menu.Read();
        await plugin.Menu.Settled.WaitAsync(Guard);

        rig.Forward.PoolCalls().Should().HaveCount(1);
    }

    [Fact]
    public async Task A_remote_object_without_a_menu_contract_never_fetches_a_menu()
    {
        var rig = new RemotePluginRig(InstanceContracts.Input, InstanceContracts.HttpEndpoint);
        var plugin = rig.Plugin;

        plugin.Menu.Read();
        await plugin.Menu.Settled.WaitAsync(Guard);

        rig.Forward.PoolCalls().Should().BeEmpty();
    }
}
