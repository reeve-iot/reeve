using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class EnabledPluginsTests
{
    private static readonly Guid Lamps = Guid.NewGuid();

    private readonly FakePluginConfigView config = new();
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();

    [Fact]
    public void They_run_once_every_enabled_instance_of_the_household_runs()
    {
        var plugins = new EnabledPlugins(config, instances);
        plugins.AllRun.Should().BeFalse("the configuration is not loaded");

        config.Publish(PluginInstanceState.Build(
            [
                (Lamps, "lamps", true, 1),
                (Guid.NewGuid(), "disabled", false, 1),
                (SeedIds.SystemPluginInstanceId, SeedIds.SystemPluginTypeId, true, 1),
            ],
            null));
        plugins.AllRun.Should().BeFalse("the lamps do not run yet");

        instances.IsInstanceRunning(Lamps).Returns(true);
        plugins.AllRun.Should().BeTrue();
    }
}
