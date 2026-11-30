using AwesomeAssertions;
using Reeve.Application.Locations;
using Reeve.Contracts;

namespace Reeve.Application.Tests.Locations;

public sealed class PresenceSourceIdParserTests
{
    private const string LiveUserId = "80e29995-64c4-4fe1-b954-784b262c663a";

    [Fact]
    public void Parses_a_default_suffix_source_id()
    {
        var ok = PresenceSourceIdParser.TryParse($"phone_{LiveUserId}_default", out var parsed);

        ok.Should().BeTrue();
        parsed.DeviceKind.Should().Be(DeviceKind.Phone);
        parsed.UserId.Should().Be(Guid.Parse(LiveUserId));
        parsed.HasDefaultLabel.Should().BeTrue();
    }

    [Fact]
    public void Parses_a_labelled_source_id_and_reports_no_default_label()
    {
        var ok = PresenceSourceIdParser.TryParse($"gpstracker_{LiveUserId}_work_van", out var parsed);

        ok.Should().BeTrue();
        parsed.DeviceKind.Should().Be(DeviceKind.GpsTracker);
        parsed.UserId.Should().Be(Guid.Parse(LiveUserId));
        parsed.HasDefaultLabel.Should().BeFalse(
            "a label containing '_' must not be mistaken for the 'default' sentinel");
        parsed.LabelSuffix.Should().Be("work_van");
    }

    [Theory]
    [InlineData("car")]
    [InlineData("wearable")]
    [InlineData("external")]
    public void Parses_every_device_kind_the_reporter_can_send(string kindSegment)
    {
        var ok = PresenceSourceIdParser.TryParse($"{kindSegment}_{LiveUserId}_default", out var parsed);

        ok.Should().BeTrue();
        parsed.DeviceKind.ToString().Should().BeEquivalentTo(kindSegment);
    }

    [Fact]
    public void Accepts_the_kind_segment_case_insensitively()
    {
        PresenceSourceIdParser.TryParse($"Phone_{LiveUserId}_default", out var parsed).Should().BeTrue();
        parsed.DeviceKind.Should().Be(DeviceKind.Phone);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("phone_not-a-guid_default", "the middle segment is not a GUID")]
    [InlineData("notakind_80e29995-64c4-4fe1-b954-784b262c663a_default", "the kind is not a DeviceKind")]
    [InlineData("phone_80e29995-64c4-4fe1-b954-784b262c663a", "there is no second separator")]
    [InlineData("phone", "there is no separator at all")]
    [InlineData("_80e29995-64c4-4fe1-b954-784b262c663a_default", "the kind segment is empty")]
    [InlineData("phone_00000000-0000-0000-0000-000000000000_default", "an empty GUID is not a user")]
    [InlineData("zigbee/0x00158d0001abcdef", "an ordinary plugin device id")]
    [InlineData("esphome-livingroom", "an ordinary plugin device id with no separator")]
    public void Rejects_anything_that_is_not_a_presence_source_id(string sourceId, string because)
    {
        PresenceSourceIdParser.TryParse(sourceId, out _).Should().BeFalse(because);
    }

    [Fact]
    public void Rejects_a_null_source_id_without_throwing()
    {
        PresenceSourceIdParser.TryParse(null, out _).Should().BeFalse();
    }
}
