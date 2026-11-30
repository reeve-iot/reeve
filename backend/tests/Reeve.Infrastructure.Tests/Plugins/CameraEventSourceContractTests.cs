using AwesomeAssertions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class CameraEventSourceContractTests
{
    [Fact]
    public void A_frame_one_side_wrote_is_the_frame_the_other_side_reads()
    {
        var written = CameraEventSourceContract.Write(new CameraEventSourceRequest(
            CameraEventSourceContract.ProtocolVersion,
            CameraEventSourceContract.AttachVerb,
            "camera-9c3f",
            Attach: new CameraEventSourceAttach("frigate-events", 90, Motion: true)));

        var read = CameraEventSourceContract.ReadRequest(written);

        read!.DeviceSourceId.Should().Be("camera-9c3f");
        read.Attach!.ProviderTypeId.Should().Be("frigate-events");
        read.Attach.TtlSeconds.Should().Be(90);
        read.Attach.Motion.Should().BeTrue();
        read.Attach.MotionDetection.Should().BeFalse("a trait not offered is not a trait declared");
    }

    [Fact]
    public void A_field_this_side_has_never_heard_of_does_not_cost_it_the_frame()
    {
        var read = CameraEventSourceContract.ReadRequest(
            """
            {"protocolVersion":1,"verb":"state","deviceSourceId":"camera-9c3f",
             "state":{"motion":true,"loitering":true},"weather":"raining"}
            """);

        read!.Verb.Should().Be(CameraEventSourceContract.StateVerb);
        read.State!.Motion.Should().BeTrue();
    }

    [Fact]
    public void A_state_the_source_did_not_report_reads_as_unknown_rather_than_off()
    {
        var read = CameraEventSourceContract.ReadRequest(
            """
            {"protocolVersion":1,"verb":"state","deviceSourceId":"camera-9c3f","state":{"motion":true}}
            """);

        read!.State!.MotionDetection.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ not json")]
    [InlineData("\"a string, not a frame\"")]
    [InlineData("42")]
    public void An_unreadable_payload_is_null_rather_than_an_exception(string payload)
    {
        CameraEventSourceContract.ReadRequest(payload).Should().BeNull();
        CameraEventSourceContract.ReadReply(payload).Should().BeNull();
    }

    [Fact]
    public void A_reply_says_whether_the_owner_still_believes_in_the_source()
    {
        var read = CameraEventSourceContract.ReadReply(
            CameraEventSourceContract.Write(new CameraEventSourceReply(true, Attached: true, CameraName: "Terrace")));

        read!.Accepted.Should().BeTrue();
        read.Attached.Should().BeTrue();
        read.CameraName.Should().Be("Terrace");
    }
}
