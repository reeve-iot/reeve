using AwesomeAssertions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Application.Tests.Cameras;

public class CameraMediaOriginTests
{
    private static CameraMediaOrigin Origin(string? snapshot = "/api/frame.jpeg?src=cam") => new(
        BaseUri: new Uri("http://reeve-wl-camera-go2rtc-camera-a1b2c3d4:1984"),
        SnapshotPath: snapshot,
        MseStreamPath: "/api/stream.mp4?src=cam",
        Headers: null);

    [Fact]
    public void Reports_which_transports_the_plugin_offers()
    {
        Origin().SupportsSnapshot.Should().BeTrue();
        Origin(snapshot: null).SupportsSnapshot.Should().BeFalse();
    }

    [Fact]
    public void Builds_an_absolute_uri_for_a_transport()
    {
        Origin().ResolveSnapshotUri().Should()
            .Be(new Uri("http://reeve-wl-camera-go2rtc-camera-a1b2c3d4:1984/api/frame.jpeg?src=cam"));
    }

    [Fact]
    public void Returns_null_rather_than_a_broken_uri_for_a_transport_it_does_not_have()
    {
        Origin(snapshot: null).ResolveSnapshotUri().Should().BeNull();
    }

    [Theory]
    [InlineData("http://elsewhere/evil")]
    [InlineData("//elsewhere/evil")]
    [InlineData("../../etc/passwd")]
    public void Refuses_a_path_that_would_leave_the_declared_origin(string path)
    {
        var act = () => Origin(snapshot: path).ResolveSnapshotUri();

        act.Should().Throw<InvalidCameraMediaOriginException>();
    }

    [Theory]
    [InlineData("http://elsewhere/evil")]
    [InlineData("//elsewhere/evil")]
    [InlineData("../../etc/passwd")]
    [InlineData("api/frame.jpeg")]
    public void Keeps_a_base_uri_with_credentials_out_of_the_refusal(string path)
    {
        const string password = "p4ssw0rd-marker";
        var origin = new CameraMediaOrigin(new Uri($"http://viewer:{password}@camera-host:1984"), path, null);

        var act = () => origin.ResolveSnapshotUri();

        var thrown = act.Should().Throw<InvalidCameraMediaOriginException>().Which;
        thrown.Message.Should().NotContain(password).And.NotContain("viewer").And.NotContain("camera-host");
        thrown.Message.Should().Contain(path);
    }

