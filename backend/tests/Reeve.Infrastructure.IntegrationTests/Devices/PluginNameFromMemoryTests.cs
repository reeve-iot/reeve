using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Devices.Grains;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class PluginNameFromMemoryTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    private const string Held = "Held in memory";

    [Fact]
    public async Task The_plugin_name_comes_from_memory()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var userId = await world.SeedMemberAsync();
        var plugins = new FakePluginConfigView();
        plugins.Publish(PluginInstanceState.Build([(device.PluginInstanceId, "held.plugin", true, 1, Held)], null));
        var statements = new Statements();
        await using var database = world.Database(statements);
        var authorization = world.Authorization(database);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(userId);
        var access = TestAccessContexts.Create(database, authorization, accessor);
        await using var services = new ServiceCollection().BuildServiceProvider();

        var typed = await world.DeviceService(
                database, LiveDeviceWorld.Plugin(device).Manager, world.States, pluginConfig: plugins)
            .GetTypedDeviceAsync(userId, device.DeviceId);
        var physical = await new PhysicalDeviceService(
                database, world.Clock, accessor, authorization, access,
                LiveDeviceWorld.Plugin(device).Manager, TestSessionLoss.None(), world.States, plugins)
            .GetPhysicalDeviceAsync(userId, device.SourceId);
        var logical = await new LogicalDeviceService(
                database,
                Substitute.For<IDeviceModelGate>(),
                Substitute.For<IDeviceModelJobSignal>(),
                world.Clock,
                new NoOpLogicalDeviceRealtimeNotifier(),
                NullLogger<LogicalDeviceService>.Instance,
                accessor,
                authorization,
                Substitute.For<IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
                Substitute.For<ISourceRemovalNotifier>(),
                new NoWorkflowDraftRewrites(),
                world.States,
                new RecordingSourceSwitches(),
                new RecordingDefinitionAnnouncer(),
                plugins, global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>())
            .GetByIdAsync(device.DeviceId);

        (typed.PluginTypeId, typed.PluginDisplayName).Should().Be(("held.plugin", Held));
        (physical.PluginTypeId, physical.PluginDisplayName).Should().Be(("held.plugin", Held));
        var source = logical.Sources.Should().ContainSingle().Subject;
        (source.PluginTypeId, source.PluginDisplayName).Should().Be(("held.plugin", Held));
        statements.Texts.Should().NotBeEmpty().And.NotContain(text => text.Contains("plugin_instances"));
    }

    private sealed class Statements : DbCommandInterceptor
    {
        private readonly List<string> texts = [];

        public IReadOnlyList<string> Texts => texts;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
