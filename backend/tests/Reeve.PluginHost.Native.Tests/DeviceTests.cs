using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class DeviceTests(NativeBuild build) : BehaviourTests(build)
{
    [Fact]
    public async Task An_instance_reads_who_it_is_and_what_it_may_use() =>
        (await SameAsync(async plugin =>
        {
            plugin.Facades = [HostFacades.DevicesRead, HostFacades.ConnectionOwnership];
            plugin.Permissions = [PluginPermissions.DevicesRead];
            await plugin.StartAsync();
            await plugin.HostAsync("host.info");
        })).Should().Contain(line => line.Contains("connection.ownership") && line.Contains(Side.InstanceId.ToString()));
}
