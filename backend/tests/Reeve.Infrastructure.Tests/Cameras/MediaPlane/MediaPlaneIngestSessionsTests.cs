using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneIngestSessionsTests
{
    private sealed class Session : ICameraWebRtcSession
    {
        public int Disposals { get; private set; }

        public ValueTask SendAsync(CameraSignal signal, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    private static readonly Guid Instance = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static MediaPlaneIngestSessions Sessions(int capacity = 8) =>
        new(capacity, NullLogger<MediaPlaneIngestSessions>.Instance);

    private static readonly Guid Elsewhere = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static Guid Add(
        MediaPlaneIngestSessions sessions, ICameraWebRtcSession session, string sourceId = "cam-1") =>
        sessions.Add(Instance, sourceId, session)!.Value;

    private static async Task Eventually(Func<bool> settled)
    {
        try { await Spin.UntilAsync(settled); }
        catch (TimeoutException) { }

        settled().Should().BeTrue();
    }

    [Fact]
    public async Task A_session_is_ended_by_the_handle_the_plane_was_given()
    {
        var sessions = Sessions();
        var session = new Session();
        var handle = Add(sessions, session);

        (await sessions.EndAsync(handle)).Should().BeTrue();
        session.Disposals.Should().Be(1);
    }

    [Fact]
    public async Task A_second_teardown_of_one_session_is_not_an_error()
    {
        var sessions = Sessions();
        var handle = Add(sessions, new Session());

        await sessions.EndAsync(handle);

        (await sessions.EndAsync(handle)).Should().BeFalse();
    }

    [Fact]
    public async Task A_handle_nobody_issued_ends_nothing()
    {
        (await Sessions().EndAsync(Guid.NewGuid())).Should().BeFalse();
    }

    [Fact]
    public async Task A_replica_holds_no_more_sessions_than_it_was_given_room_for()
    {
        var sessions = Sessions(capacity: 2);
        Add(sessions, new Session(), "cam-1");
        Add(sessions, new Session(), "cam-2");

        sessions.HasRoomFor(Instance, "cam-3").Should().BeFalse();
    }

    [Fact]
    public async Task Ending_one_makes_room_for_the_next()
    {
        var sessions = Sessions(capacity: 1);
        var handle = Add(sessions, new Session());

        await sessions.EndAsync(handle);

        sessions.HasRoomFor(Instance, "cam-2").Should().BeTrue();
    }

    [Fact]
    public async Task Shutting_down_ends_everything_still_open()
    {
        var sessions = Sessions();
        var first = new Session();
        var second = new Session();
        Add(sessions, first, "cam-1");
        Add(sessions, second, "cam-2");

        await sessions.DisposeAsync();

        first.Disposals.Should().Be(1);
        second.Disposals.Should().Be(1);
    }

    [Fact]
    public async Task Renegotiating_one_camera_ends_the_session_it_replaces()
    {
        var sessions = Sessions();
        var first = new Session();

        var stale = Add(sessions, first);
        var fresh = Add(sessions, new Session());

        fresh.Should().NotBe(stale);
        sessions.Count.Should().Be(1);
        await Eventually(() => first.Disposals == 1);
    }

    [Fact]
    public async Task A_handle_that_was_replaced_ends_nothing()
    {
        var sessions = Sessions();
        var stale = Add(sessions, new Session());
        Add(sessions, new Session());

        (await sessions.EndAsync(stale)).Should().BeFalse();
    }

    [Fact]
    public async Task Two_cameras_are_held_side_by_side()
    {
        var sessions = Sessions();
        var first = new Session();

        Add(sessions, first, "cam-1");
        Add(sessions, new Session(), "cam-2");

        first.Disposals.Should().Be(0);
        sessions.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_camera_being_held_is_named_as_held()
    {
        var sessions = Sessions();
        Add(sessions, new Session(), "cam-1");

        sessions.Holds(Instance, "cam-1").Should().BeTrue();
        sessions.Holds(Instance, "cam-2").Should().BeFalse();
        sessions.Holds(Guid.NewGuid(), "cam-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_stops_being_held_when_its_session_ends()
    {
        var sessions = Sessions();
        var handle = Add(sessions, new Session(), "cam-1");

        await sessions.EndAsync(handle);

        sessions.Holds(Instance, "cam-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_already_held_may_renegotiate_at_capacity()
    {
        var sessions = Sessions(capacity: 1);
        Add(sessions, new Session(), "cam-1");

        sessions.HasRoomFor(Instance, "cam-1").Should().BeTrue();
        sessions.HasRoomFor(Instance, "cam-2").Should().BeFalse();
    }

    [Fact]
    public async Task A_cameras_session_can_be_ended_without_knowing_its_handle()
    {
        var sessions = Sessions();
        var session = new Session();
        Add(sessions, session, "cam-1");

        (await sessions.EndCameraAsync(Instance, "cam-1")).Should().BeTrue();

        session.Disposals.Should().Be(1);
        sessions.Holds(Instance, "cam-1").Should().BeFalse();
        sessions.Count.Should().Be(0);
    }

    [Fact]
    public async Task Ending_a_camera_that_is_not_held_is_not_an_error()
    {
        var sessions = Sessions();
        Add(sessions, new Session(), "cam-1");

        (await sessions.EndCameraAsync(Instance, "cam-2")).Should().BeFalse();
        (await sessions.EndCameraAsync(Guid.NewGuid(), "cam-1")).Should().BeFalse();
        sessions.Count.Should().Be(1);
    }

    [Fact]
    public async Task The_handle_of_a_camera_ended_this_way_ends_nothing_afterwards()
    {
        var sessions = Sessions();
        var handle = Add(sessions, new Session(), "cam-1");

        await sessions.EndCameraAsync(Instance, "cam-1");

        (await sessions.EndAsync(handle)).Should().BeFalse();
    }

    [Fact]
    public async Task The_session_a_renegotiation_brought_is_the_one_that_survives_it()
    {
        var sessions = Sessions();
        var fresh = new Session();
        Add(sessions, new Session());

        var handle = Add(sessions, fresh);

        fresh.Disposals.Should().Be(0);
        (await sessions.EndAsync(handle)).Should().BeTrue();
        fresh.Disposals.Should().Be(1);
    }

    [Fact]
    public async Task Shutting_down_leaves_this_replica_holding_no_camera()
    {
        var sessions = Sessions();
        Add(sessions, new Session(), "cam-1");

        await sessions.DisposeAsync();

        sessions.Holds(Instance, "cam-1").Should().BeFalse();
        sessions.HasRoomFor(Instance, "cam-1").Should().BeTrue();
    }

    [Fact]
    public void A_source_id_belonging_to_another_plugin_instance_is_another_camera()
    {
        var sessions = Sessions(capacity: 1);
        Add(sessions, new Session(), "cam-1");

        sessions.Holds(Elsewhere, "cam-1").Should().BeFalse();
        sessions.HasRoomFor(Elsewhere, "cam-1").Should().BeFalse();
    }

    [Fact]
    public async Task A_session_offered_to_a_store_that_has_shut_down_is_closed_rather_than_kept()
    {
        var sessions = Sessions();
        await sessions.DisposeAsync();
        var orphan = new Session();

        sessions.Add(Instance, "cam-1", orphan).Should().BeNull();

        await Eventually(() => orphan.Disposals == 1);
        sessions.Count.Should().Be(0);
    }

    [Fact]
    public void Renegotiating_one_camera_from_every_direction_at_once_leaves_one_encoder()
    {
        for (var round = 0; round < 8; round++)
        {
            var sessions = Sessions(capacity: 4);
            var made = Enumerable.Range(0, 64).Select(_ => new Session()).ToArray();
            using var start = new ManualResetEventSlim(false);

            var faults = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            var writers = made.Select(session => new Thread(() =>
            {
                start.Wait();
                try
                {
                    sessions.Add(Instance, "cam-1", session);
                }
                catch (Exception failure)
                {
                    faults.Add(failure);
                }
            })).ToArray();

            foreach (var writer in writers)
            {
                writer.Start();
            }

            start.Set();
            foreach (var writer in writers)
            {
                writer.Join();
            }

            faults.Should().BeEmpty();
            sessions.Count.Should().Be(1, "one camera has one encoder however many writers raced for it");
            sessions.Holds(Instance, "cam-1").Should().BeTrue();
        }
    }

}
