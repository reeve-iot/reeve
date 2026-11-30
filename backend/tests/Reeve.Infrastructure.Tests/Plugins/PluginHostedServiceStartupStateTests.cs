using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHostedServiceStartupStateTests
{
    [Fact]
    public async Task A_replica_in_safe_mode_settles_the_plugin_start_without_loading_anything()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var startup = new PluginStartupState();
        var service = new PluginHostedService(manager, null!, null!, null!, null!, null!, null!,
            new SafeModeState(true, "boot failures"), startup, new Reeve.Infrastructure.Tests.Cluster.Mutex.FakePhase(Reeve.Cluster.ReplicaPhase.Loading), TimeProvider.System, NullLogger<PluginHostedService>.Instance);

        startup.IsSettled.Should().BeFalse();
        await service.StartAsync(CancellationToken.None);

        startup.IsSettled.Should().BeTrue("its plugin faults are known: there are none");
        await manager.DidNotReceiveWithAnyArgs().StartInstanceAsync(default, default);
    }
}
