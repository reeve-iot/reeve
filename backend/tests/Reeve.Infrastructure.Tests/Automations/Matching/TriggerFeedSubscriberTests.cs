using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Matching;

public sealed class TriggerFeedSubscriberTests
{
    private const string Motion = "sensor.motionDetected";

    private static readonly DateTimeOffset Now = new(2026, 11, 7, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid Watched = Guid.NewGuid();
    private static readonly string MotionTrigger =
        $$"""{"deviceId":"{{Watched}}","canonicalCapabilityKey":"{{Motion}}","toValue":"true"}""";

    private readonly InfrastructureDeviceStateFeed _states = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
    private readonly InfrastructureDeviceEventFeed _events = new(NullLogger<InfrastructureDeviceEventFeed>.Instance);
    private readonly AutomationView _view = new();
    private readonly AutomationFreshnessOptions _freshness = new() { StaleTtlSeconds = 120 };
    private readonly List<AutomationFire> _fires = [];
    private readonly TriggerFeedSubscriber _subscriber;

    public TriggerFeedSubscriberTests()
    {
        var fires = Substitute.For<IAutomationFires>();
        fires.When(service => service.Enqueue(Arg.Any<AutomationFire>())).Do(call => _fires.Add(call.Arg<AutomationFire>()));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        _subscriber = new TriggerFeedSubscriber(
            _states, _events, new AutomationTriggerIndexes(_view, NullLogger<AutomationTriggerIndex>.Instance), fires, clock,
            Options.Create(_freshness), Options.Create(new TelemetryIngestOptions()), NullLogger<TriggerFeedSubscriber>.Instance);
    }

    [Fact]
    public async Task A_device_edge_becomes_one_fire_of_the_matched_trigger()
    {
        await StartAsync((BuiltInTriggerTypes.StateChange, MotionTrigger));

        await ReportMotionAsync(previous: "false", current: "true");

        var row = _view.State!.EnabledTriggers[0];
        _fires.Should().Equal(new AutomationFire(
            row.AutomationId, row.Id, row.TriggerTypeId, row.ConfigurationJson, Now, Payload: null, FiringDeviceId: Watched, Interval: null));
    }

    [Fact]
    public async Task A_report_of_another_device_fires_nothing()
    {
        await StartAsync((BuiltInTriggerTypes.StateChange, MotionTrigger));

        await ReportMotionAsync("false", "true", deviceId: Guid.NewGuid());

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_trigger_that_matches_one_report_fires()
    {
        await StartAsync((BuiltInTriggerTypes.StateChange, MotionTrigger), (BuiltInTriggerTypes.StateChange, MotionTrigger));

        await ReportMotionAsync("false", "true");

        _fires.Select(fire => fire.TriggerId).Should().Equal(_view.State!.EnabledTriggers.Select(row => row.Id));
    }

    [Theory]
    [InlineData(120, -300, 0)]
    [InlineData(120, -10, 1)]
    [InlineData(120, null, 1)]
    [InlineData(120, 600, 1)]
    [InlineData(0, -86400, 1)]
    public async Task A_state_observed_longer_ago_than_the_limit_fires_nothing(int limitSeconds, int? observedSecondsFromNow, int fires)
    {
        _freshness.StaleTtlSeconds = limitSeconds;
        await StartAsync((BuiltInTriggerTypes.StateChange, MotionTrigger));

        await ReportMotionAsync("false", "true", observedAt: observedSecondsFromNow is { } offset ? Now.AddSeconds(offset) : null);

        _fires.Should().HaveCount(fires);
    }

    [Fact]
    public async Task A_helper_change_fires_without_a_firing_device()
    {
        await StartAsync(
            (BuiltInTriggerTypes.StateChange, $$"""{"helperId":"{{Watched}}","toValue":"true"}"""),
            (BuiltInTriggerTypes.StateChange, MotionTrigger));

        await HelperEventState.EmitChangeAsync(_states, Watched, "guests", null, "false", "true", Now, null, CancellationToken.None);

        var fire = _fires.Should().ContainSingle().Subject;
        fire.TriggerId.Should().Be(_view.State!.EnabledTriggers[0].Id);
        fire.OccurredAtUtc.Should().Be(Now);
        fire.FiringDeviceId.Should().BeNull();
    }

    [Theory]
    [InlineData(120, -300, 0)]
    [InlineData(120, -10, 1)]
    [InlineData(120, null, 1)]
    [InlineData(0, -86400, 1)]
    public async Task A_helper_change_that_comes_from_a_late_report_fires_nothing(int limitSeconds, int? reportSecondsFromNow, int fires)
    {
        _freshness.StaleTtlSeconds = limitSeconds;
        await StartAsync((BuiltInTriggerTypes.StateChange, $$"""{"helperId":"{{Watched}}","toValue":"true"}"""));

        await HelperEventState.EmitChangeAsync(
            _states, Watched, "guests", null, "false", "true", Now,
            reportSecondsFromNow is { } offset ? Now.AddSeconds(offset) : null, CancellationToken.None);

        _fires.Should().HaveCount(fires);
    }

    [Fact]
    public async Task A_device_report_fires_no_helper_trigger()
    {
        await StartAsync((BuiltInTriggerTypes.StateChange, $$"""{"helperId":"{{Watched}}","toValue":"true"}"""));

        await ReportMotionAsync("false", "true");

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task A_camera_event_fires_with_its_payload_and_interval()
    {
        await StartAsync((BuiltInTriggerTypes.CameraMotion, $$"""{"deviceId":"{{Watched}}","cooldownSeconds":60}"""));

        await _events.PublishAsync(
            new DeviceEventSnapshot(Watched, DeviceEventTypeTokens.CameraMotionStarted, new DeviceEventPayload { EventId = "stretch-1" }, Now),
            CancellationToken.None);

        var fire = _fires.Should().ContainSingle().Subject;
        fire.OccurredAtUtc.Should().Be(Now);
        fire.FiringDeviceId.Should().Be(Watched);
        fire.Payload.Should().Contain("stretchId", "stretch-1");
        fire.Interval!.Length.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task A_trigger_changed_in_the_configuration_is_matched_as_it_is_now()
    {
        await StartAsync((BuiltInTriggerTypes.StateChange, MotionTrigger));
        _view.State = AutomationView.StateOf(
            (BuiltInTriggerTypes.StateChange, MotionTrigger.Replace("\"true\"", "\"false\"", StringComparison.Ordinal)));

        await ReportMotionAsync("false", "true");
        await ReportMotionAsync("true", "false");

        _fires.Should().ContainSingle().Which.TriggerId.Should().Be(_view.State.EnabledTriggers[0].Id);
    }

    [Fact]
    public async Task Nothing_fires_before_the_automations_are_loaded_or_after_the_stop()
    {
        await _subscriber.StartAsync(CancellationToken.None);
        await ReportMotionAsync("false", "true");

        _view.State = AutomationView.StateOf(
            (BuiltInTriggerTypes.StateChange, MotionTrigger), (BuiltInTriggerTypes.DeviceEvent, $$"""{"deviceId":"{{Watched}}"}"""));
        await _subscriber.StopAsync(CancellationToken.None);
        await ReportMotionAsync("false", "true");
        await _events.PublishAsync(
            new DeviceEventSnapshot(Watched, DeviceEventTypeTokens.ButtonHold, new DeviceEventPayload(), Now), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    private Task StartAsync(params (string TypeId, string ConfigurationJson)[] triggers)
    {
        _view.State = AutomationView.StateOf(triggers);
        return _subscriber.StartAsync(CancellationToken.None);
    }

    private Task ReportMotionAsync(string previous, string current, Guid? deviceId = null, DateTimeOffset? observedAt = null) =>
        _states.PublishAsync(
            new DeviceStateSnapshot(deviceId ?? Watched, "ext", "{}", Now, SourceTimestampUtc: observedAt)
            {
                CanonicalState = new Dictionary<string, string?> { [Motion] = current },
            },
            new DeviceStateWrite(Guid.NewGuid(), 2, key => key == Motion ? (true, previous) : (false, null)),
            CancellationToken.None);
}
