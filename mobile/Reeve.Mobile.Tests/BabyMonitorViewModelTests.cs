using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.ViewModels.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorViewModelTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class Harness
    {
        public MutableTimeProvider Clock { get; } = new(Start);
        public ScriptedBabyMonitorApiClient Api { get; }
        public RecordingBabyMonitorSessions Sessions { get; } = new();
        public InMemoryBabyMonitorLocalStore Store { get; } = new() { FirstStartNoticesSeen = true };
        public FakeAppVisibility Visibility { get; } = new();
        public FakeNavigator Navigator { get; } = new();
        public FakeReeveApiClient Devices { get; } = new();
        public FakeSessionManager SessionManager { get; } = new();
        public FakeAlarmReadiness Readiness { get; } = new();
        public FakeRoomStillSource Stills { get; } = new();
        public FakeSettingsService Settings { get; } = new() { AutoPreviewCameras = true };

        public Harness() => Api = new ScriptedBabyMonitorApiClient(Clock);

        public List<BabyMonitorMyProfileResponse> Mine(int count)
        {
            var profiles = Enumerable.Range(1, count)
                .Select(n => new BabyMonitorMyProfileResponse(Guid.Parse($"aaaaaaaa-0000-0000-0000-{n:D12}"), $"Room {n}", Guid.Parse($"bbbbbbbb-0000-0000-0000-{n:D12}"), $"Camera {n}", false, false))
                .ToList();
            Api.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Ok(profiles);
            return profiles;
        }

        public BabyMonitorViewModel Build() => new(
            Api, Sessions, Store, Visibility, Navigator, Devices, SessionManager, new FakeMainThreadDispatcher(), Clock, Readiness, Stills, Settings, TimeZoneInfo.Utc);
    }

    private static MonitorSessionView Live(BabyMonitorMyProfileResponse profile, MonitorPhase phase = MonitorPhase.Active, LossKind? loss = null)
        => new(profile.Id, profile.Name, phase, null, loss, null, null, null, []);

    [Fact]
    public async Task Start_picks_the_rooms_that_ran_last_time_that_are_still_the_members()
    {
        var h = new Harness();
        var mine = h.Mine(3);
        h.Store.LastRun = [mine[1].Id, Guid.NewGuid()];
        var vm = h.Build();
        await vm.AppearingAsync();

        await vm.StartCommand.ExecuteAsync(null);

        h.Sessions.StartCalls.Single().Should().Equal(mine[1].Id);
    }

    [Fact]
    public async Task Start_falls_back_to_every_room_when_none_of_the_last_run_remains()
    {
        var h = new Harness();
        var mine = h.Mine(3);
        h.Store.LastRun = [Guid.NewGuid()];
        var vm = h.Build();
        await vm.AppearingAsync();

        await vm.StartCommand.ExecuteAsync(null);

        h.Sessions.StartCalls.Single().Should().Equal(mine.Select(profile => profile.Id));
    }

    [Fact]
    public async Task Start_never_asks_for_more_than_four_rooms()
    {
        var h = new Harness();
        var mine = h.Mine(6);
        var vm = h.Build();
        await vm.AppearingAsync();

        await vm.StartCommand.ExecuteAsync(null);

        h.Sessions.StartCalls.Single().Should().Equal(mine.Take(4).Select(profile => profile.Id));
    }

    [Fact]
    public async Task A_refused_start_says_up_to_four_rooms_at_once()
    {
        var h = new Harness();
        h.Mine(2);
        h.Sessions.RefuseFromEnd = 1;
        var vm = h.Build();
        await vm.AppearingAsync();

        await vm.StartCommand.ExecuteAsync(null);

        vm.Message.Should().Be("Up to four rooms at once. Not started: Room 2");
    }

    [Fact]
    public async Task A_profile_row_starts_a_stopped_room_and_stops_a_running_one()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        var vm = h.Build();
        await vm.AppearingAsync();

        await vm.Profiles[0].ToggleCommand.ExecuteAsync(null);
        h.Sessions.StartCalls.Single().Should().Equal(mine[0].Id);

        h.Sessions.Snapshot = [Live(mine[0])];
        await vm.Profiles[0].ToggleCommand.ExecuteAsync(null);
        h.Sessions.StopCalls.Should().Equal(mine[0].Id);
    }

    [Fact]
    public async Task Stop_all_stops_every_room_as_a_user_action_within_three_seconds()
    {
        var h = new Harness();
        var vm = h.Build();

        await vm.StopAllCommand.ExecuteAsync(null);

        h.Sessions.StopAllCalls.Should().Equal([(StopReason.User, TimeSpan.FromSeconds(3))]);
    }

    [Fact]
    public async Task A_hidden_app_gives_every_tile_a_blank_page_and_showing_it_again_restores_the_picture()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1])];
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.Tiles.Should().HaveCount(2);
        vm.Tiles.Should().NotBeEmpty().And.OnlyContain(tile => tile.PictureUrl.StartsWith("https://", StringComparison.Ordinal));

        h.Visibility.Set(false);
        vm.Tiles.Should().NotBeEmpty().And.OnlyContain(tile => tile.PictureUrl == "about:blank");

        h.Visibility.Set(true);
        vm.Tiles.Should().NotBeEmpty().And.OnlyContain(tile => tile.PictureUrl.StartsWith("https://", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Leaving_the_page_blanks_the_pictures_even_while_the_app_is_visible()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Sessions.Snapshot = [Live(mine[0])];
        var vm = h.Build();
        await vm.AppearingAsync();

        vm.Disappearing();

        vm.Tiles.Single().PictureUrl.Should().Be("about:blank");
    }

    [Fact]
    public async Task The_audio_toggle_adds_the_audio_parameter_to_that_tile_only()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1])];
        var vm = h.Build();
        await vm.AppearingAsync();

        vm.Tiles[0].AudioOn = true;

        vm.Tiles[0].PictureUrl.Should().EndWith("?audio=1");
        vm.Tiles[1].PictureUrl.Should().NotContain("audio");
    }

    [Fact]
    public async Task A_state_change_updates_the_tile_in_place_instead_of_rebuilding_it()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Sessions.Snapshot = [Live(mine[0])];
        var vm = h.Build();
        await vm.AppearingAsync();
        var tile = vm.Tiles.Single();

        h.Sessions.Snapshot = [Live(mine[0], MonitorPhase.ConnectionLost, LossKind.NoServer)];
        h.Sessions.RaiseChanged();

        vm.Tiles.Single().Should().BeSameAs(tile);
        tile.AlarmText.Should().Contain("Not watching");
    }

    [Fact]
    public async Task A_room_that_stops_loses_its_tile()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1])];
        var vm = h.Build();
        await vm.AppearingAsync();

        h.Sessions.Snapshot = [Live(mine[1])];
        h.Sessions.RaiseChanged();

        vm.Tiles.Select(tile => tile.ProfileId).Should().Equal(mine[1].Id);
    }

    [Fact]
    public async Task A_disabled_monitor_shows_the_operator_notice_and_no_rooms()
    {
        var h = new Harness();
        h.Api.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.Disabled);
        var vm = h.Build();

        await vm.AppearingAsync();

        vm.IsDisabled.Should().BeTrue();
        vm.IsAvailable.Should().BeFalse();
        vm.Message.Should().Be(BabyMonitorViewModel.TurnedOffMessage);
        vm.Profiles.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_profile_load_keeps_the_last_rooms()
    {
        var h = new Harness();
        h.Mine(2);
        var vm = h.Build();
        await vm.AppearingAsync();

        h.Api.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.NetworkFailure);
        await vm.LoadProfilesAsync();

        vm.Profiles.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_first_start_opens_the_readiness_notices_once()
    {
        var h = new Harness();
        h.Store.FirstStartNoticesSeen = false;
        var vm = h.Build();

        await vm.AppearingAsync();
        await vm.AppearingAsync();

        h.Navigator.Routes.Count(route => route == "baby-monitor-readiness").Should().Be(1);
    }

    [Fact]
    public async Task Once_the_notices_were_seen_the_screen_does_not_open_them()
    {
        var h = new Harness();
        var vm = h.Build();

        await vm.AppearingAsync();

        h.Navigator.Routes.Should().NotContain("baby-monitor-readiness");
    }

    [Theory]
    [InlineData(LossKind.NoServer, "lost")]
    [InlineData(LossKind.SignInRequired, "sign in")]
    public async Task A_server_or_sign_in_loss_turns_the_server_light_red_and_says_which_it_is(LossKind loss, string says)
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Sessions.Snapshot = [Live(mine[0], MonitorPhase.ConnectionLost, loss)];
        var vm = h.Build();

        await vm.AppearingAsync();

        vm.ServerLight.Should().Be(ReadinessLight.Red);
        vm.ServerText.Should().Contain(says);
        vm.EvaluatorLight.Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public async Task A_stale_evaluator_turns_only_the_evaluator_light_red()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Sessions.Snapshot = [Live(mine[0], MonitorPhase.ConnectionLost, LossKind.EvaluatorStale)];
        var vm = h.Build();

        await vm.AppearingAsync();

        vm.EvaluatorLight.Should().Be(ReadinessLight.Red);
        vm.ServerLight.Should().Be(ReadinessLight.Green);
    }

    [Theory]
    [InlineData(60, ReadinessLight.Amber)]
    [InlineData(25, ReadinessLight.Green)]
    public async Task The_readiness_line_follows_the_level_stored_on_the_phone(int level, ReadinessLight expected)
    {
        var h = new Harness();
        h.Readiness.Facts = h.Readiness.Facts with { AlarmVolume = 2, AlarmVolumeMax = 7 };
        h.Store.Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = level };
        var vm = h.Build();

        await vm.AppearingAsync();
        await vm.OpenReadinessCommand.ExecuteAsync(null);

        vm.ReadinessLight.Should().Be(expected);
    }

    [Fact]
    public async Task A_settings_read_that_throws_still_gives_the_readiness_line_a_light()
    {
        var h = new Harness();
        h.Store.SettingsReadThrows = new InvalidOperationException("prefs unreadable");
        var vm = h.Build();

        await vm.AppearingAsync();
        await vm.OpenReadinessCommand.ExecuteAsync(null);

        vm.ReadinessLight.Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public async Task The_readiness_line_shows_the_summary_light_and_opens_the_readiness_screen()
    {
        var h = new Harness();
        h.Readiness.Facts = h.Readiness.Facts with { AlarmVolume = 0 };
        var vm = h.Build();

        await vm.AppearingAsync();
        await vm.OpenReadinessCommand.ExecuteAsync(null);

        vm.ReadinessLight.Should().Be(ReadinessLight.Red);
        h.Navigator.Routes.Should().Contain("baby-monitor-readiness");
    }

    [Fact]
    public async Task A_changed_profile_set_reloads_the_rooms()
    {
        var h = new Harness();
        h.Mine(1);
        var vm = h.Build();
        await vm.AppearingAsync();

        h.Mine(3);
        h.Sessions.RaiseProfilesChanged(Guid.NewGuid());

        vm.Profiles.Should().HaveCount(3);
    }

    private static async Task<(Harness H, BabyMonitorViewModel Vm, List<BabyMonitorMyProfileResponse> Mine)> TwoRoomsAsync()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1])];
        var vm = h.Build();
        await vm.AppearingAsync();
        return (h, vm, mine);
    }

    [Fact]
    public async Task Full_screen_gives_one_room_the_screen_and_the_icon_again_gives_it_back()
    {
        var (_, vm, _) = await TwoRoomsAsync();

        vm.Tiles[1].ToggleFullScreenCommand.Execute(null);

        vm.FullScreenTile.Should().BeSameAs(vm.Tiles[1]);
        vm.IsFullScreen.Should().BeTrue();
        vm.Tiles.Select(tile => tile.IsShown).Should().Equal(false, true);

        vm.Tiles[1].ToggleFullScreenCommand.Execute(null);

        vm.IsFullScreen.Should().BeFalse();
        vm.Tiles.Should().NotBeEmpty().And.OnlyContain(tile => tile.IsShown && !tile.IsFullScreen);
    }

    [Fact]
    public async Task A_room_without_a_running_picture_cannot_go_full_screen()
    {
        var (h, vm, _) = await TwoRoomsAsync();
        h.Visibility.Set(false);

        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);

        vm.IsFullScreen.Should().BeFalse();
    }

    [Fact]
    public async Task A_ring_in_the_other_room_is_listed_over_the_full_screen_picture_and_can_be_acknowledged()
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);
        vm.ShowFullScreenAttention.Should().BeFalse();

        var episode = Guid.NewGuid();
        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1], MonitorPhase.Alarming) with { Ring = RingKind.Episode, OpenEpisodeId = episode, HasAlarm = true }];
        h.Sessions.RaiseChanged();

        vm.IsFullScreen.Should().BeTrue();
        vm.ShowFullScreenAttention.Should().BeTrue();
        vm.Attention.Should().ContainSingle().Which.Should().BeSameAs(vm.Tiles[1]);
        vm.Attention[0].ShowOkButton.Should().BeTrue();

        await vm.Attention[0].AcknowledgeCommand.ExecuteAsync(null);

        h.Sessions.AcknowledgeCalls.Should().Equal([(mine[1].Id, (Guid?)episode)]);
    }

    [Fact]
    public async Task A_failing_phone_shows_over_the_full_screen_picture()
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);

        h.Sessions.Snapshot = [Live(mine[0], MonitorPhase.ConnectionLost, LossKind.NoServer), Live(mine[1])];
        h.Sessions.RaiseChanged();

        vm.StripProblem.Should().NotBeNull();
        vm.Attention.Should().ContainSingle().Which.Should().BeSameAs(vm.Tiles[0]);
        vm.ShowFullScreenAttention.Should().BeTrue();
    }

    [Fact]
    public async Task The_full_screen_overlay_is_amber_for_a_readiness_line_alone_and_red_once_a_room_needs_a_look()
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);

        vm.ReadinessLight = ReadinessLight.Amber;
        vm.ShowFullScreenAttention.Should().BeTrue();
        vm.FullScreenSeverity.Should().Be(ReadinessLight.Amber);

        h.Sessions.Snapshot = [Live(mine[0], MonitorPhase.ConnectionLost, LossKind.NoServer), Live(mine[1])];
        h.Sessions.RaiseChanged();

        vm.FullScreenSeverity.Should().Be(ReadinessLight.Red);
    }

    [Fact]
    public async Task Collapsing_the_readiness_line_hides_it_for_the_session_but_never_a_room()
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);
        vm.ReadinessLight = ReadinessLight.Amber;
        vm.ShowFullScreenAttention.Should().BeTrue();

        vm.CollapseStripProblemCommand.Execute(null);

        vm.StripProblemShown.Should().BeFalse();
        vm.ShowFullScreenAttention.Should().BeFalse();

        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1], MonitorPhase.Alarming) with { Ring = RingKind.Episode, OpenEpisodeId = Guid.NewGuid(), HasAlarm = true }];
        h.Sessions.RaiseChanged();

        vm.ShowFullScreenAttention.Should().BeTrue();
        vm.Attention.Should().ContainSingle().Which.Should().BeSameAs(vm.Tiles[1]);
        vm.StripProblemShown.Should().BeFalse();
    }

    [Fact]
    public async Task A_collapsed_readiness_line_returns_when_its_severity_changes()
    {
        var (_, vm, _) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);
        vm.ReadinessLight = ReadinessLight.Amber;
        vm.CollapseStripProblemCommand.Execute(null);

        vm.ReadinessLight = ReadinessLight.Red;

        vm.StripProblemShown.Should().BeTrue();
        vm.ShowFullScreenAttention.Should().BeTrue();
    }

    [Fact]
    public async Task A_collapsed_readiness_line_returns_in_a_new_session()
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);
        vm.ReadinessLight = ReadinessLight.Amber;
        vm.CollapseStripProblemCommand.Execute(null);

        h.Sessions.Snapshot = [];
        h.Sessions.RaiseChanged();
        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1])];
        h.Sessions.RaiseChanged();

        vm.StripProblemShown.Should().BeTrue();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);
        vm.ShowFullScreenAttention.Should().BeTrue();
    }

    [Theory]
    [InlineData(BabyMonitorHealth.CameraOffline)]
    [InlineData(BabyMonitorHealth.NoPicture)]
    public async Task A_room_whose_camera_or_picture_is_lost_is_listed_over_the_full_screen_picture(string health)
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);

        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1]) with { State = new BabyMonitorStateResponse(mine[1].Id, Start, Start, null, [health], []) }];
        h.Sessions.RaiseChanged();

        vm.Attention.Should().ContainSingle().Which.Should().BeSameAs(vm.Tiles[1]);
        vm.ShowFullScreenAttention.Should().BeTrue();
    }

    [Fact]
    public async Task An_unanswered_alarm_whose_ring_stopped_stays_listed_with_OK_in_full_screen()
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);
        var episode = Guid.NewGuid();

        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1]) with { OpenEpisodeId = episode, HasAlarm = true }];
        h.Sessions.RaiseChanged();

        vm.Tiles[1].ShowOkButton.Should().BeTrue();
        vm.ShowFullScreenAttention.Should().BeTrue();
        vm.Attention.Should().Contain(vm.Tiles[1]);

        await vm.Attention[0].AcknowledgeCommand.ExecuteAsync(null);

        h.Sessions.AcknowledgeCalls.Should().Equal([(mine[1].Id, (Guid?)episode)]);
    }

    [Fact]
    public async Task Every_room_that_offers_OK_is_listed_over_the_full_screen_picture()
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);

        foreach (var phase in new[] { MonitorPhase.Active, MonitorPhase.Alarming, MonitorPhase.Starting })
        {
            h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1], phase) with { HasAlarm = true, Ring = phase == MonitorPhase.Alarming ? RingKind.Episode : null }];
            h.Sessions.RaiseChanged();

            vm.Tiles[1].ShowOkButton.Should().BeTrue();
            vm.Attention.Should().Contain(vm.Tiles[1], because: $"the room offers OK in phase {phase}");
        }
    }

    [Fact]
    public async Task A_quiet_room_is_not_listed_and_the_picture_icon_stays_while_it_is_full_screen()
    {
        var (h, vm, _) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);

        vm.Attention.Should().BeEmpty();
        vm.ShowFullScreenAttention.Should().BeFalse();

        h.Visibility.Set(false);
        vm.Tiles[0].ShowFullScreenButton.Should().BeTrue();
        vm.Tiles[1].ShowFullScreenButton.Should().BeFalse();
    }

    [Fact]
    public async Task Opening_the_readiness_screen_from_full_screen_leaves_full_screen_first()
    {
        var (h, vm, _) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);

        await vm.OpenReadinessCommand.ExecuteAsync(null);

        vm.IsFullScreen.Should().BeFalse();
        h.Navigator.Routes.Should().Contain("baby-monitor-readiness");
    }

    [Fact]
    public async Task The_full_screen_room_stopping_or_the_page_closing_leaves_full_screen()
    {
        var (h, vm, mine) = await TwoRoomsAsync();
        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);

        h.Sessions.Snapshot = [Live(mine[1])];
        h.Sessions.RaiseChanged();

        vm.IsFullScreen.Should().BeFalse();
        vm.Tiles.Should().NotBeEmpty().And.OnlyContain(tile => tile.IsShown);

        vm.Tiles[0].ToggleFullScreenCommand.Execute(null);
        vm.IsFullScreen.Should().BeTrue();
        vm.Disappearing();

        vm.IsFullScreen.Should().BeFalse();
    }
    [Fact]
    public async Task One_room_has_one_Start_button_that_says_what_it_does()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        var vm = h.Build();
        await vm.AppearingAsync();

        vm.HasManyProfiles.Should().BeFalse("one room needs no shared Start button");
        vm.Profiles.Single().ActionLabel.Should().Be("Start watching");

        h.Sessions.Snapshot = [Live(mine[0])];
        h.Sessions.RaiseChanged();

        vm.Profiles.Single().ActionLabel.Should().Be("Stop watching");
    }

    [Fact]
    public async Task Several_rooms_each_have_their_own_short_button_and_share_one_Start_last_rooms()
    {
        var h = new Harness();
        h.Mine(3);
        var vm = h.Build();
        await vm.AppearingAsync();

        vm.HasManyProfiles.Should().BeTrue();
        vm.Profiles.Select(row => row.ActionLabel).Should().NotBeEmpty().And.OnlyContain(label => label == "Start");
    }

    [Fact]
    public async Task A_member_with_no_rooms_is_told_so_and_a_member_with_rooms_is_not()
    {
        var empty = new Harness();
        empty.Mine(0);
        var vm = empty.Build();
        await vm.AppearingAsync();
        vm.ShowNoRooms.Should().BeTrue();
        vm.HasManyProfiles.Should().BeFalse();

        var some = new Harness();
        some.Mine(1);
        var other = some.Build();
        await other.AppearingAsync();
        other.ShowNoRooms.Should().BeFalse();
    }

    [Fact]
    public void Nothing_is_said_about_rooms_before_the_list_has_loaded()
    {
        var h = new Harness();
        h.Mine(0);

        h.Build().ShowNoRooms.Should().BeFalse();
    }

    [Fact]
    public async Task A_room_shows_its_latest_picture_before_Start_and_none_once_it_is_watched()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Stills.Pictures[mine[0].CameraDeviceId] = [1, 2, 3];
        var vm = h.Build();
        await vm.AppearingAsync();
        var row = vm.Profiles.Single();

        row.ShowStill.Should().BeTrue();
        row.ShowStillPlaceholder.Should().BeFalse();

        h.Sessions.Snapshot = [Live(mine[0])];
        h.Sessions.RaiseChanged();

        row.ShowStill.Should().BeFalse("the live picture is the room's tile now");
        row.ShowStillPlaceholder.Should().BeFalse();
    }

    [Fact]
    public async Task A_camera_with_no_picture_or_a_failing_source_leaves_a_placeholder_not_an_error()
    {
        var h = new Harness();
        h.Mine(2);
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.Profiles.Should().NotBeEmpty().And.OnlyContain(row => row.ShowStillPlaceholder && !row.ShowStill);

        var failing = new Harness();
        failing.Mine(1);
        failing.Stills.Throws = new HttpRequestException("down");
        var other = failing.Build();
        await other.AppearingAsync();

        other.Profiles.Single().ShowStillPlaceholder.Should().BeTrue();
        other.Message.Should().BeNull();
    }

    [Fact]
    public async Task A_room_that_stops_asks_for_a_fresh_picture()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Sessions.Snapshot = [Live(mine[0])];
        var vm = h.Build();
        await vm.AppearingAsync();
        var before = h.Stills.Requests.Count;

        h.Sessions.Snapshot = [];
        h.Sessions.RaiseChanged();

        h.Stills.Requests.Count.Should().Be(before + 1);
    }

    [Theory]
    [InlineData(ReadinessLight.Green, false, "Ready to watch")]
    [InlineData(ReadinessLight.Green, true, "Watching")]
    [InlineData(ReadinessLight.Amber, false, "Needs a look")]
    [InlineData(ReadinessLight.Red, false, "Not ready")]
    [InlineData(ReadinessLight.Red, true, "Needs attention")]
    public async Task The_status_card_reads_the_worst_phone_wide_light(ReadinessLight readiness, bool running, string headline)
    {
        var h = new Harness();
        var mine = h.Mine(1);
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.ReadinessLight = readiness;
        if (running)
        {
            h.Sessions.Snapshot = [Live(mine[0])];
            h.Sessions.RaiseChanged();
        }

        vm.StatusLight.Should().Be(readiness);
        vm.StatusHeadline.Should().Be(headline);
    }

    [Fact]
    public async Task A_lost_server_turns_the_status_card_red_even_when_readiness_is_fine()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Sessions.Snapshot = [Live(mine[0], MonitorPhase.ConnectionLost, LossKind.NoServer)];
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.ReadinessLight = ReadinessLight.Green;

        vm.StatusLight.Should().Be(ReadinessLight.Red);
        vm.StatusHeadline.Should().Be("Needs attention");
    }

    private static BabyMonitorMyProfileResponse Orphan(string name = "Nursery")
        => new(Guid.NewGuid(), name, Guid.NewGuid(), "Cam", false, false);

    [Fact]
    public async Task Start_last_rooms_starts_the_last_run_subset_and_the_label_says_so()
    {
        var h = new Harness();
        var mine = h.Mine(3);
        h.Store.LastRun = [mine[2].Id];
        var vm = h.Build();
        await vm.AppearingAsync();

        await vm.StartCommand.ExecuteAsync(null);

        BabyMonitorViewModel.StartLabel.Should().Be("Start last rooms");
        h.Sessions.StartCalls.Single().Should().Equal(mine[2].Id);
        vm.Message.Should().BeNull("nothing was left out");
    }

    [Fact]
    public async Task A_start_over_the_limit_names_the_rooms_it_left_out()
    {
        var h = new Harness();
        var mine = h.Mine(6);
        var vm = h.Build();
        await vm.AppearingAsync();

        await vm.StartCommand.ExecuteAsync(null);

        vm.Message.Should().StartWith(BabyMonitorViewModel.TooManyMessage).And.Contain("Room 5").And.Contain("Room 6");
        vm.Message.Should().NotContain("Room 4");
        h.Sessions.StartCalls.Single().Should().HaveCount(4);
        mine.Should().HaveCount(6);
    }

    [Fact]
    public async Task Stop_all_is_reachable_whenever_a_session_runs_and_hidden_when_none_does()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.ShowStopAll.Should().BeFalse();

        h.Sessions.Snapshot = [Live(mine[0])];
        h.Sessions.RaiseChanged();

        vm.ShowStopAll.Should().BeTrue("exactly one row still gets a Stop all");
    }

    [Fact]
    public async Task A_live_session_can_be_stopped_when_the_room_list_failed_to_load()
    {
        var h = new Harness();
        var orphan = Orphan();
        h.Api.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.NetworkFailure);
        h.Sessions.Snapshot = [Live(orphan)];
        var vm = h.Build();
        await vm.AppearingAsync();

        vm.Profiles.Should().BeEmpty();
        vm.ShowStopAll.Should().BeTrue();
        await vm.StopAllCommand.ExecuteAsync(null);
        h.Sessions.StopAllCalls.Should().HaveCount(1);
    }

    [Fact]
    public async Task Start_last_rooms_shows_from_two_rooms_and_not_for_one_or_a_disabled_feature()
    {
        var one = new Harness();
        one.Mine(1);
        var single = one.Build();
        await single.AppearingAsync();
        single.ShowStart.Should().BeFalse();

        var many = new Harness();
        many.Mine(2);
        var several = many.Build();
        await several.AppearingAsync();
        several.ShowStart.Should().BeTrue();

        many.Api.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.Disabled);
        await several.LoadProfilesAsync();
        several.ShowStart.Should().BeFalse();
    }

    [Fact]
    public async Task A_ringing_room_is_not_reported_as_fine()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Sessions.Snapshot = [Live(mine[0], MonitorPhase.Alarming)];
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.ReadinessLight = ReadinessLight.Green;

        vm.StatusLight.Should().Be(ReadinessLight.Red);
        vm.StatusHeadline.Should().Be("Needs attention");
    }

    [Fact]
    public async Task A_room_lost_to_camera_health_is_not_reported_as_fine()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1], MonitorPhase.ConnectionLost, LossKind.CameraOffline)];
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.ReadinessLight = ReadinessLight.Green;

        vm.StatusLight.Should().Be(ReadinessLight.Red);
        vm.WorstRoom.Should().Be(RoomState.CameraLost);
    }

    [Fact]
    public async Task Healthy_watching_rooms_still_read_green()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        h.Sessions.Snapshot = [Live(mine[0]), Live(mine[1])];
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.ReadinessLight = ReadinessLight.Green;

        vm.StatusLight.Should().Be(ReadinessLight.Green);
        vm.StatusHeadline.Should().Be("Watching");
    }

    [Fact]
    public async Task Rooms_that_failed_to_load_are_not_ready_to_watch_and_a_later_success_clears_it()
    {
        var h = new Harness();
        h.Api.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.NetworkFailure);
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.ReadinessLight = ReadinessLight.Green;

        vm.Message.Should().NotBeNull();
        vm.StatusHeadline.Should().Be("Can't load your rooms");
        vm.StatusLight.Should().NotBe(ReadinessLight.Green);

        h.Mine(1);
        await vm.LoadProfilesAsync();

        vm.StatusHeadline.Should().Be("Ready to watch");
    }

    [Fact]
    public async Task A_starting_room_does_not_read_as_watching()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Sessions.Snapshot = [Live(mine[0], MonitorPhase.Starting)];
        var vm = h.Build();
        await vm.AppearingAsync();
        vm.ReadinessLight = ReadinessLight.Green;

        vm.StatusHeadline.Should().Be("Starting");
    }

    [Fact]
    public async Task No_still_is_fetched_for_a_room_that_is_already_watched()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        h.Sessions.Snapshot = [Live(mine[0])];
        var vm = h.Build();

        await vm.AppearingAsync();

        h.Stills.Requests.Should().Equal(mine[1].CameraDeviceId);
    }

    [Fact]
    public async Task The_still_says_when_it_was_taken_and_a_room_without_one_says_nothing()
    {
        var h = new Harness();
        var mine = h.Mine(2);
        h.Stills.Pictures[mine[0].CameraDeviceId] = [1];
        var vm = h.Build();

        await vm.AppearingAsync();

        vm.Profiles[0].StillCaption.Should().Be("Last picture 12:00");
        vm.Profiles[1].StillCaption.Should().BeEmpty();
    }

    [Fact]
    public async Task Appearing_again_fetches_a_fresh_picture_with_a_new_time()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Stills.Pictures[mine[0].CameraDeviceId] = [1];
        var vm = h.Build();
        await vm.AppearingAsync();
        var firstFetches = h.Stills.Requests.Count;

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await vm.AppearingAsync();

        h.Stills.Requests.Count.Should().Be(firstFetches + 1);
        vm.Profiles.Single().StillCaption.Should().Be("Last picture 12:05");
    }

    [Fact]
    public async Task A_stop_that_lands_during_the_first_fetch_still_gets_a_fresh_picture()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        var gate = new TaskCompletionSource();
        var row = new BabyMonitorProfileRow(mine[0], new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() => Task.CompletedTask), h.Clock, TimeZoneInfo.Utc);
        row.AutoPreview = true;
        var source = new GatedStill(gate.Task);

        var first = row.LoadStillAsync(source);
        row.State = RoomState.Watching;
        row.State = RoomState.Idle;
        var second = row.LoadStillAsync(source);
        gate.SetResult();
        await Task.WhenAll(first, second);

        source.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_row_that_is_being_watched_does_not_fetch_when_asked()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        var row = new BabyMonitorProfileRow(mine[0], new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() => Task.CompletedTask), h.Clock, TimeZoneInfo.Utc)
        {
            State = RoomState.Watching,
        };

        await row.LoadStillAsync(h.Stills);

        h.Stills.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task With_auto_preview_off_an_idle_room_asks_for_no_picture_until_Show_picture()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Settings.AutoPreviewCameras = false;
        h.Stills.Pictures[mine[0].CameraDeviceId] = [1];
        var vm = h.Build();

        await vm.AppearingAsync();
        h.Stills.Requests.Should().BeEmpty();
        vm.Profiles.Single().ShowStillPlaceholder.Should().BeTrue();

        await vm.Profiles.Single().ShowPictureCommand!.ExecuteAsync(null);

        h.Stills.Requests.Should().ContainSingle();
        vm.Profiles.Single().ShowStill.Should().BeTrue();
    }

    [Fact]
    public async Task Leaving_the_page_drops_a_picture_that_was_asked_for()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Settings.AutoPreviewCameras = false;
        h.Stills.Pictures[mine[0].CameraDeviceId] = [1];
        var vm = h.Build();
        await vm.AppearingAsync();
        await vm.Profiles.Single().ShowPictureCommand!.ExecuteAsync(null);

        vm.Disappearing();
        h.Stills.Requests.Clear();
        await vm.AppearingAsync();

        vm.Profiles.Single().ShowStill.Should().BeFalse();
        h.Stills.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task With_auto_preview_on_an_idle_room_fetches_its_picture_on_appearing()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        h.Stills.Pictures[mine[0].CameraDeviceId] = [1];
        var vm = h.Build();

        await vm.AppearingAsync();

        h.Stills.Requests.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_picture_released_while_it_is_on_the_way_is_not_put_back()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        var gate = new TaskCompletionSource();
        var row = new BabyMonitorProfileRow(mine[0], new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() => Task.CompletedTask), h.Clock, TimeZoneInfo.Utc);
        row.RequestPicture();

        var load = row.LoadStillAsync(new GatedStill(gate.Task));
        row.ReleasePicture();
        gate.SetResult();
        await load;

        row.HasStill.Should().BeFalse();
    }

    [Fact]
    public void Show_picture_is_offered_only_to_an_idle_room()
    {
        var h = new Harness();
        var mine = h.Mine(1);
        var row = new BabyMonitorProfileRow(mine[0], new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() => Task.CompletedTask), h.Clock, TimeZoneInfo.Utc);

        row.CanShowPicture.Should().BeTrue();
        row.State = RoomState.FailedToLoad;
        row.CanShowPicture.Should().BeFalse();
        row.State = RoomState.Offline;
        row.CanShowPicture.Should().BeFalse();
    }

    private sealed class GatedStill(Task gate) : IRoomStillSource
    {
        public int Calls { get; private set; }

        public async Task<byte[]?> GetAsync(Guid cameraDeviceId, CancellationToken cancellationToken)
        {
            Calls++;
            await gate;
            return [1];
        }
    }
}
