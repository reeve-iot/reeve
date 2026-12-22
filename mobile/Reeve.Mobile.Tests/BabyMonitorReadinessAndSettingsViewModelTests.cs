using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.ViewModels.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorReadinessViewModelTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class Harness
    {
        public FakeAlarmReadiness Readiness { get; } = new();
        public ScriptedBabyMonitorApiClient Api { get; } = new(new MutableTimeProvider(Start));
        public InMemoryBabyMonitorLocalStore Store { get; } = new();
        public FakeNavigator Navigator { get; } = new();

        public BabyMonitorReadinessViewModel Build() => new(Readiness, Api, Store, Navigator);
    }

    [Fact]
    public async Task The_screen_shows_every_item_and_the_worst_light()
    {
        var h = new Harness();
        h.Readiness.Facts = h.Readiness.Facts with { IgnoringBatteryOptimizations = false };
        var vm = h.Build();

        await vm.AppearingAsync();

        vm.Summary.Should().Be(ReadinessLight.Red);
        vm.Items.Should().Contain(row => row.Item.Id == AlarmReadinessEvaluator.BatteryId && row.HasFix);
    }

    [Fact]
    public async Task A_fix_button_asks_for_that_fix_and_reads_the_phone_again()
    {
        var h = new Harness();
        h.Readiness.Facts = h.Readiness.Facts with { AlarmVolume = 0 };
        var vm = h.Build();
        await vm.AppearingAsync();

        h.Readiness.Facts = h.Readiness.Facts with { AlarmVolume = 4 };
        await vm.Items.Single(row => row.Item.Id == AlarmReadinessEvaluator.VolumeId).FixCommand!.ExecuteAsync(null);

        h.Readiness.Fixes.Should().Equal(ReadinessFix.AlarmVolume);
        vm.Summary.Should().Be(ReadinessLight.Green);
    }

    [Fact]
    public async Task First_start_mode_shows_the_notices_until_got_it_which_records_it_and_closes()
    {
        var h = new Harness();
        var vm = h.Build();

        await vm.AppearingAsync();
        vm.IsFirstStart.Should().BeTrue();
        BabyMonitorReadinessViewModel.FirstStartNotices.Should().HaveCount(3);

        await vm.GotItCommand.ExecuteAsync(null);

        h.Store.FirstStartNoticesSeen.Should().BeTrue();
        vm.IsFirstStart.Should().BeFalse();
        h.Navigator.Routes.Should().Contain("back");
    }

    [Fact]
    public async Task After_the_notices_were_seen_the_screen_is_not_in_first_start_mode()
    {
        var h = new Harness();
        h.Store.FirstStartNoticesSeen = true;
        var vm = h.Build();

        await vm.AppearingAsync();

        vm.IsFirstStart.Should().BeFalse();
    }

    [Fact]
    public async Task The_volume_light_follows_the_level_stored_on_the_phone()
    {
        var h = new Harness();
        h.Readiness.Facts = h.Readiness.Facts with { AlarmVolume = 2, AlarmVolumeMax = 7 };
        h.Store.Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = 60 };
        var vm = h.Build();
        await vm.AppearingAsync();

        vm.Items.Single(row => row.Item.Id == AlarmReadinessEvaluator.VolumeId).Item.Light.Should().Be(ReadinessLight.Amber);

        h.Store.Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = 25 };
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Items.Single(row => row.Item.Id == AlarmReadinessEvaluator.VolumeId).Item.Light.Should().Be(ReadinessLight.Green);

        h.Store.Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = 0 };
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Items.Single(row => row.Item.Id == AlarmReadinessEvaluator.VolumeId).Item
            .Should().Match<ReadinessItem>(item => item.Light == ReadinessLight.Amber && item.Detail.Contains("no sound"));
    }

    [Fact]
    public async Task A_settings_read_that_throws_still_shows_the_screen()
    {
        var h = new Harness();
        h.Store.SettingsReadThrows = new InvalidOperationException("prefs unreadable");
        var vm = h.Build();

        await vm.AppearingAsync();

        vm.IsLoaded.Should().BeTrue();
        vm.Items.Should().Contain(row => row.Item.Id == AlarmReadinessEvaluator.VolumeId);
    }

    [Fact]
    public async Task An_unreadable_phone_reports_it_instead_of_throwing()
    {
        var h = new Harness();
        h.Readiness.ReadThrows = new InvalidOperationException("binder died");
        var vm = h.Build();

        var act = () => vm.AppearingAsync();

        await act.Should().NotThrowAsync();
        vm.IsLoaded.Should().BeFalse();
    }
}

