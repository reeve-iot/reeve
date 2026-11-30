using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkPersistenceTests
{
    [Fact]
    public async Task DeviceEventOccurredAsync_still_publishes_to_feed_and_notifier_when_persistence_fails()
    {
        var instanceId = Guid.NewGuid();
        var logicalDeviceId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        const string externalId = "0xremote01";

        var runtimeService = Substitute.For<IPluginDeviceRuntimeService>();
        runtimeService.FindByExternalIdAsync(instanceId, externalId, Arg.Any<CancellationToken>())
            .Returns(new PluginDeviceRuntimeResolution(logicalDeviceId, sourceId, externalId, false, false));

        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 9, 12, 0, 0, TimeSpan.Zero));

        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IPluginDeviceRuntimeService)).Returns(runtimeService);
        serviceProvider.GetService(typeof(IDeviceRealtimeNotifier)).Returns(notifier);
        serviceProvider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        serviceProvider.GetService(typeof(Reeve.Application.Devices.ModelChanges.IDeviceModelGate))
            .Returns(Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>());
        serviceProvider.GetService(typeof(ReeveDbContext))
            .Returns(_ => throw new InvalidOperationException("persistence unavailable"));

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var eventFeed = new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>());
        DeviceEventSnapshot? delivered = null;
        eventFeed.Subscribe((snapshot, _) =>
        {
            delivered = snapshot;
            return Task.CompletedTask;
        });

        await using var sink = new InfrastructureDeviceEventSink(
            instanceId,
            scopeFactory,
            IngestViewCaching.Standalone(clock),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            eventFeed,
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

        var occurred = new DeviceEventOccurredEvent(
            Guid.Empty,
            DeviceEventTypeTokens.ButtonDoubleClick,
            new DeviceEventPayload(ButtonIndex: 1),
            new DateTimeOffset(2026, 6, 9, 12, 0, 0, TimeSpan.Zero));

        var act = async () => await sink.DeviceEventOccurredAsync(externalId, occurred, cancellationToken: CancellationToken.None);
        await act.Should().NotThrowAsync();

        delivered.Should().NotBeNull();
        delivered!.LogicalDeviceId.Should().Be(logicalDeviceId);
        delivered.EventType.Should().Be(DeviceEventTypeTokens.ButtonDoubleClick);

        await notifier.Received(1).NotifyDeviceEventOccurredAsync(
            Arg.Is<DeviceEventOccurredEvent>(e => e.DeviceId == logicalDeviceId && e.EventType == DeviceEventTypeTokens.ButtonDoubleClick),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeviceEventOccurredAsync_carries_raw_identity_to_the_feed_but_strips_it_from_signalr()
    {
        var instanceId = Guid.NewGuid();
        var logicalDeviceId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        const string externalId = "0xremote02";

        var runtimeService = Substitute.For<IPluginDeviceRuntimeService>();
        runtimeService.FindByExternalIdAsync(instanceId, externalId, Arg.Any<CancellationToken>())
            .Returns(new PluginDeviceRuntimeResolution(logicalDeviceId, sourceId, externalId, false, false));

        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 9, 12, 0, 0, TimeSpan.Zero));

        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IPluginDeviceRuntimeService)).Returns(runtimeService);
        serviceProvider.GetService(typeof(IDeviceRealtimeNotifier)).Returns(notifier);
        serviceProvider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        serviceProvider.GetService(typeof(Reeve.Application.Devices.ModelChanges.IDeviceModelGate))
            .Returns(Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>());
        serviceProvider.GetService(typeof(ReeveDbContext))
            .Returns(_ => throw new InvalidOperationException("persistence unavailable"));

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var eventFeed = new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>());
        DeviceEventSnapshot? delivered = null;
        eventFeed.Subscribe((snapshot, _) => { delivered = snapshot; return Task.CompletedTask; });

        await using var sink = new InfrastructureDeviceEventSink(
            instanceId,
            scopeFactory,
            IngestViewCaching.Standalone(clock),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            eventFeed,
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

        var observed = new DateTimeOffset(2026, 6, 9, 11, 59, 59, TimeSpan.Zero);
        const string raw = "{\"action\":\"2_single\",\"last_seen\":\"2026-06-09T11:59:59Z\"}";
        var occurred = new DeviceEventOccurredEvent(
            Guid.Empty,
            DeviceEventTypeTokens.ButtonSingleClick,
            new DeviceEventPayload(ButtonIndex: 1),
            new DateTimeOffset(2026, 6, 9, 12, 0, 0, TimeSpan.Zero));

        await sink.DeviceEventOccurredAsync(externalId, occurred, rawPayload: raw, observedAtUtc: observed, cancellationToken: CancellationToken.None);

        delivered.Should().NotBeNull();
        delivered!.RawPayload.Should().Be(raw, "the feed needs the raw identity to distinguish distinct presses");
        delivered.ObservedAtUtc.Should().Be(observed);

        await notifier.Received(1).NotifyDeviceEventOccurredAsync(
            Arg.Is<DeviceEventOccurredEvent>(e => e.DeviceId == logicalDeviceId),
            Arg.Any<CancellationToken>());
    }
}
