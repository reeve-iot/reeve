using System.Globalization;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Matching;

public sealed class CameraMatcherTests
{
    private static readonly Guid CameraId = Guid.NewGuid();

    [Theory]
    [InlineData(null, null, "raccoon", null, true)]
    [InlineData("   ", "  ", "raccoon", null, true)]
    [InlineData("Person", null, "person", "porch", true)]
    [InlineData("person", null, " person ", "porch", true)]
    [InlineData("person", null, "car", "porch", false)]
    [InlineData("person", null, null, "porch", false)]
    [InlineData(null, "driveway", "person", "Driveway", true)]
    [InlineData(null, "driveway", "person", " driveway ", true)]
    [InlineData(null, "driveway", "person", "porch", false)]
    [InlineData(null, "driveway", "person", null, false)]
    [InlineData("person", "driveway", "person", "porch", false)]
    public void An_object_is_filtered_by_class_and_zone(string? objectClass, string? zone, string? seen, string? seenIn, bool fires)
    {
        var matcher = new CameraObjectMatcher(Config(("objectClass", objectClass), ("zone", zone)));

        (matcher.Match(Object(seen, seenIn)) is not null).Should().Be(fires);
    }

    [Theory]
    [InlineData("0.75", 0.91, true)]
    [InlineData("0.75", 0.60, false)]
    [InlineData("0.75", null, true)]
    [InlineData("0", 0.0, true)]
    [InlineData("1", 1.0, true)]
    [InlineData("1", 0.99, false)]
    [InlineData(null, 0.1, true)]
    public void An_object_below_the_minimum_confidence_does_not_fire(string? floor, double? confidence, bool fires)
    {
        var matcher = new CameraObjectMatcher(Config(("minConfidence", floor)));

        (matcher.Match(Object(confidence: confidence)) is not null).Should().Be(fires);
        ((IDeviceEventMatcher)matcher).ConfigurationWarning.Should().BeNull();
    }

