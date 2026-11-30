using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public class CameraSoundDetectedTriggerPluginTests
{
    private readonly ILogger<InfrastructureDeviceEventFeed> _feedLogger =
        Substitute.For<ILogger<InfrastructureDeviceEventFeed>>();
    private readonly InfrastructureDeviceEventFeed _feed;
    private readonly Guid _deviceId = Guid.NewGuid();
    private readonly List<IReadOnlyDictionary<string, object?>?> _fires = [];
    private readonly List<string?> _keys = [];

    public CameraSoundDetectedTriggerPluginTests()
    {
        _feed = new InfrastructureDeviceEventFeed(_feedLogger);
    }

    private TriggerContext Context => new(Guid.NewGuid(), (fireKey, payload, _) =>
    {
        _keys.Add(fireKey);
        _fires.Add(payload);
        return Task.CompletedTask;
    });

    private Dictionary<string, string> Config(
        string? triggerId = null, string? soundClass = null, string? cooldownSeconds = null)
    {
        var config = new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString() };
        if (triggerId is not null) config[TriggerSyncRunner.ReservedTriggerIdKey] = triggerId;
        if (soundClass is not null) config["soundClass"] = soundClass;
        if (cooldownSeconds is not null) config["cooldownSeconds"] = cooldownSeconds;
        return config;
    }

    private CameraSoundDetectedTriggerPlugin MakePlugin(
        Dictionary<string, string> config,
        FakeCooldownGate? gate = null,
        InfrastructureDeviceEventFeed? feed = null)
        => new(feed ?? _feed, config, gate ?? new FakeCooldownGate());

    private DeviceEventSnapshot Sound(
        string? soundClass = "crying",
        Guid? deviceId = null,
        string eventType = DeviceEventTypeTokens.CameraSoundDetected,
        string? eventId = "1758550000.1-audio")
        => new(
            deviceId ?? _deviceId,
            eventType,
            new DeviceEventPayload(Confidence: 0.8) { SoundClass = soundClass, EventId = eventId },
            DateTimeOffset.UtcNow);

    [Fact]
    public async Task Fires_on_a_sound_from_the_bound_camera()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(), CancellationToken.None);

        _fires.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_sound_without_an_observed_at_fires_a_payload_named_key_and_one_with_it_does_not()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(), CancellationToken.None);
        await _feed.PublishAsync(Sound() with { ObservedAtUtc = DateTimeOffset.UtcNow }, CancellationToken.None);

        _keys.Should().HaveCount(2);
        FireDedupKey.IsPayloadNamed(_keys[0]).Should().BeTrue("without an observed-at the key names only the payload");
        FireDedupKey.IsPayloadNamed(_keys[1]).Should().BeFalse("the device-reported observed-at names the occurrence");
    }

    [Fact]
    public async Task Ignores_a_sound_from_another_camera()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(deviceId: Guid.NewGuid()), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraObjectDetected)]
    [InlineData(DeviceEventTypeTokens.CameraDoorbellPressed)]
    [InlineData(DeviceEventTypeTokens.ButtonSingleClick)]
    public async Task Ignores_every_event_from_this_camera_that_is_not_a_sound(string eventType)
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(eventType: eventType), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task Does_not_fire_after_being_stopped()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);
        await plugin.StopAsync(CancellationToken.None);

        await _feed.PublishAsync(Sound(), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task A_crying_filter_fires_on_crying_and_not_on_a_bark_or_a_meow()
    {
        await MakePlugin(Config(soundClass: "crying")).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound("crying"), CancellationToken.None);
        await _feed.PublishAsync(Sound("bark"), CancellationToken.None);
        await _feed.PublishAsync(Sound("meow"), CancellationToken.None);

        _fires.Should().ContainSingle().Which!["soundClass"].Should().Be("crying");
    }

    [Theory]
    [InlineData("Crying", "crying")]
    [InlineData("crying", "CRYING")]
    [InlineData("crying", " crying ")]
    public async Task The_filter_ignores_case_and_padding_on_both_sides(string configured, string reported)
    {
        await MakePlugin(Config(soundClass: configured)).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(reported), CancellationToken.None);

        _fires.Should().HaveCount(1);
    }

    [Theory]
    [InlineData("crying, scream")]
    [InlineData("crying,scream\nbaby")]
    [InlineData(" scream ,, crying ")]
    public async Task A_list_fires_on_each_sound_it_names_and_on_nothing_else(string configured)
    {
        await MakePlugin(Config(soundClass: configured)).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound("crying"), CancellationToken.None);
        await _feed.PublishAsync(Sound("scream"), CancellationToken.None);
        await _feed.PublishAsync(Sound("bark"), CancellationToken.None);

        _fires.Select(f => f!["soundClass"]).Should().Equal("crying", "scream");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ")]
    public async Task An_empty_filter_fires_on_every_sound(string? configured)
    {
        await MakePlugin(Config(soundClass: configured)).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound("bark"), CancellationToken.None);
        await _feed.PublishAsync(Sound(soundClass: null), CancellationToken.None);

        _fires.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task An_unnamed_sound_never_matches_a_filter(string? reported)
    {
        await MakePlugin(Config(soundClass: "crying")).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(reported), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task The_envelope_carries_the_sound_as_the_camera_reported_it()
    {
        await MakePlugin(Config(soundClass: "crying")).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(" Crying "), CancellationToken.None);

        var envelope = _fires.Single()!;
        envelope["deviceId"].Should().Be(_deviceId.ToString());
        envelope["eventType"].Should().Be(DeviceEventTypeTokens.CameraSoundDetected);
        envelope["eventId"].Should().Be("1758550000.1-audio");
        envelope["soundClass"].Should().Be(" Crying ");
    }

    [Fact]
    public async Task An_absent_detail_reaches_the_envelope_as_a_null_rather_than_as_a_missing_key()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(soundClass: null, eventId: null), CancellationToken.None);

        var envelope = _fires.Single()!;
        envelope.Should().ContainKey("soundClass").WhoseValue.Should().BeNull();
        envelope.Should().ContainKey("eventId").WhoseValue.Should().BeNull();
    }

    [Fact]
    public async Task What_the_factory_declares_is_exactly_what_a_fire_carries()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(), CancellationToken.None);

        _fires.Single()!.Keys.Should().BeEquivalentTo(Factory().FirePayloadSchema.Select(f => f.Name),
            because: "the declared leaves are what the expression editor offers before anything has fired");
    }

    [Fact]
    public async Task Two_armed_replicas_and_one_physical_sound_produce_one_fire()
    {
        var gate = new FakeCooldownGate();
        var triggerId = Guid.NewGuid().ToString();
        var replicaA = new InfrastructureDeviceEventFeed(_feedLogger);
        var replicaB = new InfrastructureDeviceEventFeed(_feedLogger);
        await MakePlugin(Config(triggerId, cooldownSeconds: "30"), gate, replicaA)
            .StartAsync(Context, CancellationToken.None);
        await MakePlugin(Config(triggerId, cooldownSeconds: "30"), gate, replicaB)
            .StartAsync(Context, CancellationToken.None);

        var sound = Sound();
        await replicaA.PublishAsync(sound, CancellationToken.None);
        await replicaB.PublishAsync(sound, CancellationToken.None);

        _fires.Should().HaveCount(1, because: "the cooldown claim is cluster-wide, not per replica");
    }

    [Fact]
    public async Task A_repeat_of_the_same_sound_inside_the_window_is_dropped_until_it_elapses()
    {
        var gate = new FakeCooldownGate();
        await MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: "60"), gate)
            .StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound("crying"), CancellationToken.None);
        await _feed.PublishAsync(Sound("Crying"), CancellationToken.None);
        gate.ExpireEverything();
        await _feed.PublishAsync(Sound("crying"), CancellationToken.None);

        _fires.Should().HaveCount(2, because: "the camera's casing is not a different sound, and the TTL is the window");
    }

    [Fact]
    public async Task A_different_sound_has_its_own_window()
    {
        var gate = new FakeCooldownGate();
        await MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: "300"), gate)
            .StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound("bark"), CancellationToken.None);
        await _feed.PublishAsync(Sound("crying"), CancellationToken.None);

        _fires.Should().HaveCount(2, because: "a dog barking must not silence the baby crying after it");
    }

    [Fact]
    public async Task Two_triggers_on_one_camera_do_not_share_a_window()
    {
        var gate = new FakeCooldownGate();
        await MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: "300"), gate)
            .StartAsync(Context, CancellationToken.None);
        await MakePlugin(Config(Guid.NewGuid().ToString(), cooldownSeconds: "300"), gate)
            .StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(), CancellationToken.None);

        _fires.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_cooldown_survives_the_trigger_object_being_recreated()
    {
        var gate = new FakeCooldownGate();
        var triggerId = Guid.NewGuid().ToString();

        var first = MakePlugin(Config(triggerId, cooldownSeconds: "300"), gate);
        await first.StartAsync(Context, CancellationToken.None);
        await _feed.PublishAsync(Sound(), CancellationToken.None);
        await first.DisposeAsync();

        await MakePlugin(Config(triggerId, soundClass: "crying", cooldownSeconds: "300"), gate)
            .StartAsync(Context, CancellationToken.None);
        await _feed.PublishAsync(Sound(), CancellationToken.None);

        _fires.Should().HaveCount(1, because: "the claim is keyed by the trigger ROW, which an edit does not change");
    }

    [Theory]
    [InlineData(null, "300")]
    [InlineData("not-a-guid", "300")]
    [InlineData("11111111-1111-1111-1111-111111111111", "0")]
    [InlineData("11111111-1111-1111-1111-111111111111", "soon")]
    public async Task Without_a_usable_window_or_trigger_id_every_sound_fires_and_the_gate_is_never_asked(
        string? triggerId, string cooldownSeconds)
    {
        var gate = new FakeCooldownGate();
        await MakePlugin(Config(triggerId, cooldownSeconds: cooldownSeconds), gate)
            .StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Sound(), CancellationToken.None);
        await _feed.PublishAsync(Sound(), CancellationToken.None);

        _fires.Should().HaveCount(2);
        gate.ClaimedKeys.Should().BeEmpty();
    }

    private static CameraSoundDetectedTriggerPluginFactory Factory()
        => new(Substitute.For<IDeviceEventFeed>(), new FakeCooldownGate());

    [Fact]
    public void The_camera_is_the_only_required_field()
    {
        Factory().ConfigurationSchema.Where(f => f.Required).Select(f => f.Name)
            .Should().BeEquivalentTo(["deviceId"], because: "every other field is 'empty means do not filter'");
    }

    [Fact]
    public void The_camera_sound_trigger_type_is_registered_with_the_built_ins_and_runs_on_every_replica()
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

        var registered = plugins.GetTriggerPluginFactories()
            .Single(f => f.TriggerTypeId == Factory().TriggerTypeId);

        TriggerSyncRunner.IsFeedDrivenTriggerType(registered.TriggerTypeId).Should().BeTrue(
            because: "the device-event feed is per-replica ingest, so a leader-only arm misses other replicas' sounds");
    }
}