public sealed class BabyMonitorSettingsViewModelTests
{
    [Fact]
    public async Task A_change_is_written_to_the_phone_store()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.SoundEnabled = false;
        vm.SoundIndex = (int)AlarmSound.Pulse;
        vm.AutoStopEnabled = true;
        vm.AutoStopTime = new TimeSpan(6, 30, 0);

        store.Settings.Should().Be(new BabyMonitorPhoneSettings(AlarmStyle.VibrationOnly, AlarmSound.Pulse, new TimeOnly(6, 30)));
    }

    [Fact]
    public async Task An_auto_stop_change_reaches_the_running_monitor_after_it_is_stored_and_other_changes_do_not()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var autoStop = new RecordingAutoStop { StoredAtCall = () => store.Settings.AutoStopAt };
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), autoStop);
        await vm.AppearingAsync();

        vm.AutoStopEnabled = true;
        vm.AutoStopTime = new TimeSpan(6, 30, 0);
        vm.SoundEnabled = false;
        vm.AutoStopEnabled = false;

        autoStop.Changes.Should().Equal(
            [(new TimeOnly(7, 0), new TimeOnly(7, 0)), (new TimeOnly(6, 30), new TimeOnly(6, 30)), (null, null)],
            "a run that starts meanwhile reads the store, so the store is written first");
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(7.0, 7)]
    [InlineData(25.0, 25)]
    [InlineData(26.0, 30)]
    [InlineData(34.6, 75)]
    [InlineData(40.0, 100)]
    [InlineData(99.0, 100)]
    public async Task The_slider_position_is_written_to_the_store_as_that_positions_percent(double slider, int expected)
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.VolumeSlider = slider;

        store.Settings.VolumePercent.Should().Be(expected);
        vm.VolumeSlider.Should().Be(AlarmVolume.PositionOf(expected));
        vm.VolumeText.Should().Be($"{expected} %");
        vm.VolumeEntry.Should().Be(expected.ToString());
    }

    [Fact]
    public async Task Moving_the_slider_between_positions_tells_the_slider_to_snap_back()
    {
        var vm = new BabyMonitorSettingsViewModel(new InMemoryBabyMonitorLocalStore(), new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.VolumeSlider = 30;
        var raised = new List<string?>();
        vm.PropertyChanged += (_, args) => raised.Add(args.PropertyName);

        vm.VolumeSlider = 30.4;

        raised.Should().Contain(nameof(BabyMonitorSettingsViewModel.VolumeSlider));
        vm.VolumeSlider.Should().Be(30);
    }

    [Fact]
    public async Task A_drag_shows_the_step_but_writes_nothing_and_does_not_move_the_thumb_until_release()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, args) => raised.Add(args.PropertyName);

        vm.VolumeDragStartedCommand.Execute(null);
        vm.VolumeSlider = 30.4;
        vm.VolumeSlider = 33.6;

        store.Settings.VolumePercent.Should().Be(AlarmVolume.DefaultPercent);
        raised.Should().NotContain(nameof(BabyMonitorSettingsViewModel.VolumeSlider));
        vm.VolumeText.Should().Be("70 %");

        vm.VolumeDragCompletedCommand.Execute(null);

        store.Settings.VolumePercent.Should().Be(70);
        vm.VolumeSlider.Should().Be(AlarmVolume.PositionOf(70));
        raised.Should().Contain(nameof(BabyMonitorSettingsViewModel.VolumeSlider));
    }

    [Theory]
    [InlineData("37", 37)]
    [InlineData("0", 0)]
    [InlineData("100", 100)]
    [InlineData(" 42 ", 42)]
    [InlineData("007", 7)]
    public async Task A_typed_integer_is_stored_at_once_as_typed_and_shown_on_the_nearest_slider_position(string typed, int expected)
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.VolumeEntry = typed;

        store.Settings.VolumePercent.Should().Be(expected);
        vm.VolumeText.Should().Be($"{expected} %");
        vm.VolumeEntry.Should().Be(typed);
        vm.VolumeSlider.Should().Be(AlarmVolume.PositionOf(expected));
    }

    [Fact]
    public async Task A_number_typed_digit_by_digit_is_stored_after_every_valid_step_without_any_commit()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.VolumeEntry = "3";
        store.Settings.VolumePercent.Should().Be(3);

        vm.VolumeEntry = "37";
        store.Settings.VolumePercent.Should().Be(37);
        vm.VolumePercent.Should().Be(37);
    }

    [Fact]
    public async Task A_typed_level_plays_in_Preview_without_any_Done_or_focus_change()
    {
        var player = new FakeAlarmPlayer();
        var vm = new BabyMonitorSettingsViewModel(new InMemoryBabyMonitorLocalStore(), player, new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.VolumeEntry = "37";
        vm.PreviewCommand.Execute(null);

        player.Previewed.Should().ContainSingle().Which.VolumePercent.Should().Be(37);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("3a")]
    [InlineData("12.5")]
    [InlineData("1e2")]
    [InlineData("--")]
    [InlineData("-4")]
    [InlineData("150")]
    [InlineData("101")]
    [InlineData("99999999999999999999")]
    public async Task Text_that_is_not_an_integer_from_0_to_100_stores_nothing_and_the_field_goes_back_to_the_level_when_it_ends(string typed)
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var writes = 0;
        var vm = new BabyMonitorSettingsViewModel(new CountingStore(store, () => writes++), new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        var raised = new List<string?>();
        vm.PropertyChanged += (_, args) => raised.Add(args.PropertyName);

        vm.VolumeEntry = typed;

        writes.Should().Be(0);
        vm.VolumePercent.Should().Be(AlarmVolume.DefaultPercent);

        vm.EndVolumeEntry();

        vm.VolumeEntry.Should().Be(AlarmVolume.DefaultPercent.ToString());
        raised.Should().Contain(nameof(BabyMonitorSettingsViewModel.VolumeEntry));
        store.Settings.VolumePercent.Should().Be(AlarmVolume.DefaultPercent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_emptied_field_keeps_the_stored_level_and_shows_it_again_when_the_entry_ends(string typed)
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.VolumeEntry = "40";

        vm.VolumeEntry = typed;

        store.Settings.VolumePercent.Should().Be(40);
        vm.VolumeEntry.Should().Be(typed);

        vm.EndVolumeEntry();

        store.Settings.VolumePercent.Should().Be(40);
        vm.VolumeEntry.Should().Be("40");
    }

    [Fact]
    public async Task Typing_a_level_between_two_steps_never_writes_the_nearest_step_through_the_slider()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var writes = 0;
        var vm = new BabyMonitorSettingsViewModel(new CountingStore(store, () => writes++), new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.VolumeEntry = "37";
        writes = 0;

        vm.VolumeSlider = vm.VolumeSlider;
        vm.VolumeEntry = "37";

        writes.Should().Be(0);
        store.Settings.VolumePercent.Should().Be(37);
        vm.VolumeSlider.Should().Be(AlarmVolume.PositionOf(35));
    }

    [Fact]
    public async Task Moving_the_slider_to_another_position_replaces_a_typed_level_with_that_positions_and_the_field_follows()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.VolumeEntry = "37";

        vm.VolumeSlider = AlarmVolume.PositionOf(37) + 1;

        store.Settings.VolumePercent.Should().Be(40);
        vm.VolumeEntry.Should().Be("40");
    }

    [Fact]
    public async Task Releasing_a_drag_on_the_position_nearest_a_typed_level_replaces_it_with_that_position()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.VolumeEntry = "37";

        vm.VolumeDragStartedCommand.Execute(null);
        vm.VolumeSlider = AlarmVolume.PositionOf(37);
        vm.VolumeDragCompletedCommand.Execute(null);

        store.Settings.VolumePercent.Should().Be(35);
    }

    [Theory]
    [InlineData(50, 50)]
    [InlineData(100, 100)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(25, 25)]
    [InlineData(37, 37)]
    [InlineData(62, 62)]
    public async Task A_drag_that_never_moves_the_slider_keeps_the_level_as_it_was_and_writes_nothing(int level, int expected)
    {
        var store = new InMemoryBabyMonitorLocalStore { Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = level } };
        var writes = 0;
        var vm = new BabyMonitorSettingsViewModel(new CountingStore(store, () => writes++), new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.VolumeDragStartedCommand.Execute(null);
        vm.VolumeText.Should().Be($"{expected} %");
        vm.VolumeSlider.Should().Be(AlarmVolume.PositionOf(expected));
        vm.VolumeDragCompletedCommand.Execute(null);

        vm.VolumePercent.Should().Be(expected);
        store.Settings.VolumePercent.Should().Be(expected);
        writes.Should().Be(0);
    }

    [Fact]
    public async Task A_typed_level_survives_a_drag_that_never_moves()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.VolumeEntry = "37";

        vm.VolumeDragStartedCommand.Execute(null);
        vm.VolumeDragCompletedCommand.Execute(null);

        store.Settings.VolumePercent.Should().Be(37);
    }

    [Theory]
    [InlineData(50, 8.2, 8)]
    [InlineData(37, 33.7, 70)]
    [InlineData(100, 0.2, 0)]
    [InlineData(60, 27.0, 35)]
    public async Task A_drag_that_moves_starts_from_the_levels_position_and_ends_on_the_position_it_was_released_at(int start, double moveTo, int expected)
    {
        var store = new InMemoryBabyMonitorLocalStore { Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = start } };
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.VolumeDragStartedCommand.Execute(null);
        vm.VolumeSlider.Should().Be(AlarmVolume.PositionOf(start));
        vm.VolumeSlider = moveTo;
        vm.VolumeDragCompletedCommand.Execute(null);

        store.Settings.VolumePercent.Should().Be(expected);
    }

    [Fact]
    public async Task A_level_of_zero_is_kept_and_survives_a_round_trip_through_the_store()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.VolumeEntry = "0";

        var reopened = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await reopened.AppearingAsync();

        reopened.VolumePercent.Should().Be(0);
        reopened.VolumeSlider.Should().Be(0);
        reopened.VolumeText.Should().Be("0 %");
    }

    [Fact]
    public async Task A_drag_that_ends_without_moving_the_slider_writes_nothing_new()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var writes = 0;
        var vm = new BabyMonitorSettingsViewModel(new CountingStore(store, () => writes++), new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.VolumeDragStartedCommand.Execute(null);
        vm.VolumeDragCompletedCommand.Execute(null);

        writes.Should().Be(0);
    }

    [Fact]
    public async Task Switching_to_vibration_only_and_back_keeps_the_level()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.VolumeEntry = "65";

        vm.SoundEnabled = false;
        store.Settings.Should().Match<BabyMonitorPhoneSettings>(s => s.Style == AlarmStyle.VibrationOnly && s.VolumePercent == 65);
        vm.SoundEnabled = true;

        store.Settings.Should().Match<BabyMonitorPhoneSettings>(s => s.Style == AlarmStyle.SoundAndVibration && s.VolumePercent == 65);
    }

    [Fact]
    public async Task A_stored_level_off_the_steps_is_shown_as_stored_on_the_nearest_position_without_writing_it_back()
    {
        var store = new InMemoryBabyMonitorLocalStore { Settings = BabyMonitorPhoneSettings.Default with { VolumePercent = 62 } };
        var writes = 0;
        var vm = new BabyMonitorSettingsViewModel(new CountingStore(store, () => writes++), new FakeAlarmPlayer(), new RecordingAutoStop());

        await vm.AppearingAsync();

        vm.VolumePercent.Should().Be(62);
        vm.VolumeSlider.Should().Be(AlarmVolume.PositionOf(60));
        writes.Should().Be(0);
    }

    [Fact]
    public void Settings_saved_before_the_volume_and_the_ring_for_broken_monitoring_existed_read_as_their_defaults_with_the_rest_intact()
    {
        const string before = "{\"style\":\"VibrationOnly\",\"sound\":\"Pulse\",\"autoStopAt\":\"06:30:00\"}";

        var settings = JsonSerializer.Deserialize<BabyMonitorPhoneSettings>(before, BabyMonitorStoreJson.Options);

        settings.Should().Be(new BabyMonitorPhoneSettings(AlarmStyle.VibrationOnly, AlarmSound.Pulse, new TimeOnly(6, 30), AlarmVolume.DefaultPercent, RingWhenBroken: true));
    }

    [Fact]
    public void A_saved_level_survives_the_round_trip_through_the_stores_json()
    {
        var saved = BabyMonitorPhoneSettings.Default with { VolumePercent = 70 };

        var read = JsonSerializer.Deserialize<BabyMonitorPhoneSettings>(JsonSerializer.Serialize(saved, BabyMonitorStoreJson.Options), BabyMonitorStoreJson.Options);

        read.Should().Be(saved);
    }

    [Fact]
    public async Task The_ring_for_broken_monitoring_is_on_until_it_is_switched_off_and_stays_off_when_the_screen_reopens()
    {
        var store = new InMemoryBabyMonitorLocalStore();
        var vm = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await vm.AppearingAsync();
        vm.RingWhenBroken.Should().BeTrue();

        vm.RingWhenBroken = false;

        store.Settings.RingWhenBroken.Should().BeFalse();
        var reopened = new BabyMonitorSettingsViewModel(store, new FakeAlarmPlayer(), new RecordingAutoStop());
        await reopened.AppearingAsync();
        reopened.RingWhenBroken.Should().BeFalse();
    }

    [Fact]
    public async Task The_screen_shows_what_the_store_holds_without_writing_it_back()
    {
        var stored = new BabyMonitorPhoneSettings(AlarmStyle.VibrationOnly, AlarmSound.Chime, new TimeOnly(5, 0));
        var store = new InMemoryBabyMonitorLocalStore { Settings = stored };
        var writes = 0;
        var counting = new CountingStore(store, () => writes++);
        var vm = new BabyMonitorSettingsViewModel(counting, new FakeAlarmPlayer(), new RecordingAutoStop());

        await vm.AppearingAsync();

        vm.SoundEnabled.Should().BeFalse();
        vm.SoundIndex.Should().Be((int)AlarmSound.Chime);
        vm.AutoStopEnabled.Should().BeTrue();
        vm.AutoStopTime.Should().Be(new TimeSpan(5, 0, 0));
        writes.Should().Be(0);
    }

    [Fact]
    public async Task Preview_plays_the_settings_as_they_are_now()
    {
        var player = new FakeAlarmPlayer();
        var vm = new BabyMonitorSettingsViewModel(new InMemoryBabyMonitorLocalStore(), player, new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.PreviewCommand.Execute(null);

        player.Previewed.Should().ContainSingle().Which.Should().Be(vm.Current);
    }

    [Fact]
    public async Task Preview_plays_at_the_level_on_the_slider_now_and_moving_the_slider_plays_nothing()
    {
        var player = new FakeAlarmPlayer();
        var vm = new BabyMonitorSettingsViewModel(new InMemoryBabyMonitorLocalStore(), player, new RecordingAutoStop());
        await vm.AppearingAsync();

        vm.VolumeSlider = AlarmVolume.PositionOf(70);
        player.Previewed.Should().BeEmpty();
        vm.PreviewCommand.Execute(null);

        player.Previewed.Should().ContainSingle().Which.VolumePercent.Should().Be(70);
    }

    private sealed class CountingStore(InMemoryBabyMonitorLocalStore inner, Action onWrite) : IBabyMonitorLocalStore
    {
        public Task<Guid?> GetOwnerAsync() => inner.GetOwnerAsync();
        public Task SetOwnerAsync(Guid owner) => inner.SetOwnerAsync(owner);
        public Task<BabyMonitorPhoneSettings> GetSettingsAsync() => inner.GetSettingsAsync();

        public Task SetSettingsAsync(BabyMonitorPhoneSettings settings)
        {
            onWrite();
            return inner.SetSettingsAsync(settings);
        }

        public Task<IReadOnlyList<Guid>> GetLastRunAsync() => inner.GetLastRunAsync();
        public Task SetLastRunAsync(IReadOnlyList<Guid> profileIds) => inner.SetLastRunAsync(profileIds);
        public Task<IReadOnlyList<BabyMonitorRunningEntry>> GetRunningAsync() => inner.GetRunningAsync();
        public Task SetRunningAsync(IReadOnlyList<BabyMonitorRunningEntry> entries) => inner.SetRunningAsync(entries);
        public Task<IReadOnlyList<BabyMonitorHeardEntry>> GetHeardAsync() => inner.GetHeardAsync();
        public Task SetHeardAsync(IReadOnlyList<BabyMonitorHeardEntry> entries) => inner.SetHeardAsync(entries);
        public Task<bool> GetFirstStartNoticesSeenAsync() => inner.GetFirstStartNoticesSeenAsync();
        public Task SetFirstStartNoticesSeenAsync() => inner.SetFirstStartNoticesSeenAsync();
        public Task<int> GetAlertChannelVersionAsync() => inner.GetAlertChannelVersionAsync();
        public Task SetAlertChannelVersionAsync(int version) => inner.SetAlertChannelVersionAsync(version);
        public Task ClearAsync() => inner.ClearAsync();
    }
}
