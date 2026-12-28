using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.IntegrationTests.Plugins;
using Reeve.Infrastructure.Plugins;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveSinkPublishTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task An_availability_change_publishes_the_state_and_version_only_the_grain_holds()
    {
        var device = await world.SeedAsync(
            TestLamps.Light(brightness: 10), TestLamps.Descriptor(), health: SourceHealth.Offline);
        var version = await world.ReportAsync(device, TestLamps.Light(brightness: 70));
        var published = new List<(double? Brightness, InfrastructureTypedDeviceStateFeed.CanonicalStateStamp Stamp)>();
        var feed = new InfrastructureTypedDeviceStateFeed(Substitute.For<Microsoft.Extensions.Logging.ILogger<InfrastructureTypedDeviceStateFeed>>());
        feed.SubscribeCanonical((_, state, stamp, _) =>
        {
            lock (published) { published.Add((state["light.brightness"]?.Number, stamp)); }
            return Task.CompletedTask;
        });
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier);

        await using (var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier, typedFeed: feed))
        {
            await sink.DeviceAvailabilityChangedAsync(device.ExternalId, true, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        published.Should().ContainSingle().Which.Should().Be(
            ((double?)70, new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(device.SourceId, version)));
    }

    [Fact]
    public async Task A_descriptor_publish_pushes_the_state_only_the_grain_holds()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor(), """{"level":10}""");
        await world.ReportAsync(device, TestLamps.Light(brightness: 70), """{"level":70}""");
        var pushed = new List<DeviceStateChangedEvent>();
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(pushed.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var provider = Services(notifier);
        var narrowed = new CapabilityAvailabilityDescriptor(
            DeviceType.Light, [.. TestLamps.Descriptor().Capabilities.Take(2)]);

        await using (var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync(device.ExternalId, narrowed, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        var push = pushed.Should().ContainSingle(e => e.DeviceId == device.DeviceId).Subject;
        push.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
        push.State!.Value.GetProperty("level").GetInt32().Should().Be(70);
    }

    [Fact]
    public async Task A_repeated_report_of_a_warm_device_sends_no_statement_and_changes_no_row()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier);
        await using var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier);
        async Task ReportAsync()
        {
            await sink.DeviceStateChangedAsync(
                device.ExternalId, TestLamps.Light(brightness: 70), rawVendorPayload: null, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        await ReportAsync();
        await ReportAsync();
        var row = await world.RowAsync(device.SourceId);
        var statements = world.Commands.Count;

        await ReportAsync();

        world.Commands.Count.Should().Be(statements);
        (await world.RowAsync(device.SourceId)).Should().Be(row);
    }

    private ServiceProvider Services(IDeviceRealtimeNotifier notifier) =>
        world.InvalidatingServices(services =>
        {
            services.AddSingleton(notifier);
            services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton(Substitute.For<IHelperDeviceRenameHandler>());
            services.AddSingleton<TelemetryLastValues>();
        });
}
