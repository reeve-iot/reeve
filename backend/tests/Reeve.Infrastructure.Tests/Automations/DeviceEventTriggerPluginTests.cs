using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public class DeviceEventTriggerPluginTests
{
    private readonly ILogger<DeviceEventTriggerPlugin> _logger = Substitute.For<ILogger<DeviceEventTriggerPlugin>>();
    private readonly ILogger<InfrastructureDeviceEventFeed> _feedLogger = Substitute.For<ILogger<InfrastructureDeviceEventFeed>>();
    private readonly InfrastructureDeviceEventFeed _feed;
    private readonly Guid _deviceId = Guid.NewGuid();
    private int _fireCount;
    private TriggerContext Context => new TriggerContext(Guid.NewGuid(), (_, _, ct) =>
    {
        _fireCount++;
        return Task.CompletedTask;
    });

    public DeviceEventTriggerPluginTests()
    {
        _feed = new InfrastructureDeviceEventFeed(_feedLogger);
    }

    private DeviceEventTriggerPlugin MakePlugin(Dictionary<string, string> config) =>
        new DeviceEventTriggerPlugin(_feed, config, _logger);

    private DeviceEventSnapshot MakeSnapshot(
        Guid? deviceId = null,
        string eventType = DeviceEventTypeTokens.ButtonSingleClick,
        int? buttonIndex = null) =>
        new DeviceEventSnapshot(
            deviceId ?? _deviceId,
            eventType,
            new DeviceEventPayload(ButtonIndex: buttonIndex),
            DateTimeOffset.UtcNow);

    [Fact]
    public async Task Fires_WhenDeviceIdMatches_AndNoEventTypeFilter()
    {
        var config = new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString() };
        var plugin = MakePlugin(config);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(MakeSnapshot(), CancellationToken.None);

        _fireCount.Should().Be(1);
    }

    [Fact]
    public async Task Fires_WhenDeviceIdAndEventTypeMatch()
    {
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = _deviceId.ToString(),
            ["eventType"] = DeviceEventTypeTokens.ButtonDoubleClick
        };
        var plugin = MakePlugin(config);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(MakeSnapshot(eventType: DeviceEventTypeTokens.ButtonDoubleClick), CancellationToken.None);

        _fireCount.Should().Be(1);
    }

    [Fact]
    public async Task Fires_WhenDeviceIdEventTypeAndButtonIndexAllMatch()
    {
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = _deviceId.ToString(),
            ["eventType"] = DeviceEventTypeTokens.ButtonSingleClick,
            ["buttonIndex"] = "1"
        };
        var plugin = MakePlugin(config);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(MakeSnapshot(buttonIndex: 1), CancellationToken.None);

        _fireCount.Should().Be(1);
    }

    [Fact]
    public async Task Fires_WhenSceneControllerSceneEventMatchesWithNoButtonIndexFilter()
    {
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = _deviceId.ToString(),
            ["eventType"] = DeviceEventTypeTokens.SceneControllerScene
        };
        var plugin = MakePlugin(config);
        await plugin.StartAsync(Context, CancellationToken.None);

        var snapshot = new DeviceEventSnapshot(
            _deviceId,
            DeviceEventTypeTokens.SceneControllerScene,
            new DeviceEventPayload(SceneId: "1"),
            DateTimeOffset.UtcNow);
        await _feed.PublishAsync(snapshot, CancellationToken.None);

        _fireCount.Should().Be(1);
    }

    [Fact]
    public async Task DoesNotFire_WhenDeviceIdDiffers()
    {
        var config = new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString() };
        var plugin = MakePlugin(config);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(MakeSnapshot(deviceId: Guid.NewGuid()), CancellationToken.None);

        _fireCount.Should().Be(0, because: "event from a different device must not trigger this automation");
    }

    [Fact]
    public async Task DoesNotFire_WhenEventTypeFilterDoesNotMatch()
    {
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = _deviceId.ToString(),
            ["eventType"] = DeviceEventTypeTokens.ButtonDoubleClick
        };
        var plugin = MakePlugin(config);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(MakeSnapshot(eventType: DeviceEventTypeTokens.ButtonSingleClick), CancellationToken.None);

        _fireCount.Should().Be(0, because: "event type mismatch must not trigger the automation");
    }

    [Fact]
    public async Task DoesNotFire_WhenButtonIndexFilterDoesNotMatch()
    {
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = _deviceId.ToString(),
            ["buttonIndex"] = "0"
        };
        var plugin = MakePlugin(config);
        await plugin.StartAsync(Context, CancellationToken.None);

        await _feed.PublishAsync(MakeSnapshot(buttonIndex: 1), CancellationToken.None);

        _fireCount.Should().Be(0, because: "button index mismatch must not trigger the automation");
    }

    [Fact]
    public async Task DoesNotFire_AfterStopAsync()
    {
        var config = new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString() };
        var plugin = MakePlugin(config);
        var context = Context;
        await plugin.StartAsync(context, CancellationToken.None);
        await plugin.StopAsync(CancellationToken.None);

        await _feed.PublishAsync(MakeSnapshot(), CancellationToken.None);

        _fireCount.Should().Be(0, because: "stopped trigger must not fire");
    }

    [Fact]
    public async Task Fires_WhenPayloadHasNullButtonIndex_AndFilterIsSet_TreatedAsPassThrough()
    {
        var config = new Dictionary<string, string>
        {
            ["deviceId"] = _deviceId.ToString(),
            ["buttonIndex"] = "0"
        };
        var plugin = MakePlugin(config);
        await plugin.StartAsync(Context, CancellationToken.None);

        var snapshot = new DeviceEventSnapshot(
            _deviceId,
            DeviceEventTypeTokens.ButtonSingleClick,
            new DeviceEventPayload(),
            DateTimeOffset.UtcNow);
        await _feed.PublishAsync(snapshot, CancellationToken.None);

        _fireCount.Should().Be(1, because: "if the payload has no ButtonIndex, the button filter is not applied");
    }

    [Fact]
    public async Task Firing_carries_the_envelope_the_factory_declared()
    {
        var plugin = MakePlugin(new Dictionary<string, string> { ["deviceId"] = _deviceId.ToString() });

        IReadOnlyDictionary<string, object?>? captured = null;
        await plugin.StartAsync(
            new TriggerContext(Guid.NewGuid(), (_, payload, _) => { captured = payload; return Task.CompletedTask; }),
            CancellationToken.None);

        await _feed.PublishAsync(
            new DeviceEventSnapshot(
                _deviceId,
                DeviceEventTypeTokens.ButtonDoubleClick,
                new DeviceEventPayload(ButtonIndex: 1, ClickCount: 2),
                DateTimeOffset.UtcNow),
            CancellationToken.None);

        captured.Should().NotBeNull();
        captured!["deviceId"].Should().Be(_deviceId.ToString());
        captured["eventType"].Should().Be(DeviceEventTypeTokens.ButtonDoubleClick);
        captured["buttonIndex"].Should().Be(1);
        captured["clickCount"].Should().Be(2);
        captured["sceneId"].Should().BeNull();
        captured["eventId"].Should().BeNull("this snapshot's producer reported none");

        var declared = new DeviceEventTriggerPluginFactory(_feed, _logger)
            .FirePayloadSchema.Select(f => f.Name);
        captured.Keys.Should().BeEquivalentTo(declared);
    }
}
