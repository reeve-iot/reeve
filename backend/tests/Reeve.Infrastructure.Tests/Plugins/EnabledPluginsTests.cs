using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class EnabledPluginsTests
{
    private static readonly Guid Lamps = Guid.NewGuid();

    private readonly FakePluginConfigView config = new();
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();
    private readonly IAdapterSessionPresence presence = Substitute.For<IAdapterSessionPresence>();

    private readonly SettableConfigView<DeploymentState> deployments = new(DeploymentStates.Of());

    [Fact]
    public async Task With_the_deployments_not_loaded_yet_they_are_not_ready_with_their_adapters()
    {
        config.Publish(PluginInstanceState.Build([(Lamps, "lamps", true, 1, "Lamps")], null));
        instances.IsInstanceRunning(Lamps).Returns(true);
        AdapterReads(AdapterSessionReading.Present);
        deployments.Set(null);
        var plugins = Plugins();

        (await plugins.AreReadyAsync(withAdapters: true, default)).Should().BeFalse();
        (await plugins.AreReadyAsync(withAdapters: false, default)).Should().BeTrue();

        deployments.Set(DeploymentStates.Of());
        (await plugins.AreReadyAsync(withAdapters: true, default)).Should().BeTrue();
    }

    [Fact]
    public async Task They_are_ready_once_every_enabled_instance_of_the_household_runs_with_its_adapter()
    {
        var plugins = Plugins();
        (await plugins.AreReadyAsync(withAdapters: true, default)).Should().BeFalse("the configuration is not loaded");

        config.Publish(PluginInstanceState.Build(
            [
                (Lamps, "lamps", true, 1, "Lamps"),
                (Guid.NewGuid(), "disabled", false, 1, "Disabled"),
                (SeedIds.SystemPluginInstanceId, SeedIds.SystemPluginTypeId, true, 1, "System"),
            ],
            null));
        AdapterReads(AdapterSessionReading.Absent);
        (await plugins.AreReadyAsync(withAdapters: true, default)).Should().BeFalse("the lamps do not run yet");

        instances.IsInstanceRunning(Lamps).Returns(true);
        (await plugins.AreReadyAsync(withAdapters: true, default)).Should().BeFalse("the adapter of the lamps is not connected");

        (await plugins.AreReadyAsync(withAdapters: false, default)).Should().BeTrue();

        AdapterReads(AdapterSessionReading.Present);
        (await plugins.AreReadyAsync(withAdapters: true, default)).Should().BeTrue();
    }

    private EnabledPlugins Plugins() =>
        new(config, instances, new SessionLossReader(presence, deployments, NullLogger<SessionLossReader>.Instance));

    private void AdapterReads(AdapterSessionReading reading) =>
        presence.ReadRememberedAsync(Arg.Any<DeploymentState>(), Lamps, Arg.Any<CancellationToken>()).Returns(reading);
}