    [Theory]
    [InlineData("0,75")]
    [InlineData("75")]
    [InlineData("1.5")]
    [InlineData("-1")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void A_minimum_confidence_no_camera_can_report_admits_everything_and_is_named(string floor)
    {
        var matcher = new CameraObjectMatcher(Config(("minConfidence", floor)));

        matcher.Match(Object(confidence: 0.1)).Should().NotBeNull();
        matcher.ConfigurationWarning.Should().Contain($"'{floor}'").And.Contain("every detection passes");
    }

    [Fact]
    public void The_minimum_confidence_is_read_the_same_in_every_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("pl-PL");
        try
        {
            var matcher = new CameraObjectMatcher(Config(("minConfidence", "0.75")));

            matcher.Match(Object(confidence: 0.8)).Should().NotBeNull();
            matcher.Match(Object(confidence: 0.7)).Should().BeNull();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("person", " driveway ", 0.91, "e-1")]
    [InlineData("person", null, null, null)]
    public void An_object_payload_carries_what_the_camera_reported(string seen, string? seenIn, double? confidence, string? eventId)
    {
        var match = new CameraObjectMatcher(Config()).Match(Object(seen, seenIn, confidence, eventId))!;

        match.Interval.Should().BeNull();
        match.Payload.Should().Equal(new Dictionary<string, object?>
        {
            ["deviceId"] = CameraId.ToString(),
            ["eventType"] = DeviceEventTypeTokens.CameraObjectDetected,
            ["eventId"] = eventId,
            ["objectClass"] = seen,
            ["zone"] = seenIn,
            ["confidence"] = confidence,
        });
    }

    [Fact]
    public void An_object_interval_is_counted_per_class_and_zone()
    {
        var matcher = new CameraObjectMatcher(Config(("cooldownSeconds", "60")));

        var person = IntervalOf(matcher, Object("person", "driveway"));

        person.Length.Should().Be(TimeSpan.FromMinutes(1));
        IntervalOf(matcher, Object(" Person ", "DRIVEWAY")).Should().Be(person);
        IntervalOf(matcher, Object("person", "porch")).Subject.Should().NotBe(person.Subject);
        IntervalOf(matcher, Object("car", "driveway")).Subject.Should().NotBe(person.Subject);
        IntervalOf(matcher, Object("person", null)).Subject.Should().NotBe(person.Subject);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    public void An_interval_that_is_not_a_positive_number_is_off(string? seconds)
    {
        var config = Config(("cooldownSeconds", seconds));

        new CameraObjectMatcher(config).Match(Object())!.Interval.Should().BeNull();
        new CameraSoundMatcher(config).Match(Sound("bark"))!.Interval.Should().BeNull();
        new CameraMotionMatcher(config).Match(Motion(DeviceEventTypeTokens.CameraMotionStarted))!.Interval.Should().BeNull();
    }

    [Theory]
    [InlineData(null, "bark", true)]
    [InlineData("", null, true)]
    [InlineData(" , ", "bark", true)]
    [InlineData("crying", "CRYING", true)]
    [InlineData("Crying", " crying ", true)]
    [InlineData("crying", "bark", false)]
    [InlineData("crying", null, false)]
    [InlineData("crying", "  ", false)]
    [InlineData("crying,scream\nbaby", "scream", true)]
    [InlineData("crying,scream\nbaby", "baby", true)]
    [InlineData(" scream ,, crying ", "meow", false)]
    public void A_sound_is_filtered_by_the_listed_names(string? configured, string? heard, bool fires)
    {
        var matcher = new CameraSoundMatcher(Config(("soundClass", configured)));

        (matcher.Match(Sound(heard)) is not null).Should().Be(fires);
    }

    [Theory]
    [InlineData(" Crying ")]
    [InlineData(null)]
    public void A_sound_payload_carries_the_name_as_the_camera_reported_it(string? heard)
    {
        new CameraSoundMatcher(Config()).Match(Sound(heard))!.Payload.Should().Equal(new Dictionary<string, object?>
        {
            ["deviceId"] = CameraId.ToString(),
            ["eventType"] = DeviceEventTypeTokens.CameraSoundDetected,
            ["eventId"] = "e-1",
            ["soundClass"] = heard,
        });
    }

    [Fact]
    public void A_sound_interval_is_counted_per_sound()
    {
        var matcher = new CameraSoundMatcher(Config(("cooldownSeconds", "300")));

        var crying = IntervalOf(matcher, Sound("crying"));

        crying.Length.Should().Be(TimeSpan.FromMinutes(5));
        IntervalOf(matcher, Sound(" Crying ")).Should().Be(crying);
        IntervalOf(matcher, Sound("bark")).Subject.Should().NotBe(crying.Subject);
    }

    [Theory]
    [InlineData("inList", "wx-12345\nGD98765", "WX 12345", true)]
    [InlineData("inList", "WX12345", "\twx 12-345\n", true)]
    [InlineData("inList", "WX12345", "ZZ99999", false)]
    [InlineData("inList", "WX12345", "WX1234", false)]
    [InlineData("inList", "WX12345", "WX123456", false)]
    [InlineData("inList", "WX12345", "XWX12345", false)]
    [InlineData("inList", "  \n\n", "WX12345", false)]
    [InlineData(null, "WX12345", "WX12345", true)]
    [InlineData(null, "WX12345", "ZZ99999", false)]
    [InlineData("notInList", "WX12345", "WX12345", false)]
    [InlineData("notInList", "WX12345", "ZZ99999", true)]
    [InlineData("notInList", null, "WX12345", true)]
    [InlineData("any", "WX12345", "WX12345", true)]
    [InlineData("any", "WX12345", "ZZ99999", true)]
    [InlineData("any", null, null, false)]
    [InlineData("any", null, "   ", false)]
    public void A_plate_is_filtered_by_the_list_and_the_mode(string? mode, string? plates, string? read, bool fires)
    {
        var matcher = new CameraPlateMatcher(Config(("matchMode", mode), ("plates", plates)));

        (matcher.Match(Plate(read)) is not null).Should().Be(fires);
        matcher.ConfigurationWarning.Should().BeNull();
    }

    [Fact]
    public void A_plate_mode_nobody_knows_narrows_to_the_list_and_is_named_without_the_plates()
    {
        var matcher = new CameraPlateMatcher(Config(("matchMode", "not in list"), ("plates", "WX12345")));

        matcher.Match(Plate("ZZ99999")).Should().BeNull();
        matcher.Match(Plate("WX12345")).Should().NotBeNull();
        matcher.ConfigurationWarning.Should().Contain("not in list").And.NotContain("WX12345");
    }

    [Theory]
    [InlineData("WX 12345", 0.88, "gate", "e-1", true)]
    [InlineData("ZZ99999", null, null, null, false)]
    public void A_plate_payload_carries_the_reading_and_whether_it_is_listed(
        string read, double? score, string? zone, string? eventId, bool listed)
    {
        var match = new CameraPlateMatcher(Config(("matchMode", "any"), ("plates", "wx-12345"))).Match(Plate(read, score, zone, eventId))!;

        match.Interval.Should().BeNull();
        match.Payload.Should().Equal(new Dictionary<string, object?>
        {
            ["deviceId"] = CameraId.ToString(),
            ["eventType"] = DeviceEventTypeTokens.CameraPlateRecognized,
            ["eventId"] = eventId,
            ["plate"] = read,
            ["plateScore"] = score,
            ["zone"] = zone,
            ["matched"] = listed,
        });
    }

    [Theory]
    [InlineData(null, "started")]
    [InlineData("", "started")]
    [InlineData(" Started ", "started")]
    [InlineData("garbage", "started")]
    [InlineData("stopped", "stopped")]
    [InlineData(" STOPPED ", "stopped")]
    public void Motion_fires_on_the_configured_edge_only(string? configured, string edge)
    {
        var (watched, other) = edge == "started"
            ? (DeviceEventTypeTokens.CameraMotionStarted, DeviceEventTypeTokens.CameraMotionStopped)
            : (DeviceEventTypeTokens.CameraMotionStopped, DeviceEventTypeTokens.CameraMotionStarted);
        var matcher = new CameraMotionMatcher(Config(("edge", configured)));

        matcher.Match(Motion(other)).Should().BeNull();
        matcher.Match(Motion(watched))!.Payload.Should().Equal(new Dictionary<string, object?>
        {
            ["deviceId"] = CameraId.ToString(),
            ["eventType"] = watched,
            ["eventId"] = "stretch-1",
            ["stretchId"] = "stretch-1",
            ["edge"] = edge,
        });
        (matcher.ConfigurationWarning is not null).Should().Be(configured == "garbage");
    }

    [Fact]
    public void A_motion_interval_is_counted_across_stretches()
    {
        var matcher = new CameraMotionMatcher(Config(("cooldownSeconds", "60")));

        IntervalOf(matcher, Motion(DeviceEventTypeTokens.CameraMotionStarted, "stretch-2"))
            .Should().Be(IntervalOf(matcher, Motion(DeviceEventTypeTokens.CameraMotionStarted)));
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraDoorbellPressed)]
    [InlineData(DeviceEventTypeTokens.CameraMotionDetected)]
    [InlineData(DeviceEventTypeTokens.ButtonSingleClick)]
    public void A_camera_trigger_ignores_every_event_that_is_not_its_own(string eventType)
    {
        var payload = new DeviceEventPayload(ObjectClass: "person") { SoundClass = "bark", Plate = "WX12345", EventId = "e-1" };
        var report = Event(eventType, payload);
        IDeviceEventMatcher[] matchers =
        [
            new CameraObjectMatcher(Config()),
            new CameraSoundMatcher(Config()),
            new CameraPlateMatcher(Config(("matchMode", "any"))),
            new CameraMotionMatcher(Config()),
        ];

        matchers.Select(matcher => matcher.Match(report)).Should().AllSatisfy(match => match.Should().BeNull());
    }

    private static Dictionary<string, string> Config(params (string Key, string? Value)[] settings) =>
        settings.Where(setting => setting.Value is not null).ToDictionary(setting => setting.Key, setting => setting.Value!);

    private static FireInterval IntervalOf(IDeviceEventMatcher matcher, DeviceEventSnapshot report) => matcher.Match(report)!.Interval!;

    private static DeviceEventSnapshot Object(
        string? objectClass = "person", string? zone = "driveway", double? confidence = 0.91, string? eventId = "e-1") =>
        Event(
            DeviceEventTypeTokens.CameraObjectDetected,
            new DeviceEventPayload(ObjectClass: objectClass, Zone: zone, Confidence: confidence) { EventId = eventId });

    private static DeviceEventSnapshot Sound(string? soundClass) =>
        Event(DeviceEventTypeTokens.CameraSoundDetected, new DeviceEventPayload { SoundClass = soundClass, EventId = "e-1" });

    private static DeviceEventSnapshot Plate(string? plate, double? score = 0.88, string? zone = "gate", string? eventId = "e-1") =>
        Event(
            DeviceEventTypeTokens.CameraPlateRecognized,
            new DeviceEventPayload(Zone: zone) { Plate = plate, PlateScore = score, EventId = eventId });

    private static DeviceEventSnapshot Motion(string eventType, string stretchId = "stretch-1") =>
        Event(eventType, new DeviceEventPayload { EventId = stretchId });

    private static DeviceEventSnapshot Event(string eventType, DeviceEventPayload payload) =>
        new(CameraId, eventType, payload, DateTimeOffset.UnixEpoch);
}
