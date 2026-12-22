using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.ViewModels.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorRoomStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private static MonitorSessionView View(
        MonitorPhase phase, LossKind? loss = null, bool hasAlarm = false, params string[] health)
        => new(Guid.NewGuid(), "Room", phase, null, loss,
            new BabyMonitorStateResponse(Guid.NewGuid(), Now, Now, null, health, []), null, null, [], hasAlarm);

    public static TheoryData<MonitorSessionView?, RoomState> Cases => new()
    {
        { null, RoomState.Idle },
        { View(MonitorPhase.Off), RoomState.Idle },
        { View(MonitorPhase.Starting), RoomState.Starting },
        { View(MonitorPhase.Active), RoomState.Watching },
        { View(MonitorPhase.Alarming), RoomState.Alarm },
        { View(MonitorPhase.Active, hasAlarm: true), RoomState.Alarm },
        { View(MonitorPhase.ConnectionLost, LossKind.CameraHealth), RoomState.CameraLost },
        { View(MonitorPhase.ConnectionLost, LossKind.CameraOffline), RoomState.CameraLost },
        { View(MonitorPhase.ConnectionLost, LossKind.NotListening), RoomState.CameraLost },
        { View(MonitorPhase.ConnectionLost, LossKind.NoPicture), RoomState.CameraLost },
        { View(MonitorPhase.Active, health: BabyMonitorHealth.CameraOffline), RoomState.CameraLost },
        { View(MonitorPhase.Active, health: BabyMonitorHealth.NoPicture), RoomState.CameraLost },
        { View(MonitorPhase.ConnectionLost, LossKind.NoServer), RoomState.Offline },
        { View(MonitorPhase.ConnectionLost, LossKind.SignInRequired), RoomState.Offline },
        { View(MonitorPhase.ConnectionLost, LossKind.EvaluatorStale), RoomState.Offline },
        { View(MonitorPhase.Starting, health: BabyMonitorHealth.CameraOffline), RoomState.CameraLost },
        { View(MonitorPhase.Starting, health: BabyMonitorHealth.NoPicture), RoomState.CameraLost },
        { View((MonitorPhase)99), RoomState.Offline },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_session_maps_to_one_state(MonitorSessionView? session, RoomState expected)
        => BabyMonitorRoomStates.Of(session).Should().Be(expected);

    [Fact]
    public void The_worst_state_wins_and_no_rooms_is_idle()
    {
        BabyMonitorRoomStates.Worst([RoomState.Watching, RoomState.Alarm, RoomState.CameraLost]).Should().Be(RoomState.Alarm);
        BabyMonitorRoomStates.Worst([RoomState.Watching, RoomState.CameraLost]).Should().Be(RoomState.CameraLost);
        BabyMonitorRoomStates.Worst([RoomState.Watching, RoomState.Starting]).Should().Be(RoomState.Starting);
        BabyMonitorRoomStates.Worst([]).Should().Be(RoomState.Idle);
    }

    [Theory]
    [InlineData(RoomState.Idle, false, true)]
    [InlineData(RoomState.FailedToLoad, false, false)]
    [InlineData(RoomState.Starting, true, false)]
    [InlineData(RoomState.Watching, true, false)]
    [InlineData(RoomState.Alarm, true, false)]
    [InlineData(RoomState.CameraLost, true, false)]
    [InlineData(RoomState.Offline, true, false)]
    public void A_live_room_has_a_stop_and_only_an_idle_room_fetches_a_still(RoomState state, bool live, bool fetchesStill)
    {
        BabyMonitorRoomStates.IsLive(state).Should().Be(live);
        BabyMonitorRoomStates.FetchesStill(state).Should().Be(fetchesStill);
    }

    [Theory]
    [InlineData(RoomState.Alarm)]
    [InlineData(RoomState.CameraLost)]
    [InlineData(RoomState.Offline)]
    public void A_room_in_trouble_is_never_reported_as_fine(RoomState state)
    {
        var status = BabyMonitorRoomStates.Status(state, true, ReadinessLight.Green, ReadinessLight.Green, ReadinessLight.Green);

        status.Light.Should().Be(ReadinessLight.Red);
        status.Headline.Should().Be("Needs attention");
    }

    [Fact]
    public void A_failed_room_load_is_not_ready_to_watch()
    {
        var status = BabyMonitorRoomStates.Status(RoomState.FailedToLoad, false, ReadinessLight.Green, ReadinessLight.Green, ReadinessLight.Green);

        status.Light.Should().Be(ReadinessLight.Amber);
        status.Headline.Should().Be("Can't load your rooms");
    }

    [Fact]
    public void A_starting_room_is_not_yet_watching()
    {
        var status = BabyMonitorRoomStates.Status(RoomState.Starting, true, ReadinessLight.Green, ReadinessLight.Green, ReadinessLight.Green);

        status.Headline.Should().Be("Starting");
        status.Light.Should().NotBe(ReadinessLight.Green);
    }

    [Theory]
    [InlineData(RoomState.Watching, true, "Watching")]
    [InlineData(RoomState.Idle, false, "Ready to watch")]
    public void Only_healthy_rooms_with_green_lights_read_green(RoomState state, bool running, string headline)
    {
        var status = BabyMonitorRoomStates.Status(state, running, ReadinessLight.Green, ReadinessLight.Green, ReadinessLight.Green);

        status.Light.Should().Be(ReadinessLight.Green);
        status.Headline.Should().Be(headline);
    }

    [Fact]
    public void A_phone_wide_red_still_outranks_healthy_rooms()
    {
        var status = BabyMonitorRoomStates.Status(RoomState.Watching, true, ReadinessLight.Red, ReadinessLight.Green, ReadinessLight.Green);

        status.Light.Should().Be(ReadinessLight.Red);
        status.Headline.Should().Be("Needs attention");
    }
}
