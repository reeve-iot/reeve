using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels.BabyMonitor;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorTileViewModelTests
{
    private static readonly Guid ProfileId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid CameraId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class Harness
    {
        public RecordingBabyMonitorSessions Sessions { get; } = new();
        public FakeReeveApiClient Devices { get; } = new();
        public MutableTimeProvider Clock { get; } = new(Start);
        public List<DeviceCommand> Commands { get; } = [];
        public List<Guid> CommandTargets { get; } = [];
        public int DeviceReads { get; private set; }
        public bool PanCritical { get; set; }

        public Harness()
        {
            Devices.DeviceHandler = (_, _) =>
            {
                DeviceReads++;
                return Task.FromResult(PanTiltCamera(PanCritical));
            };
            Devices.SendCanonicalCommandHandler = (id, command, _) =>
            {
                Commands.Add(command);
                CommandTargets.Add(id);
                return Task.FromResult(new DeviceCommandResponse(Guid.NewGuid(), id, command.Values[0].Key, "Accepted", null, Start, Start));
            };
        }

        public BabyMonitorTileViewModel Tile(bool canControl) => new(
            ProfileId, "Jamie", CameraId, "Nursery", canControl, Sessions, Devices, () => "https://home.example.com",
            Clock, new FakeMainThreadDispatcher(), TimeZoneInfo.Utc);
    }

    private static TypedDeviceDetailResponse PanTiltCamera(bool panCritical = false)
    {
        var id = CameraId;
        CapabilityAvailability[] capabilities =
        [
            new("camera.pan", CapabilityKind.Number, true, "Pan", Min: -170, Max: 170, Unit: "degree", IsCritical: panCritical),
            new("camera.tilt", CapabilityKind.Number, true, "Tilt", Min: -15, Max: 24, Unit: "degree"),
        ];
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["camera.pan"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 0),
            ["camera.tilt"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 0),
        };
        return new TypedDeviceDetailResponse(
            id, $"source-{id:N}", "Nursery", "Camera", "Online",
            Guid.NewGuid(), "Nursery", Guid.NewGuid(), "cameras", "Cameras",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh",
            JsonSerializer.Deserialize<JsonElement>("{}"), true, [],
            new EffectiveDeviceAccessResponse(id, true, true, "role", null),
            [], [],
            new CapabilityAvailabilityDescriptor(DeviceType.Camera, capabilities),
            state);
    }

    private static MonitorSessionView View(
        MonitorPhase phase = MonitorPhase.Active,
        IReadOnlyCollection<string>? health = null,
        bool hasAlarm = false,
        Guid? openEpisode = null,
        RingKind? ring = null)
        => new(
            ProfileId, "Jamie", phase, ring, null,
            new BabyMonitorStateResponse(ProfileId, Start, Start, null, health ?? [], []),
            openEpisode, null, [], hasAlarm);

    [Fact]
    public async Task A_tile_without_camera_control_gets_no_pad_and_never_reads_the_camera()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: false);

        await tile.EnsurePadAsync();

        tile.HasPad.Should().BeFalse();
        h.DeviceReads.Should().Be(0);
    }

    [Fact]
    public async Task A_pad_press_sends_one_command_carrying_both_axes()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: true);

        await tile.EnsurePadAsync();
        tile.HasPad.Should().BeTrue();
        tile.PadRow!.PanRightCommand.Execute(null);
        tile.PadRow.TiltUpCommand.Execute(null);
        h.Clock.Advance(CameraPtzPadRow.CommitDebounce + TimeSpan.FromMilliseconds(1));

        h.Commands.Should().ContainSingle().Which.Values.Select(value => value.Key)
            .Should().BeEquivalentTo(["camera.pan", "camera.tilt"]);
    }

    [Fact]
    public async Task A_pad_does_not_aim_an_axis_the_user_marked_critical()
    {
        var h = new Harness { PanCritical = true };
        var tile = h.Tile(canControl: true);

        await tile.EnsurePadAsync();
        tile.PadRow!.CanPan.Should().BeFalse();
        tile.PadRow.PanRightCommand.Execute(null);
        tile.PadRow.CentreCommand.Execute(null);
        h.Clock.Advance(CameraPtzPadRow.CommitDebounce + TimeSpan.FromMilliseconds(1));

        h.Commands.Should().BeEmpty("a critical axis has no confirm inside the monitor, so the pad leaves it alone");
    }

    [Fact]
    public async Task A_camera_that_cannot_be_read_leaves_the_tile_without_a_pad()
    {
        var h = new Harness();
        h.Devices.DeviceHandler = (_, _) => throw new ApiException(500, "boom");
        var tile = h.Tile(canControl: true);

        await tile.EnsurePadAsync();

        tile.HasPad.Should().BeFalse();
    }

    [Fact]
    public void The_picture_light_is_green_without_a_no_picture_reason_and_red_with_it()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: false);

        tile.Apply(View());
        tile.PictureLight.Should().Be(ReadinessLight.Green);

        tile.Apply(View(health: [BabyMonitorHealth.NoPicture]));
        tile.PictureLight.Should().Be(ReadinessLight.Red);
        tile.CameraLight.Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public void The_camera_light_is_red_only_for_a_camera_offline_reason()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: false);

        tile.Apply(View(health: [BabyMonitorHealth.CameraOffline]));

        tile.CameraLight.Should().Be(ReadinessLight.Red);
        tile.PictureLight.Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public void The_answer_buttons_follow_the_alarm_notification_and_the_test_button_follows_a_running_monitor()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: false);

        tile.Apply(View(MonitorPhase.Starting));
        tile.ShowOkButton.Should().BeFalse();
        tile.ShowTestButton.Should().BeFalse();

        tile.Apply(View());
        tile.ShowTestButton.Should().BeTrue();

        tile.Apply(View(MonitorPhase.Alarming, hasAlarm: true, ring: RingKind.Episode));
        tile.ShowOkButton.Should().BeTrue();
        tile.ShowTestButton.Should().BeFalse();

        tile.Apply(View(MonitorPhase.ConnectionLost));
        tile.ShowTestButton.Should().BeFalse();
    }

    private static BabyMonitorMyProfileResponse Profile(Guid camera, bool canControl)
        => new(ProfileId, "Jamie", camera, "Camera", canControl, false);

    [Fact]
    public async Task A_pad_is_dropped_when_camera_control_is_revoked()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: true);
        await tile.EnsurePadAsync();
        tile.HasPad.Should().BeTrue();

        tile.SetProfile(Profile(CameraId, canControl: false));
        await tile.EnsurePadAsync();

        tile.HasPad.Should().BeFalse();
    }

    [Fact]
    public async Task A_pad_follows_the_camera_when_the_profile_points_at_another_one()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: true);
        await tile.EnsurePadAsync();
        var other = Guid.NewGuid();

        tile.SetProfile(Profile(other, canControl: true));
        tile.HasPad.Should().BeFalse();
        await tile.EnsurePadAsync();
        tile.PadRow!.PanRightCommand.Execute(null);
        tile.PadRow.TiltUpCommand.Execute(null);
        h.Clock.Advance(CameraPtzPadRow.CommitDebounce + TimeSpan.FromMilliseconds(1));

        h.CommandTargets.Should().ContainSingle().Which.Should().Be(other);
    }

    [Fact]
    public async Task A_pad_read_that_finishes_after_the_camera_changed_is_discarded()
    {
        var h = new Harness();
        var release = new TaskCompletionSource<TypedDeviceDetailResponse>();
        h.Devices.DeviceHandler = (_, _) => release.Task;
        var tile = h.Tile(canControl: true);
        var pending = tile.EnsurePadAsync();

        tile.SetProfile(Profile(Guid.NewGuid(), canControl: true));
        release.SetResult(PanTiltCamera());
        await pending;

        tile.HasPad.Should().BeFalse();
    }

    [Fact]
    public void Changing_only_camera_control_leaves_the_picture_alone()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: true);
        var raised = new List<string?>();
        tile.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        tile.SetProfile(Profile(CameraId, canControl: false));

        raised.Should().NotContain(nameof(BabyMonitorTileViewModel.PictureUrl));
    }

    [Fact]
    public async Task The_buttons_ask_the_monitor_for_this_profile_and_its_open_episode()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: false);
        var episode = Guid.NewGuid();
        tile.Apply(View(MonitorPhase.Alarming, hasAlarm: true, openEpisode: episode, ring: RingKind.Episode));

        await tile.AcknowledgeCommand.ExecuteAsync(null);
        await tile.TestAlarmCommand.ExecuteAsync(null);

        h.Sessions.AcknowledgeCalls.Should().Equal([(ProfileId, (Guid?)episode)]);
        h.Sessions.TestCalls.Should().Equal(ProfileId);
    }

    [Fact]
    public void A_ring_for_broken_monitoring_offers_ok_and_says_that_nobody_hears_the_room()
    {
        var tile = new Harness().Tile(canControl: false);

        tile.Apply(View(MonitorPhase.ConnectionLost, [BabyMonitorReasons.NotListening], ring: RingKind.Lost));
        tile.ShowOkButton.Should().BeTrue();
        tile.AttentionText.Should().Contain("nobody hears").And.NotContain("alarm not answered");

        tile.Apply(View(MonitorPhase.ConnectionLost, [BabyMonitorReasons.NotListening]));
        tile.ShowOkButton.Should().BeFalse();
    }

    [Fact]
    public void A_lost_connection_says_the_room_is_not_watched()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: false);

        tile.Apply(View(MonitorPhase.ConnectionLost));

        tile.AlarmText.Should().Contain("Not watching");
        tile.AlarmLight.Should().Be(ReadinessLight.Red);
    }

    [Fact]
    public void The_picture_is_blank_until_it_is_active_and_sound_adds_the_audio_parameter()
    {
        var h = new Harness();
        var tile = h.Tile(canControl: false);

        tile.PictureUrl.Should().Be("about:blank");

        tile.PictureActive = true;
        tile.PictureUrl.Should().Be($"https://home.example.com/embed/camera/{CameraId}");

        tile.AudioOn = true;
        tile.PictureUrl.Should().Be($"https://home.example.com/embed/camera/{CameraId}?audio=1");

        tile.PictureActive = false;
        tile.PictureUrl.Should().Be("about:blank");
    }
}
