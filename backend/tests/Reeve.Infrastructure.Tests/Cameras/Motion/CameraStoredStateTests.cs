using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.Motion;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraStoredStateTests
{
    [Fact]
    public void No_typed_state_had_no_state_and_no_members()
    {
        var read = CameraStoredState.Read(null);

        read.HadState.Should().BeFalse();
        read.Moving.Should().BeFalse();
        read.Ptz.Should().Be(new CameraPtzMembers(null, null, null, null, null));
    }

    [Fact]
    public void Every_ptz_member_of_a_typed_state_is_read()
    {
        var read = CameraStoredState.Read("""{"pan":10.25,"tilt":-5.5,"zoom":20,"ptzPreset":"home","ptzMoving":true}""");

        read.HadState.Should().BeTrue();
        read.Ptz.Should().Be(new CameraPtzMembers(10.25, -5.5, 20, "home", true));
    }

    [Fact]
    public void A_member_the_state_does_not_carry_is_absent()
    {
        CameraStoredState.Read("""{"pan":10}""").Ptz.Should().Be(new CameraPtzMembers(10, null, null, null, null));
    }

    [Fact]
    public void A_member_of_another_json_type_reads_as_absent()
    {
        var read = CameraStoredState.Read("""{"pan":"left","tilt":5,"zoom":true,"ptzPreset":3,"ptzMoving":"yes"}""");

        read.Ptz.Should().Be(new CameraPtzMembers(null, 5, null, null, null));
    }

    [Theory]
    [InlineData("""{"motion":true}""", true)]
    [InlineData("""{"motion":"true"}""", true)]
    [InlineData("""{"motion":false}""", false)]
    [InlineData("""{"motion":"yes"}""", false)]
    [InlineData("""{"motion":1}""", false)]
    [InlineData("""{}""", false)]
    public void Motion_is_a_true_member_or_the_text_true(string json, bool moving)
    {
        CameraStoredState.Read(json).Moving.Should().Be(moving);
    }

    [Fact]
    public void A_state_that_is_not_an_object_is_a_state_with_no_members()
    {
        var read = CameraStoredState.Read("[1]");

        read.HadState.Should().BeTrue();
        read.Moving.Should().BeFalse();
        read.Ptz.Should().Be(new CameraPtzMembers(null, null, null, null, null));
    }
}
