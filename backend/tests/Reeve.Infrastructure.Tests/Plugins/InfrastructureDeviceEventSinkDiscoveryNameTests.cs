using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkDiscoveryNameTests
{
    [Theory]
    [InlineData("Kitchen lamp", "Kitchen lamp", false)]
    [InlineData("", "zigbee2mqtt/kitchen", true)]
    [InlineData("   ", "zigbee2mqtt/kitchen", true)]
    public async Task Discovery_marks_the_name_as_a_fallback_only_when_the_plugin_sent_none(
        string pluginName, string expectedName, bool expectedFallback)
    {
        var instanceId = Guid.NewGuid();
        var runtimeService = Substitute.For<IPluginDeviceRuntimeService>();
        PluginDeviceRuntimeDiscoveryRequest? request = null;
        runtimeService
            .SyncDiscoveredDeviceAsync(
                Arg.Do<PluginDeviceRuntimeDiscoveryRequest>(r => request = r),
                Arg.Any<IReadOnlyCollection<DeviceCapabilityDto>>(),
                Arg.Any<SourceHealth>(),
                Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>())
            .Returns((PluginDeviceRuntimeResolution)null!);

        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IPluginDeviceRuntimeService)).Returns(runtimeService);
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        serviceProvider.GetService(typeof(ISystemClock)).Returns(clock);
        serviceProvider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        serviceProvider.GetService(typeof(Reeve.Application.Devices.ModelChanges.IDeviceModelGate))
            .Returns(Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>());
        serviceProvider.GetService(typeof(IDeviceRealtimeNotifier)).Returns(Substitute.For<IDeviceRealtimeNotifier>());
        serviceProvider.GetService(typeof(ReeveDbContext)).Returns(new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=unused").Options));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        await using var sink = new InfrastructureDeviceEventSink(
            instanceId,
            scopeFactory,
            IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UnixEpoch)),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            new TestClock(DateTimeOffset.UnixEpoch),
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

        await sink.DeviceDiscoveredAsync(
            new DiscoveredCoordinatorDevice("0x00124b0022aa0001", pluginName, "zigbee2mqtt/kitchen"), CancellationToken.None);

        request.Should().NotBeNull();
        request!.FriendlyName.Should().Be(expectedName);
        request.FriendlyNameIsFallback.Should().Be(expectedFallback);
    }
}