    [Fact]
    public void Headers_default_to_empty_rather_than_null()
    {
        Origin().Headers.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void Keeps_the_four_argument_constructor_every_published_camera_plugin_calls()
    {
        typeof(CameraMediaOrigin).GetConstructors().Should().ContainSingle(
            "a second public constructor means the primary one was reshaped")
            .Which.GetParameters().Should().HaveCount(4);

        var constructor = typeof(CameraMediaOrigin).GetConstructor(
        [
            typeof(Uri), typeof(string), typeof(string), typeof(IReadOnlyDictionary<string, string>)
        ]);
        constructor.Should().NotBeNull();

        var origin = (CameraMediaOrigin)constructor!.Invoke(
            [new Uri("http://wl:1984"), "/api/frame.jpeg", "/api/stream.mp4", null]);

        origin.Headers.Should().BeEmpty();
        origin.EventSnapshotPathTemplate.Should().BeNull("a plugin built before this shipped declares no event media");
        origin.EventClipPathTemplate.Should().BeNull();
    }

    private static CameraMediaOrigin EventOrigin(
        string? snapshotTemplate = "/api/events/{eventId}/snapshot.jpg",
        string? clipTemplate = "/api/events/{eventId}/clip.mp4") => new(
            BaseUri: new Uri("http://reeve-wl-camera-frigate-camera-a1b2c3d4:1984"),
            SnapshotPath: "/api/frame.jpeg?src=cam",
            MseStreamPath: "/api/stream.mp4?src=cam",
            Headers: null)
        {
            EventSnapshotPathTemplate = snapshotTemplate,
            EventClipPathTemplate = clipTemplate,
        };

    [Fact]
    public void Reports_whether_the_plugin_keeps_media_per_detection()
    {
        EventOrigin().SupportsEventSnapshot.Should().BeTrue();
        EventOrigin().SupportsEventClip.Should().BeTrue();
        EventOrigin(snapshotTemplate: null, clipTemplate: null).SupportsEventSnapshot.Should().BeFalse();
        EventOrigin(snapshotTemplate: null, clipTemplate: null).SupportsEventClip.Should().BeFalse();
    }

    [Fact]
    public void Substitutes_the_event_id_into_the_declared_template()
    {
        EventOrigin().ResolveEventSnapshotUri("1755940123.456789-abc123").Should().Be(new Uri(
            "http://reeve-wl-camera-frigate-camera-a1b2c3d4:1984/api/events/1755940123.456789-abc123/snapshot.jpg"));
        EventOrigin().ResolveEventClipUri("1755940123.456789-abc123").Should().Be(new Uri(
            "http://reeve-wl-camera-frigate-camera-a1b2c3d4:1984/api/events/1755940123.456789-abc123/clip.mp4"));
    }

    [Fact]
    public void Returns_null_for_a_camera_that_keeps_nothing_per_detection()
    {
        EventOrigin(snapshotTemplate: null).ResolveEventSnapshotUri("abc").Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a%2fb")]
    [InlineData(".%2e/.%2e/api/config")]
    [InlineData("abc#/api/config")]
    [InlineData("abc%00")]
    [InlineData("abc?x=1")]
    [InlineData("abc def")]
    [InlineData("abc~")]
    [InlineData("abcé")]
    public void Refuses_an_event_id_outside_the_accepted_character_set(string eventId)
    {
        var act = () => EventOrigin().ResolveEventSnapshotUri(eventId);

        act.Should().Throw<InvalidCameraMediaOriginException>();
    }

    [Fact]
    public void Refuses_an_event_id_longer_than_the_cap()
    {
        var act = () => EventOrigin().ResolveEventSnapshotUri(new string('a', CameraEventId.MaxLength + 1));

        act.Should().Throw<InvalidCameraMediaOriginException>();

        var atTheCap = new string('a', CameraEventId.MaxLength);
        EventOrigin().ResolveEventSnapshotUri(atTheCap).Should().Be(new Uri(
            $"http://reeve-wl-camera-frigate-camera-a1b2c3d4:1984/api/events/{atTheCap}/snapshot.jpg"));
    }

    [Theory]
    [InlineData("/api/config#{eventId}")]
    [InlineData("/api/config?id={eventId}")]
    public void Refuses_an_event_template_whose_placeholder_sits_outside_the_path(string snapshotTemplate)
    {
        var act = () => EventOrigin(snapshotTemplate: snapshotTemplate).ResolveEventSnapshotUri("abc");

        act.Should().Throw<InvalidCameraMediaOriginException>();
    }

    [Fact]
    public void Refuses_an_event_template_that_does_not_name_the_event_id()
    {
        var act = () => EventOrigin(snapshotTemplate: "/api/config").ResolveEventSnapshotUri("abc");

        act.Should().Throw<InvalidCameraMediaOriginException>();
    }

    [Fact]
    public void Confines_the_substituted_path_to_the_declared_origin()
    {
        var act = () => EventOrigin(snapshotTemplate: "//elsewhere/{eventId}").ResolveEventSnapshotUri("abc");

        act.Should().Throw<InvalidCameraMediaOriginException>();
    }

    [Fact]
    public void Refuses_an_upward_segment_at_both_gates()
    {
        CameraEventId.IsValid("..").Should().BeFalse();

        var act = () => EventOrigin().ResolveEventSnapshotUri("..");

        act.Should().Throw<InvalidCameraMediaOriginException>();
    }

    [Fact]
    public void Refuses_a_bare_dot_that_would_silently_address_the_parent_resource()
    {
        CameraEventId.IsValid(".").Should().BeFalse();

        var trailing = EventOrigin(snapshotTemplate: "/api/events/{eventId}");
        var act = () => trailing.ResolveEventSnapshotUri(".");

        act.Should().Throw<InvalidCameraMediaOriginException>();
    }

    [Fact]
    public void Says_the_cap_it_actually_enforces()
    {
        CameraEventId.MaxLength.Should().Be(128);
        CameraEventId.IsValid(new string('a', 128)).Should().BeTrue();
        CameraEventId.IsValid(new string('a', 129)).Should().BeFalse();
    }

    [Fact]
    public void Origin_confinement_alone_does_not_stop_a_path_naming_another_endpoint()
    {
        var crafted = new CameraMediaOrigin(
            new Uri("http://reeve-wl-camera-frigate-camera-a1b2c3d4:1984"),
            "/api/config",
            MseStreamPath: null);

        var resolved = crafted.ResolveSnapshotUri();

        resolved!.AbsolutePath.Should().Be("/api/config",
            "the same-origin check passes and nothing else looks at which endpoint the path names");
    }

    [Theory]
    [InlineData("..")]
    [InlineData("%2e%2e")]
    [InlineData("%2E%2E")]
    [InlineData("%2e%2E")]
    [InlineData("%2E%2e")]
    [InlineData(".%2e")]
    [InlineData("%2e.")]
    public void Refuses_an_upward_segment_however_its_dots_are_spelled(string upward)
    {
        var crafted = new CameraMediaOrigin(
            new Uri("http://reeve-wl-camera-frigate-camera-a1b2c3d4:1984"),
            $"/api/events/{upward}/{upward}/api/config",
            MseStreamPath: null);

        var act = () => crafted.ResolveSnapshotUri();

        act.Should().Throw<InvalidCameraMediaOriginException>();
    }

    [Fact]
    public void A_crafted_event_id_cannot_reach_another_endpoint_on_the_workload()
    {
        foreach (var crafted in new[]
                 {
                     ".%2e/.%2e/api/config#",
                     "..%2f..%2fapi%2fconfig",
                     "%2e%2e/%2e%2e/api/config",
                     "../../api/config",
                 })
        {
            var act = () => EventOrigin().ResolveEventSnapshotUri(crafted);

            act.Should().Throw<InvalidCameraMediaOriginException>(
                "'{0}' must never be composed into a workload path", crafted);
        }
    }
}
