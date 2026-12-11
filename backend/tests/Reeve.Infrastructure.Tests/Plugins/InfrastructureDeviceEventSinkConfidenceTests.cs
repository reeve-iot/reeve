using System.ComponentModel.DataAnnotations;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkConfidenceTests
{
    private static async Task<(DeviceEventSnapshot? Feed, DeviceEventOccurredEvent? Realtime)> EmitAsync(
        string eventType,
        DeviceEventPayload payload,
        TimeSpan? occurredOffset = null)
    {
        var instanceId = Guid.NewGuid();
        var logicalDeviceId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        const string externalId = "0xcamera01";

        var runtimeService = Substitute.For<IPluginDeviceRuntimeService>();
        runtimeService.FindByExternalIdAsync(instanceId, externalId, Arg.Any<CancellationToken>())
            .Returns(new PluginDeviceRuntimeResolution(logicalDeviceId, sourceId, externalId, false, false));

        DeviceEventOccurredEvent? realtime = null;
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier.NotifyDeviceEventOccurredAsync(Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                realtime = callInfo.Arg<DeviceEventOccurredEvent>();
                return Task.CompletedTask;
            });

        var clock = new TestClock(new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero));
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

        var occurred = new DeviceEventOccurredEvent(
            Guid.Empty,
            eventType,
            payload,
            new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero) + (occurredOffset ?? TimeSpan.Zero));

        await sink.DeviceEventOccurredAsync(externalId, occurred, cancellationToken: CancellationToken.None);

        return (delivered, realtime);
    }

    private static Task<(DeviceEventSnapshot? Feed, DeviceEventOccurredEvent? Realtime)> EmitDetectionAsync(
        double? confidence)
        => EmitAsync(
            DeviceEventTypeTokens.CameraObjectDetected,
            new DeviceEventPayload(ObjectClass: "person", Zone: "driveway", Confidence: confidence));

    private static Task<(DeviceEventSnapshot? Feed, DeviceEventOccurredEvent? Realtime)> EmitPlateAsync(
        double? plateScore)
        => EmitAsync(
            DeviceEventTypeTokens.CameraPlateRecognized,
            new DeviceEventPayload(Zone: "gate")
            {
                EventId = "1755012345.123456-abcdef",
                Plate = "WX12345",
                PlateScore = plateScore,
            });

    [Fact]
    public async Task A_plate_longer_than_the_history_column_is_dropped_but_its_score_and_the_event_still_arrive()
    {
        var (feed, realtime) = await EmitAsync(
            DeviceEventTypeTokens.CameraPlateRecognized,
            new DeviceEventPayload(Zone: "gate")
            {
                Plate = new string('W', DeviceEventLog.MaxPlateLength + 1),
                PlateScore = 0.9,
            });

        feed.Should().NotBeNull();
        feed.Payload.Plate.Should().BeNull();
        feed.Payload.PlateScore.Should().Be(0.9);
        realtime.Should().NotBeNull();
        realtime.Payload.Plate.Should().BeNull();
    }

    [Fact]
    public async Task A_plate_as_long_as_the_history_column_holds_arrives_untouched()
    {
        var plate = new string('W', DeviceEventLog.MaxPlateLength);

        var (feed, _) = await EmitAsync(
            DeviceEventTypeTokens.CameraPlateRecognized, new DeviceEventPayload(Zone: "gate") { Plate = plate });

        feed!.Payload.Plate.Should().Be(plate);
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraMotionStarted)]
    [InlineData(DeviceEventTypeTokens.CameraMotionStopped)]
    public async Task An_event_only_the_host_publishes_is_refused_from_a_plugin(string eventType)
    {
        var (feed, realtime) = await EmitAsync(eventType, new DeviceEventPayload(Zone: "gate"));

        feed.Should().BeNull();
        realtime.Should().BeNull();
    }

    [Fact]
    public async Task An_event_time_far_in_the_future_is_held_to_the_source_time_window()
    {
        var window = new Reeve.Infrastructure.Configuration.TelemetryIngestOptions().SourceTimeWindow;
        var now = new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero);

        var (feed, realtime) = await EmitAsync(
            DeviceEventTypeTokens.CameraObjectDetected, new DeviceEventPayload(ObjectClass: "person"), TimeSpan.FromDays(30));

        feed!.OccurredAtUtc.Should().Be(now + window);
        realtime!.OccurredAtUtc.Should().Be(now + window);
    }

    [Fact]
    public async Task An_event_time_inside_the_source_time_window_is_kept()
    {
        var inside = TimeSpan.FromSeconds(30);

        var (feed, _) = await EmitAsync(
            DeviceEventTypeTokens.CameraObjectDetected, new DeviceEventPayload(ObjectClass: "person"), inside);

        feed!.OccurredAtUtc.Should().Be(new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero) + inside);
    }

    [Fact]
    public async Task An_in_range_confidence_reaches_every_consumer_untouched()
    {
        var (feed, realtime) = await EmitDetectionAsync(0.92);

        feed.Should().NotBeNull();
        feed!.Payload.Confidence.Should().Be(0.92, "a value already inside the documented 0..1 range must not be rewritten");
        realtime.Should().NotBeNull();
        realtime!.Payload.Confidence.Should().Be(0.92);
    }

    [Theory]
    [InlineData(92.0)]
    [InlineData(100.0)]
    [InlineData(1.0000001)]
    [InlineData(-0.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task An_out_of_range_confidence_is_dropped_but_the_detection_still_arrives(double confidence)
    {
        var (feed, realtime) = await EmitDetectionAsync(confidence);

        feed.Should().NotBeNull();
        feed!.Payload.Confidence.Should().BeNull("a confidence outside 0..1 tells us the plugin is miscalibrated, so the value must not be believed");
        realtime.Should().NotBeNull();
        realtime!.Payload.Confidence.Should().BeNull();

        feed.EventType.Should().Be(DeviceEventTypeTokens.CameraObjectDetected);
        feed.Payload.ObjectClass.Should().Be("person", "dropping the confidence must not disturb the rest of the detection");
        feed.Payload.Zone.Should().Be("driveway");
        realtime.EventType.Should().Be(DeviceEventTypeTokens.CameraObjectDetected);
        realtime.Payload.ObjectClass.Should().Be("person");
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    public async Task The_range_boundaries_are_inclusive(double confidence)
    {
        var (feed, _) = await EmitDetectionAsync(confidence);

        feed.Should().NotBeNull();
        feed!.Payload.Confidence.Should().Be(confidence);
    }

    [Fact]
    public async Task Dropping_an_out_of_range_confidence_does_not_take_the_event_id_with_it()
    {
        var (feed, realtime) = await EmitAsync(
            DeviceEventTypeTokens.CameraObjectDetected,
            new DeviceEventPayload(ObjectClass: "person", Zone: "driveway", Confidence: 92.0)
            {
                EventId = "1755031234.567-abcd",
            });

        feed.Should().NotBeNull();
        feed!.Payload.Confidence.Should().BeNull();
        feed.EventId.Should().Be("1755031234.567-abcd",
            "the automation feed and the dedup key are built from this payload");
        realtime.Should().NotBeNull();
        realtime!.Payload.EventId.Should().Be("1755031234.567-abcd");
    }

    [Theory]
    [InlineData(0.88)]
    [InlineData(92.0)]
    public async Task A_padded_event_id_is_trimmed_before_any_consumer_sees_it(double confidence)
    {
        var (feed, realtime) = await EmitAsync(
            DeviceEventTypeTokens.CameraObjectDetected,
            new DeviceEventPayload(ObjectClass: "person", Zone: "driveway", Confidence: confidence)
            {
                EventId = "  1755031234.567-abcd  ",
            });

        feed.Should().NotBeNull();
        feed!.EventId.Should().Be("1755031234.567-abcd");
        realtime.Should().NotBeNull();
        realtime!.Payload.EventId.Should().Be("1755031234.567-abcd");
    }

    [Fact]
    public async Task A_blank_event_id_reaches_every_consumer_as_no_event_id()
    {
        var (feed, realtime) = await EmitAsync(
            DeviceEventTypeTokens.CameraObjectDetected,
            new DeviceEventPayload(ObjectClass: "person", Zone: "driveway", Confidence: 0.88)
            {
                EventId = "   ",
            });

        feed.Should().NotBeNull();
        feed!.EventId.Should().BeNull("whitespace is not an identity, and the history row already read it as none");
        realtime.Should().NotBeNull();
        realtime!.Payload.EventId.Should().BeNull();
    }

    [Theory]
    [InlineData(0.79)]
    [InlineData(79.0)]
    public async Task A_padded_plate_is_trimmed_before_any_consumer_sees_it(double plateScore)
    {
        var (feed, realtime) = await EmitAsync(
            DeviceEventTypeTokens.CameraPlateRecognized,
            new DeviceEventPayload(Zone: "gate")
            {
                EventId = "1755012345.123456-abcdef",
                Plate = "  WX12345  ",
                PlateScore = plateScore,
            });

        feed.Should().NotBeNull();
        feed!.Payload.Plate.Should().Be("WX12345");
        realtime.Should().NotBeNull();
        realtime!.Payload.Plate.Should().Be("WX12345");
    }

    [Fact]
    public async Task A_blank_plate_reaches_every_consumer_as_no_plate()
    {
        var (feed, realtime) = await EmitAsync(
            DeviceEventTypeTokens.CameraPlateRecognized,
            new DeviceEventPayload(Zone: "gate")
            {
                EventId = "1755012345.123456-abcdef",
                Plate = "   ",
                PlateScore = 0.79,
            });

        feed.Should().NotBeNull();
        feed!.Payload.Plate.Should().BeNull("whitespace is not a registration number, and the history row already read it as none");
        realtime.Should().NotBeNull();
        realtime!.Payload.Plate.Should().BeNull();
    }

    public static TheoryData<string> BoundedPayloadMembers()
    {
        var data = new TheoryData<string>();
        foreach (var property in typeof(DeviceEventPayload)
                     .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(property => property.GetCustomAttribute<RangeAttribute>() is not null)
                     .OrderBy(property => property.Name, StringComparer.Ordinal))
        {
            data.Add(property.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BoundedPayloadMembers))]
    public async Task Every_bounded_payload_member_is_policed_at_the_ingest_boundary(string memberName)
    {
        var member = typeof(DeviceEventPayload).GetProperty(memberName, BindingFlags.Public | BindingFlags.Instance)!;
        var payload = new DeviceEventPayload(ObjectClass: "car", Zone: "gate");

        member.SetValue(payload, 92.0);

        var (feed, realtime) = await EmitAsync(DeviceEventTypeTokens.CameraPlateRecognized, payload);

        feed.Should().NotBeNull();
        member.GetValue(feed!.Payload).Should().BeNull(
            $"{memberName} declares a 0..1 bound, so 92 must be dropped at ingest rather than reach a consumer that believes it");
        realtime.Should().NotBeNull();
        member.GetValue(realtime!.Payload).Should().BeNull();
    }

    [Fact]
    public async Task A_null_confidence_stays_null()
    {
        var (feed, realtime) = await EmitDetectionAsync(null);

        feed.Should().NotBeNull();
        feed!.Payload.Confidence.Should().BeNull();
        feed.Payload.ObjectClass.Should().Be("person");
        realtime.Should().NotBeNull();
        realtime!.Payload.Confidence.Should().BeNull();
    }

    [Theory]
    [InlineData(79.0)]
    [InlineData(100.0)]
    [InlineData(1.0000001)]
    [InlineData(-0.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task An_out_of_range_plate_score_is_dropped_but_the_plate_still_arrives(double plateScore)
    {
        var (feed, realtime) = await EmitPlateAsync(plateScore);

        feed.Should().NotBeNull();
        feed!.Payload.PlateScore.Should().BeNull(
            "a score outside 0..1 tells us the reader is miscalibrated, so the number must not be believed");
        realtime.Should().NotBeNull();
        realtime!.Payload.PlateScore.Should().BeNull();

        feed.EventType.Should().Be(DeviceEventTypeTokens.CameraPlateRecognized);
        feed.Payload.Plate.Should().Be("WX12345");
        feed.Payload.EventId.Should().Be("1755012345.123456-abcdef");
        realtime.Payload.Plate.Should().Be("WX12345");
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.79)]
    [InlineData(1.0)]
    public async Task An_in_range_plate_score_reaches_every_consumer_untouched(double plateScore)
    {
        var (feed, realtime) = await EmitPlateAsync(plateScore);

        feed.Should().NotBeNull();
        feed!.Payload.PlateScore.Should().Be(plateScore);
        realtime.Should().NotBeNull();
        realtime!.Payload.PlateScore.Should().Be(plateScore);
    }

    [Fact]
    public async Task A_null_plate_score_stays_null()
    {
        var (feed, _) = await EmitPlateAsync(null);

        feed.Should().NotBeNull();
        feed!.Payload.PlateScore.Should().BeNull();
        feed.Payload.Plate.Should().Be("WX12345", "no score reported is not the same as no plate read");
    }

    [Fact]
    public async Task Two_out_of_range_members_on_one_event_are_both_dropped()
    {
        var (feed, _) = await EmitAsync(
            DeviceEventTypeTokens.CameraPlateRecognized,
            new DeviceEventPayload(ObjectClass: "car", Zone: "gate", Confidence: 88.0)
            {
                Plate = "WX12345",
                PlateScore = 79.0,
            });

        feed.Should().NotBeNull();
        feed!.Payload.Confidence.Should().BeNull();
        feed.Payload.PlateScore.Should().BeNull();
        feed.Payload.Plate.Should().Be("WX12345");
        feed.Payload.ObjectClass.Should().Be("car");
    }

    [Theory]
    [InlineData("  bark  ")]
    [InlineData("bark\n")]
    public async Task A_padded_sound_class_is_trimmed_before_any_consumer_sees_it(string soundClass)
    {
        var (feed, realtime) = await EmitAsync(
            DeviceEventTypeTokens.CameraSoundDetected,
            new DeviceEventPayload(Confidence: 0.64) { SoundClass = soundClass });

        feed.Should().NotBeNull();
        feed!.Payload.SoundClass.Should().Be("bark",
            "a padded label would miss an equality gate while the history row read it clean");
        realtime.Should().NotBeNull();
        realtime!.Payload.SoundClass.Should().Be("bark");
    }

    [Fact]
    public async Task A_heard_sound_never_arrives_as_something_seen()
    {
        var (feed, _) = await EmitAsync(
            DeviceEventTypeTokens.CameraSoundDetected,
            new DeviceEventPayload() { SoundClass = "bark" });

        feed.Should().NotBeNull();
        feed!.Payload.SoundClass.Should().Be("bark");
        feed.Payload.ObjectClass.Should().BeNull();
    }
}
