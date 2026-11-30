using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public class CameraObjectDetectedTriggerPluginTests
{
    private readonly CapturingLogger<CameraObjectDetectedTriggerPlugin> _logger = new();
    private readonly ILogger<InfrastructureDeviceEventFeed> _feedLogger =
        Substitute.For<ILogger<InfrastructureDeviceEventFeed>>();
    private readonly InfrastructureDeviceEventFeed _feed;
    private readonly Guid _deviceId = Guid.NewGuid();
    private readonly List<IReadOnlyDictionary<string, object?>?> _fires = [];
    private readonly List<string?> _keys = [];

    public CameraObjectDetectedTriggerPluginTests()
    {
        _feed = new InfrastructureDeviceEventFeed(_feedLogger);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings => _warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }

    private TriggerContext Context => new(Guid.NewGuid(), (fireKey, payload, ct) =>
    {
        _keys.Add(fireKey);
        _fires.Add(payload);
        return Task.CompletedTask;
    });

    private Dictionary<string, string> Config(
        string? triggerId = null,
        string? objectClass = null,
        string? zone = null,
        string? minConfidence = null,
        string? cooldownSeconds = null)
    {
        var config = new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString() };
        if (triggerId is not null) config[TriggerSyncRunner.ReservedTriggerIdKey] = triggerId;
        if (objectClass is not null) config["objectClass"] = objectClass;
        if (zone is not null) config["zone"] = zone;
        if (minConfidence is not null) config["minConfidence"] = minConfidence;
        if (cooldownSeconds is not null) config["cooldownSeconds"] = cooldownSeconds;
        return config;
    }

    private CameraObjectDetectedTriggerPlugin MakePlugin(
        Dictionary<string, string> config,
        FakeCooldownGate? gate = null,
        InfrastructureDeviceEventFeed? feed = null)
        => new(feed ?? _feed, config, gate ?? new FakeCooldownGate(), _logger);

    private DeviceEventSnapshot Detection(
        Guid? deviceId = null,
        string eventType = DeviceEventTypeTokens.CameraObjectDetected,
        string? objectClass = "person",
        string? zone = "driveway",
        double? confidence = 0.91,
        string? eventId = "1755000000.123456-9f2c1a")
        => new(
            deviceId ?? _deviceId,
            eventType,
            new DeviceEventPayload(ObjectClass: objectClass, Zone: zone, Confidence: confidence)
            {
                EventId = eventId,
            },
            DateTimeOffset.UtcNow);

    [Fact]
    public async Task Fires_on_a_detection_from_the_bound_camera()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_detection_without_an_observed_at_fires_a_payload_named_key_and_one_with_it_does_not()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);
        await _feed.PublishAsync(Detection() with { ObservedAtUtc = DateTimeOffset.UtcNow }, CancellationToken.None);

        _keys.Should().HaveCount(2);
        FireDedupKey.IsPayloadNamed(_keys[0]).Should().BeTrue("without an observed-at the key names only the payload");
        FireDedupKey.IsPayloadNamed(_keys[1]).Should().BeFalse("the device-reported observed-at names the occurrence");
    }

    [Fact]
    public async Task Ignores_a_detection_from_another_camera()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(deviceId: Guid.NewGuid()), CancellationToken.None);

        _fires.Should().BeEmpty(
            because: "one trigger is bound to one camera — that is what makes 'open WHICH gate' answerable");
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraDoorbellPressed)]
    [InlineData(DeviceEventTypeTokens.CameraZoneStopped)]
    [InlineData(DeviceEventTypeTokens.ButtonSingleClick)]
    public async Task Ignores_every_event_from_this_camera_that_is_not_a_detection(string eventType)
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(eventType: eventType), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task Does_not_fire_after_being_stopped()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);
        await plugin.StopAsync(CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Theory]
    [InlineData("person", "person", 1)]
    [InlineData("Person", "person", 1)]
    [InlineData("person", "car", 0)]
    public async Task Filters_on_object_class_ignoring_case(string configured, string reported, int expected)
    {
        var plugin = MakePlugin(Config(objectClass: configured));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(objectClass: reported), CancellationToken.None);

        _fires.Should().HaveCount(expected);
    }

    [Fact]
    public async Task An_empty_object_class_fires_on_anything_the_camera_recognises()
    {
        var plugin = MakePlugin(Config(objectClass: "   "));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(objectClass: "raccoon"), CancellationToken.None);

        _fires.Should().HaveCount(1, because: "empty means do not filter, exactly as eventType does today");
    }

    [Fact]
    public async Task Filters_on_the_zone_the_camera_reported()
    {
        var plugin = MakePlugin(Config(zone: "driveway"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(zone: "driveway"), CancellationToken.None);
        await _feed.PublishAsync(Detection(zone: "porch"), CancellationToken.None);

        _fires.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_zone_filter_matches_only_the_one_zone_the_camera_reported()
    {
        var plugin = MakePlugin(Config(zone: "driveway"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(zone: "porch"), CancellationToken.None);

        _fires.Should().BeEmpty(
            because: "the canonical zone is the FIRST zone the camera reported, which the field's own "
                + "description says out loud");
    }

    [Fact]
    public async Task A_zoneless_camera_never_matches_a_zone_filter()
    {
        var plugin = MakePlugin(Config(zone: "driveway"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(zone: null), CancellationToken.None);

        _fires.Should().BeEmpty(because: "no zone reported is not the same as the zone being watched");
    }

    [Theory]
    [InlineData("0.75", 0.91, 1)]
    [InlineData("0.75", 0.60, 0)]
    [InlineData("0.75", null, 1)]
    public async Task Filters_on_the_confidence_floor(string floor, double? reported, int expected)
    {
        var plugin = MakePlugin(Config(minConfidence: floor));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(confidence: reported), CancellationToken.None);

        _fires.Should().HaveCount(expected,
            because: "a camera that reports no confidence must not be silenced by a floor — the same "
                + "pass-through the button-index filter already uses when the payload carries no index");
    }

    [Fact]
    public async Task The_confidence_floor_is_read_invariantly()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("pl-PL");
        try
        {
            var plugin = MakePlugin(Config(minConfidence: "0.75"));
            await plugin.StartAsync(Context, CancellationToken.None);

            await _feed.PublishAsync(Detection(confidence: 0.8), CancellationToken.None);
            await _feed.PublishAsync(Detection(confidence: 0.7), CancellationToken.None);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        _fires.Should().HaveCount(1,
            because: "pl-PL writes the decimal separator as a comma, so a floor parsed with the ambient "
                + "culture either does not parse at all or reads as seventy-five — either way the operator's "
                + "filter stops meaning what they typed");
    }

    [Fact]
    public async Task An_unparsable_confidence_floor_admits_everything_and_says_so()
    {
        var triggerId = Guid.NewGuid();
        var plugin = MakePlugin(Config(triggerId.ToString(), minConfidence: "0,75"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(confidence: 0.10), CancellationToken.None);

        _fires.Should().HaveCount(1, because: "degrading open is the posture; degrading SILENTLY is the defect");
        var warning = _logger.Warnings.Should().ContainSingle().Subject;
        warning.Should().Contain("0,75").And.Contain(triggerId.ToString()).And.Contain(_deviceId.ToString(),
            because: "an operator cannot repair a trigger the message does not name");
        warning.Should().Contain("every detection passes",
            because: "'could not parse' does not tell anyone their camera is now unfiltered");
    }

    [Theory]
    [InlineData("75")]
    [InlineData("100")]
    [InlineData("1.5")]
    [InlineData("Infinity")]
    public async Task An_out_of_range_confidence_floor_admits_everything_and_says_so(string configured)
    {
        var triggerId = Guid.NewGuid();
        var plugin = MakePlugin(Config(triggerId.ToString(), minConfidence: configured));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(confidence: 0.10), CancellationToken.None);

        _fires.Should().HaveCount(1,
            because: "a clause we cannot honour must not be honoured badly — a silently dead camera is the "
                + "worst outcome this trigger has, so an unusable floor is dropped, not applied");
        var warning = _logger.Warnings.Should().ContainSingle().Subject;
        warning.Should().Contain(configured).And.Contain(triggerId.ToString()).And.Contain(_deviceId.ToString());
        warning.Should().Contain("every detection passes").And.Contain("0.75",
            because: "an operator who wrote 75 needs to be told the scale runs 0 to 1, not just that they "
                + "were wrong");
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("-Infinity")]
    [InlineData("-1")]
    public async Task A_floor_the_camera_could_never_report_is_refused_even_though_it_would_admit_anyway(
        string configured)
    {
        var plugin = MakePlugin(Config(Guid.NewGuid().ToString(), minConfidence: configured));
        await plugin.StartAsync(Context, CancellationToken.None);

        _logger.Warnings.Should().ContainSingle().Which.Should().Contain(configured,
            because: "TryParse accepts NaN and the infinities, so a floor can be 'valid' and still be nonsense");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("0.5")]
    [InlineData("0.75")]
    public async Task A_floor_that_is_absent_or_usable_warns_about_nothing(string? configured)
    {
        var plugin = MakePlugin(Config(Guid.NewGuid().ToString(), minConfidence: configured));
        await plugin.StartAsync(Context, CancellationToken.None);

        _logger.Warnings.Should().BeEmpty(
            because: "a warning on every armed trigger is a warning nobody reads by the time one matters");
    }

    [Theory]
    [InlineData("0", 0.0, 1)]
    [InlineData("1", 1.0, 1)]
    [InlineData("1", 0.99, 0)]
    public async Task The_boundary_floors_are_kept_and_still_filter(
        string configured, double reported, int expected)
    {
        var plugin = MakePlugin(Config(minConfidence: configured));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(confidence: reported), CancellationToken.None);

        _fires.Should().HaveCount(expected,
            because: "0 and 1 are the ends of the range the cameras report, not values outside it");
    }

    [Theory]
    [InlineData(" person ", "driveway")]
    [InlineData("person", " driveway ")]
    public async Task A_padded_class_or_zone_from_the_camera_still_matches_the_filter(
        string reportedClass, string reportedZone)
    {
        var plugin = MakePlugin(Config(objectClass: "person", zone: "driveway"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(
            Detection(objectClass: reportedClass, zone: reportedZone), CancellationToken.None);

        _fires.Should().HaveCount(1,
            because: "whitespace a camera happened to send is not a different zone or a different animal");
    }

    [Fact]
    public async Task Trimming_the_filter_does_not_rewrite_what_the_camera_reported()
    {
        var plugin = MakePlugin(Config(zone: "driveway"));
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(zone: " driveway "), CancellationToken.None);

        _fires.Single()!["zone"].Should().Be(" driveway ");
    }

    [Fact]
    public async Task The_envelope_carries_the_detection()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);

        var envelope = _fires.Single();
        envelope.Should().NotBeNull();
        envelope!["deviceId"].Should().Be(_deviceId.ToString());
        envelope["eventType"].Should().Be(DeviceEventTypeTokens.CameraObjectDetected);
        envelope["eventId"].Should().Be("1755000000.123456-9f2c1a");
        envelope["objectClass"].Should().Be("person");
        envelope["zone"].Should().Be("driveway");
        envelope["confidence"].Should().Be(0.91);
    }

    [Fact]
    public async Task The_envelope_never_carries_the_reserved_keys()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Single().Should().NotContainKey("id").And.NotContainKey("firedAt");
    }

    [Fact]
    public async Task An_absent_detail_reaches_the_envelope_as_a_null_rather_than_as_a_missing_key()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(
            Detection(zone: null, confidence: null, eventId: null), CancellationToken.None);

        var envelope = _fires.Single()!;
        envelope.Should().ContainKey("zone").And.ContainKey("confidence").And.ContainKey("eventId");
        envelope["zone"].Should().BeNull();
        envelope["confidence"].Should().BeNull();
        envelope["eventId"].Should().BeNull();
    }

    [Fact]
    public async Task What_the_factory_declares_is_exactly_what_a_fire_carries()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Single()!.Keys.Should().BeEquivalentTo(
            Factory().FirePayloadSchema.Select(f => f.Name),
            because: "the declared leaves are what the expression editor offers before anything has fired, so "
                + "a leaf nobody sends and a key nobody declared are both defects the declaration must catch");
    }

    [Fact]
    public async Task Two_armed_replicas_and_one_physical_event_produce_one_fire()
    {
        var gate = new FakeCooldownGate();
        var triggerId = Guid.NewGuid().ToString();
        var replicaA = new InfrastructureDeviceEventFeed(_feedLogger);
        var replicaB = new InfrastructureDeviceEventFeed(_feedLogger);

        var pluginA = MakePlugin(Config(triggerId, cooldownSeconds: "30"), gate, replicaA);
        var pluginB = MakePlugin(Config(triggerId, cooldownSeconds: "30"), gate, replicaB);
        await pluginA.StartAsync(Context, CancellationToken.None);
        await pluginB.StartAsync(Context, CancellationToken.None);

        var detection = Detection();
        await replicaA.PublishAsync(detection, CancellationToken.None);
        await replicaB.PublishAsync(detection, CancellationToken.None);

        _fires.Should().HaveCount(1, because: "the cooldown claim is cluster-wide, not per replica");
        gate.ClaimedKeys.Should().HaveCount(1);
    }

    [Fact]
    public async Task The_cooldown_survives_the_trigger_object_being_recreated()
    {
        var gate = new FakeCooldownGate();
        var triggerId = Guid.NewGuid().ToString();

        var first = MakePlugin(Config(triggerId, cooldownSeconds: "300"), gate);
        await first.StartAsync(Context, CancellationToken.None);
        await _feed.PublishAsync(Detection(), CancellationToken.None);
        await first.StopAsync(CancellationToken.None);
        await first.DisposeAsync();

        var second = MakePlugin(Config(triggerId, minConfidence: "0.5", cooldownSeconds: "300"), gate);
        await second.StartAsync(Context, CancellationToken.None);
        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Should().HaveCount(1,
            because: "the claim is keyed by the trigger ROW id, which the edit did not change — keying on the "
                + "configuration would have reset the window on the very edit the cooldown is supposed to "
                + "survive");
    }

    [Fact]
    public async Task A_detection_after_the_window_has_elapsed_fires_again()
    {
        var gate = new FakeCooldownGate();
        var plugin = MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: "30"), gate);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);
        gate.ExpireEverything();
        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Should().HaveCount(2, because: "the TTL is the window — no cleanup, no clock");
    }

    [Fact]
    public async Task A_different_object_class_or_zone_has_its_own_window()
    {
        var gate = new FakeCooldownGate();
        var plugin = MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: "300"), gate);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(objectClass: "person", zone: "driveway"), CancellationToken.None);
        await _feed.PublishAsync(Detection(objectClass: "car", zone: "driveway"), CancellationToken.None);
        await _feed.PublishAsync(Detection(objectClass: "person", zone: "porch"), CancellationToken.None);

        _fires.Should().HaveCount(3,
            because: "the key folds in the DETECTION's class and zone, so a car pulling up is not silenced "
                + "by the person who walked past a second earlier");
        gate.ClaimedKeys.Should().HaveCount(3);
    }

    [Fact]
    public async Task Two_triggers_on_one_camera_do_not_share_a_window()
    {
        var gate = new FakeCooldownGate();
        var kitchen = MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: "300"), gate);
        var hallway = MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: "300"), gate);
        await kitchen.StartAsync(Context, CancellationToken.None);
        await hallway.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Should().HaveCount(2,
            because: "the key namespace is per trigger ROW — two operators watching one camera must not "
                + "silence each other, which is why the cooldown does not reuse the fire-dedup namespace");
    }

    [Fact]
    public async Task Without_a_cooldown_the_gate_is_never_consulted()
    {
        var gate = new FakeCooldownGate();
        var plugin = MakePlugin(Config(Guid.NewGuid().ToString()), gate);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);
        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Should().HaveCount(2);
        gate.ClaimedKeys.Should().BeEmpty(
            because: "an unconfigured cooldown must not cost a Redis round trip per detection");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("not a number")]
    public async Task An_absent_or_unusable_cooldown_reads_as_no_cooldown(string configured)
    {
        var gate = new FakeCooldownGate();
        var plugin = MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: configured), gate);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);
        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    public async Task A_cooldown_with_no_usable_trigger_id_degrades_open(string? triggerId)
    {
        var gate = new FakeCooldownGate();
        var plugin = MakePlugin(Config(triggerId: triggerId, cooldownSeconds: "300"), gate);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Detection(), CancellationToken.None);
        await _feed.PublishAsync(Detection(), CancellationToken.None);

        _fires.Should().HaveCount(2);
        gate.ClaimedKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task A_shutdown_that_cancels_the_claim_stops_the_fire_instead_of_forcing_one()
    {
        var feed = Substitute.For<IDeviceEventFeed>();
        Func<DeviceEventSnapshot, CancellationToken, Task>? handler = null;
        feed.When(f => f.Subscribe(Arg.Any<Func<DeviceEventSnapshot, CancellationToken, Task>>()))
            .Do(call => handler = call.Arg<Func<DeviceEventSnapshot, CancellationToken, Task>>());

        var plugin = new CameraObjectDetectedTriggerPlugin(
            feed, Config(Guid.NewGuid().ToString(), cooldownSeconds: "300"), new FakeCooldownGate(), _logger);
        await plugin.StartAsync(Context, CancellationToken.None);
        handler.Should().NotBeNull();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var fire = async () => await handler!(Detection(), cts.Token);

        await fire.Should().ThrowAsync<OperationCanceledException>();
        _fires.Should().BeEmpty();
    }

    private static CameraObjectDetectedTriggerPluginFactory Factory()
        => new(Substitute.For<IDeviceEventFeed>(), new FakeCooldownGate());

    [Fact]
    public void The_trigger_type_id_and_display_name_are_the_ones_the_design_names()
    {
        Factory().TriggerTypeId.Should().Be("CameraObjectDetected");
        Factory().DisplayName.Should().Be("Camera — object detected");
    }

    [Fact]
    public void The_camera_is_the_only_required_field()
    {
        var required = Factory().ConfigurationSchema.Where(f => f.Required).Select(f => f.Name);

        required.Should().BeEquivalentTo(["deviceId"],
            because: "everything else is 'empty means do not filter', exactly like today's eventType");
    }

    [Fact]
    public void The_configuration_schema_is_exactly_the_five_fields_of_the_design()
    {
        Factory().ConfigurationSchema.Select(f => f.Name).Should().BeEquivalentTo(
            ["deviceId", "objectClass", "zone", "minConfidence", "cooldownSeconds"]);
    }

    [Fact]
    public void The_fire_payload_schema_is_the_envelope_the_design_names()
    {
        Factory().FirePayloadSchema.Select(f => f.Name).Should().BeEquivalentTo(
            ["deviceId", "eventType", "eventId", "objectClass", "zone", "confidence"]);
    }

    [Fact]
    public void The_camera_object_trigger_type_is_registered_with_the_built_ins()
    {
        var plugins = new BuiltInAutomationPlugins(
            Substitute.For<IDeviceStateFeed>(),
            Substitute.For<IDeviceEventFeed>(),
            new Lazy<IUserLocationFeed>(Substitute.For<IUserLocationFeed>()),
            Substitute.For<IWebhookTriggerService>(),
            Substitute.For<IServiceScopeFactory>(),
            new Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider(),
            Substitute.For<ILoggerFactory>(),
            Substitute.For<ISystemClock>(),
            Options.Create(new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()),
            new Lazy<ICooldownGate>(Substitute.For<ICooldownGate>()));

        plugins.GetTriggerPluginFactories().Select(f => f.TriggerTypeId)
            .Should().Contain("CameraObjectDetected");
    }
}
