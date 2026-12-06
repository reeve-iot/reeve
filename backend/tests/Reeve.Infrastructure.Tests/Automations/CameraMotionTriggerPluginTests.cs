using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public class CameraMotionTriggerPluginTests
{
    private readonly ILogger<InfrastructureDeviceEventFeed> _feedLogger =
        Substitute.For<ILogger<InfrastructureDeviceEventFeed>>();
    private readonly InfrastructureDeviceEventFeed _feed;
    private readonly Guid _deviceId = Guid.NewGuid();
    private readonly List<(string? DedupKey, IReadOnlyDictionary<string, object?>? Payload)> _fires = [];

    public CameraMotionTriggerPluginTests()
    {
        _feed = new InfrastructureDeviceEventFeed(_feedLogger);
    }

    private TriggerContext Context => new(Guid.NewGuid(), (key, payload, _) =>
    {
        _fires.Add((key, payload));
        return Task.CompletedTask;
    });

    private Dictionary<string, string> Config(
        string? edge = null, string? triggerId = null, string? cooldownSeconds = null)
    {
        var config = new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString() };
        if (edge is not null) config["edge"] = edge;
        triggerId ??= Guid.NewGuid().ToString();
        config[TriggerSyncRunner.ReservedTriggerIdKey] = triggerId;
        if (cooldownSeconds is not null) config["cooldownSeconds"] = cooldownSeconds;
        return config;
    }

    private CameraMotionTriggerPlugin MakePlugin(
        Dictionary<string, string> config,
        FakeCooldownGate? gate = null,
        InfrastructureDeviceEventFeed? feed = null)
        => new(feed ?? _feed, config, gate ?? new FakeCooldownGate());

    private DeviceEventSnapshot Edge(
        string eventType,
        string stretchId = "stretch-1",
        Guid? deviceId = null,
        DateTimeOffset? observed = null)
        => new(
            deviceId ?? _deviceId,
            eventType,
            new DeviceEventPayload { EventId = stretchId },
            DateTimeOffset.UtcNow,
            ObservedAtUtc: observed ?? new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero));

    private DeviceEventSnapshot Started(string stretchId = "stretch-1", Guid? deviceId = null)
        => Edge(DeviceEventTypeTokens.CameraMotionStarted, stretchId, deviceId);

    private DeviceEventSnapshot Stopped(string stretchId = "stretch-1", Guid? deviceId = null)
        => Edge(DeviceEventTypeTokens.CameraMotionStopped, stretchId, deviceId);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("started")]
    [InlineData(" Started ")]
    [InlineData("garbage")]
    public async Task Without_a_recognised_edge_the_trigger_fires_when_motion_starts_and_not_when_it_stops(string? edge)
    {
        await MakePlugin(Config(edge)).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started(), CancellationToken.None);
        await _feed.PublishAsync(Stopped(), CancellationToken.None);

        _fires.Should().ContainSingle().Which.Payload!["edge"].Should().Be("started");
        _fires.Single().Payload!["eventType"].Should().Be(DeviceEventTypeTokens.CameraMotionStarted);
    }

    [Theory]
    [InlineData("stopped")]
    [InlineData("Stopped")]
    [InlineData(" STOPPED ")]
    public async Task A_stopped_trigger_fires_when_motion_ends_and_not_when_it_starts(string edge)
    {
        await MakePlugin(Config(edge)).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started(), CancellationToken.None);
        await _feed.PublishAsync(Stopped(), CancellationToken.None);

        _fires.Should().ContainSingle().Which.Payload!["eventType"].Should().Be(DeviceEventTypeTokens.CameraMotionStopped);
        _fires.Single().Payload!["edge"].Should().Be("stopped");
    }

    [Fact]
    public async Task Ignores_an_edge_from_another_camera()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started(deviceId: Guid.NewGuid()), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraObjectDetected)]
    [InlineData(DeviceEventTypeTokens.CameraSoundDetected)]
    [InlineData(DeviceEventTypeTokens.CameraMotionDetected)]
    public async Task Ignores_every_other_event_from_this_camera(string eventType)
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Edge(eventType), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task Does_not_fire_after_being_stopped()
    {
        var plugin = MakePlugin(Config());
        await plugin.StartAsync(Context, CancellationToken.None);
        await plugin.StopAsync(CancellationToken.None);

        await _feed.PublishAsync(Started(), CancellationToken.None);

        _fires.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_stretch_fires_a_started_trigger_once_and_a_stopped_trigger_once()
    {
        var gate = new FakeCooldownGate();
        var started = new List<string?>();
        var stopped = new List<string?>();
        await MakePlugin(Config("started"), gate).StartAsync(
            new TriggerContext(Guid.NewGuid(), (_, p, _) => { started.Add((string?)p!["stretchId"]); return Task.CompletedTask; }),
            CancellationToken.None);
        await MakePlugin(Config("stopped"), gate).StartAsync(
            new TriggerContext(Guid.NewGuid(), (_, p, _) => { stopped.Add((string?)p!["stretchId"]); return Task.CompletedTask; }),
            CancellationToken.None);

        await _feed.PublishAsync(Started("A"), CancellationToken.None);
        await _feed.PublishAsync(Stopped("A"), CancellationToken.None);
        await _feed.PublishAsync(Started("B"), CancellationToken.None);
        await _feed.PublishAsync(Stopped("B"), CancellationToken.None);

        started.Should().Equal("A", "B");
        stopped.Should().Equal("A", "B");
    }

    [Theory]
    [InlineData("started")]
    [InlineData("stopped")]
    public async Task A_republished_edge_of_the_same_stretch_does_not_fire_again(string edge)
    {
        await MakePlugin(Config(edge)).StartAsync(Context, CancellationToken.None);
        DeviceEventSnapshot Make(string id) => edge == "started" ? Started(id) : Stopped(id);

        await _feed.PublishAsync(Make("A"), CancellationToken.None);
        await _feed.PublishAsync(Make("A"), CancellationToken.None);
        await _feed.PublishAsync(Make("B"), CancellationToken.None);

        _fires.Select(f => f.Payload!["stretchId"]).Should().Equal("A", "B");
    }

    [Fact]
    public async Task Two_armed_replicas_and_one_published_edge_produce_one_fire()
    {
        var gate = new FakeCooldownGate();
        var triggerId = Guid.NewGuid().ToString();
        var replicaA = new InfrastructureDeviceEventFeed(_feedLogger);
        var replicaB = new InfrastructureDeviceEventFeed(_feedLogger);
        await MakePlugin(Config(triggerId: triggerId), gate, replicaA).StartAsync(Context, CancellationToken.None);
        await MakePlugin(Config(triggerId: triggerId), gate, replicaB).StartAsync(Context, CancellationToken.None);

        await replicaA.PublishAsync(Started(), CancellationToken.None);
        await replicaB.PublishAsync(Started(), CancellationToken.None);

        _fires.Should().HaveCount(1, because: "the stretch claim is cluster-wide, not per replica");
    }

    [Fact]
    public async Task The_claim_is_per_trigger_so_two_triggers_on_one_camera_both_fire()
    {
        var gate = new FakeCooldownGate();
        await MakePlugin(Config(), gate).StartAsync(Context, CancellationToken.None);
        await MakePlugin(Config(), gate).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started(), CancellationToken.None);

        _fires.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_edge_carries_the_dedup_key_of_the_event_so_replicas_collapse_to_one_run()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);
        var edge = Started();

        await _feed.PublishAsync(edge, CancellationToken.None);

        _fires.Single().DedupKey.Should().Be(FireDedupKey.ForEventFire(edge));
    }

    [Fact]
    public async Task A_new_stretch_inside_the_cooldown_is_dropped_until_it_elapses()
    {
        var gate = new FakeCooldownGate();
        await MakePlugin(Config(cooldownSeconds: "60"), gate).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started("A"), CancellationToken.None);
        await _feed.PublishAsync(Started("B"), CancellationToken.None);
        gate.ExpireEverything();
        await _feed.PublishAsync(Started("C"), CancellationToken.None);

        _fires.Select(f => f.Payload!["stretchId"]).Should().Equal("A", "C");
    }

    [Fact]
    public async Task Without_a_cooldown_every_new_stretch_fires()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started("A"), CancellationToken.None);
        await _feed.PublishAsync(Started("B"), CancellationToken.None);

        _fires.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    public async Task A_cooldown_that_is_not_a_positive_number_is_off(string cooldown)
    {
        await MakePlugin(Config(cooldownSeconds: cooldown)).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started("A"), CancellationToken.None);
        await _feed.PublishAsync(Started("B"), CancellationToken.None);

        _fires.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_republished_edge_does_not_spend_the_cooldown()
    {
        var gate = new FakeCooldownGate();
        var triggerId = Guid.NewGuid();
        await MakePlugin(Config(triggerId: triggerId.ToString(), cooldownSeconds: "60"), gate)
            .StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started("A"), CancellationToken.None);
        gate.Expire(CooldownKey.ForCameraMotionCooldown(triggerId, _deviceId));
        await _feed.PublishAsync(Started("A"), CancellationToken.None);
        await _feed.PublishAsync(Started("B"), CancellationToken.None);

        _fires.Select(f => f.Payload!["stretchId"]).Should().Equal("A", "B");
    }

    [Fact]
    public async Task Without_a_trigger_id_the_edge_still_fires_and_nothing_is_claimed()
    {
        var gate = new FakeCooldownGate();
        var config = new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString(), ["cooldownSeconds"] = "60" };
        await MakePlugin(config, gate).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started(), CancellationToken.None);

        _fires.Should().HaveCount(1);
        gate.ClaimedKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task The_envelope_carries_the_stretch_id_so_a_workflow_can_pair_the_edges()
    {
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started("0123456789abcdef"), CancellationToken.None);

        var envelope = _fires.Single().Payload!;
        envelope["deviceId"].Should().Be(_deviceId.ToString());
        envelope["stretchId"].Should().Be("0123456789abcdef");
        envelope["eventId"].Should().Be("0123456789abcdef");
    }

    [Fact]
    public async Task What_the_factory_declares_is_exactly_what_a_fire_carries()
    {
        var factory = new CameraMotionTriggerPluginFactory(_feed, new FakeCooldownGate());
        await MakePlugin(Config()).StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(Started(), CancellationToken.None);

        _fires.Single().Payload!.Keys.Should().BeEquivalentTo(factory.FirePayloadSchema.Select(f => f.Name),
            because: "the declared leaves are what the expression editor offers before anything has fired");
    }

    [Fact]
    public void The_trigger_is_a_feed_driven_device_bound_type_that_the_factory_can_create()
    {
        var factory = new CameraMotionTriggerPluginFactory(_feed, new FakeCooldownGate());

        factory.TriggerTypeId.Should().Be("CameraMotion");
        TriggerSyncRunner.IsFeedDrivenTriggerType(factory.TriggerTypeId).Should().BeTrue();
        factory.Create(Config()).Should().BeOfType<CameraMotionTriggerPlugin>();
    }
}
