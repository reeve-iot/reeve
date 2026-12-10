using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class ScopeGrantsTests
{
    private static readonly PoolEgressSettings Egress = new("127.0.0.1", 1080, "user", "password", 5000, 1_048_576);

    [Fact]
    public void A_grant_is_derived_from_host_services()
    {
        var host = Substitute.For<IPluginHostServices>();
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(call => call.Arg<LogLevel>() >= LogLevel.Warning && call.Arg<LogLevel>() != LogLevel.None);
        host.Logger.Returns(logger);
        host.ReplicaId.Returns("backend-replica");
        host.GrantedPermissions.Returns(["devices.read", "devices.control"]);
        host.GrantedDeviceTypes.Returns(PluginDeviceTypeScope.FromNames(["Light", "Switch"]));

        var grant = ScopeGrants.From("vendor.thing", "/plugins/thing.dll", "ab12", host, [HostFacades.DevicesRead], Egress, 10_000, null);

        grant.PluginTypeId.Should().Be("vendor.thing");
        grant.AssemblyPath.Should().Be("/plugins/thing.dll");
        grant.AssemblySha256.Should().Be("ab12");
        grant.ReplicaId.Should().Be("backend-replica");
        grant.GrantedPermissions.Should().BeEquivalentTo("devices.read", "devices.control");
        grant.AllDeviceTypesGranted.Should().BeFalse();
        grant.GrantedDeviceTypes.Should().BeEquivalentTo("Light", "Switch");
        grant.MinimumLogLevel.Should().Be((int)LogLevel.Warning);
        grant.Facades.Should().Equal(HostFacades.DevicesRead);
        grant.Egress.Should().Be(Egress);
    }

    [Fact]
    public void A_host_with_all_device_types_yields_the_flag_and_an_empty_list()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(Substitute.For<ILogger>());
        host.ReplicaId.Returns("backend-replica");
        host.GrantedPermissions.Returns([]);
        host.GrantedDeviceTypes.Returns(PluginDeviceTypeScope.AllTypes);

        var grant = ScopeGrants.From("vendor.thing", "/plugins/thing.dll", "ab12", host, [], null, 10_000, null);

        grant.AllDeviceTypesGranted.Should().BeTrue();
        grant.GrantedDeviceTypes.Should().BeEmpty();
        grant.MinimumLogLevel.Should().Be((int)LogLevel.None);
        grant.Egress.Should().BeNull();
    }
}
