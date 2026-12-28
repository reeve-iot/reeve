using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Matching;

public sealed class DeviceEventMatcherTests
{
    private static readonly Guid DeviceId = Guid.NewGuid();

    [Theory]
    [InlineData(null, null, 0, true)]
    [InlineData(DeviceEventTypeTokens.ButtonSingleClick, null, 0, true)]
    [InlineData(DeviceEventTypeTokens.ButtonDoubleClick, null, 0, false)]
    [InlineData(DeviceEventTypeTokens.ButtonSingleClick, "1", 1, true)]
    [InlineData(null, "0", 1, false)]
    [InlineData(null, "0", null, true)]
    [InlineData(null, "first", 1, true)]
    public void Fires_when_every_filter_that_is_set_admits_the_event(
        string? eventType, string? buttonIndex, int? pressed, bool fires)
    {
        var config = new Dictionary<string, string>();
        if (eventType is not null) config["eventType"] = eventType;
        if (buttonIndex is not null) config["buttonIndex"] = buttonIndex;

        var match = new DeviceEventMatcher(config)
            .Match(Event(DeviceEventTypeTokens.ButtonSingleClick, new DeviceEventPayload(ButtonIndex: pressed)));

        (match is not null).Should().Be(fires);
    }

    [Fact]
    public void The_payload_carries_the_event_and_no_interval()
    {
        var match = new DeviceEventMatcher(new Dictionary<string, string>())
            .Match(Event(DeviceEventTypeTokens.ButtonDoubleClick, new DeviceEventPayload(ButtonIndex: 1, ClickCount: 2)))!;

        match.Interval.Should().BeNull();
        match.Payload.Should().Equal(new Dictionary<string, object?>
        {
            ["deviceId"] = DeviceId.ToString(),
            ["eventType"] = DeviceEventTypeTokens.ButtonDoubleClick,
            ["eventId"] = null,
            ["buttonIndex"] = 1,
            ["clickCount"] = 2,
            ["sceneId"] = null,
            ["steps"] = null,
        });
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(DeviceEventTypeTokens.DialRotated, "2")]
    public void A_rotation_fires_a_trigger_that_admits_it_and_carries_its_signed_steps(string? eventType, string? buttonIndex)
    {
        var config = new Dictionary<string, string>();
        if (eventType is not null) config["eventType"] = eventType;
        if (buttonIndex is not null) config["buttonIndex"] = buttonIndex;

        var match = new DeviceEventMatcher(config)
            .Match(Event(DeviceEventTypeTokens.DialRotated, new DeviceEventPayload(ButtonIndex: 2) { Steps = -3 }))!;

        match.Payload.Should().Contain("steps", -3).And.Contain("buttonIndex", 2);
    }

    [Fact]
    public void A_scene_event_carries_its_scene()
    {
        var match = new DeviceEventMatcher(new Dictionary<string, string> { ["eventType"] = DeviceEventTypeTokens.SceneControllerScene })
            .Match(Event(DeviceEventTypeTokens.SceneControllerScene, new DeviceEventPayload(SceneId: "1") { EventId = "e-1" }))!;

        match.Payload.Should().Contain("sceneId", "1").And.Contain("eventId", "e-1");
    }

    private static DeviceEventSnapshot Event(string eventType, DeviceEventPayload payload) =>
        new(DeviceId, eventType, payload, DateTimeOffset.UnixEpoch);
}
