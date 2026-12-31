using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class HomeDashboardBabyMonitorEntryTests
{
    private static readonly DateTimeOffset Instant = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class Harness
    {
        public FakeReeveApiClient Api { get; } = new();
        public FakeOfflineCacheStore Cache { get; } = new();
        public FakeDeviceUpdatesClient Updates { get; } = new();
        public FakeFavouritesService Favourites { get; } = new();
        public FakeNavigator Navigator { get; } = new();
        public FakeApiConfigurationStore ApiConfig { get; } = new();
        public FakeSessionService Session { get; } = new();
        public ScriptedBabyMonitorApiClient MonitorApi { get; } = new(new MutableTimeProvider(Instant));
        public RecordingBabyMonitorSessions Sessions { get; } = new();
        public FakeBabyMonitorShortcut Shortcut { get; } = new();

        public Harness(bool flag = true, int profiles = 1)
        {
            Session.CurrentUser = TestData.DefaultUser with { Features = new ClientFeatureFlags { BabyMonitor = flag } };
            SetProfiles(profiles);
        }

        public void SetProfiles(int count)
            => MonitorApi.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Ok(
                [.. Enumerable.Range(0, count).Select(n => new BabyMonitorMyProfileResponse(Guid.NewGuid(), $"Room {n}", Guid.NewGuid(), "Cam", false, false))]);

        public HomeDashboardViewModel Build() => new(
            Api, TestLists.For(Api, Updates), Cache, Updates, Favourites, Navigator, MonitorApi, Sessions, Shortcut, new ViewModeService(Api), ApiConfig, () => Instant, null, null, Session);
    }

    private static MonitorSessionView Live()
        => new(Guid.NewGuid(), "Room", MonitorPhase.Active, null, null, null, null, null, []);

    [Theory]
    [InlineData(true, 1, false, true)]
    [InlineData(true, 0, false, false)]
    [InlineData(false, 1, false, false)]
    [InlineData(false, 0, false, false)]
    [InlineData(false, 0, true, true)]
    [InlineData(true, 0, true, true)]
    public async Task The_entry_shows_with_the_monitor_turned_on_and_a_profile_or_for_a_live_session(bool flag, int profiles, bool live, bool expected)
    {
        var h = new Harness(flag, profiles);
        h.Sessions.Snapshot = live ? [Live()] : [];
        var vm = h.Build();

        await vm.InitializeAsync();

        vm.ShowBabyMonitorEntry.Should().Be(expected);
    }

    [Fact]
    public async Task The_profiles_are_not_read_while_the_switch_is_off()
    {
        var h = new Harness(flag: false);
        var vm = h.Build();

        await vm.InitializeAsync();

        h.MonitorApi.MineCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_disabled_answer_hides_the_entry()
    {
        var h = new Harness();
        var vm = h.Build();
        await vm.InitializeAsync();
        vm.ShowBabyMonitorEntry.Should().BeTrue();

        h.MonitorApi.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.Disabled);
        await vm.RefreshAsync(CancellationToken.None);

        vm.ShowBabyMonitorEntry.Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_read_keeps_the_last_answer()
    {
        var h = new Harness();
        var vm = h.Build();
        await vm.InitializeAsync();

        h.MonitorApi.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.NetworkFailure);
        await vm.RefreshAsync(CancellationToken.None);

        vm.ShowBabyMonitorEntry.Should().BeTrue();
    }

    [Fact]
    public async Task The_entry_opens_the_baby_monitor()
    {
        var h = new Harness();
        var vm = h.Build();
        await vm.InitializeAsync();

        await vm.OpenBabyMonitorCommand.ExecuteAsync(null);

        h.Navigator.Routes.Should().Contain("baby-monitor");
    }

    [Fact]
    public async Task The_launcher_shortcut_follows_the_entry()
    {
        var h = new Harness();
        var vm = h.Build();

        await vm.InitializeAsync();
        h.Shortcut.Offers.Should().Equal(true);

        h.MonitorApi.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.Disabled);
        await vm.RefreshAsync(CancellationToken.None);

        h.Shortcut.Offers.Should().Equal(true, false);
    }

    [Fact]
    public async Task A_cold_start_with_the_switch_off_still_tells_the_launcher_to_withdraw_the_shortcut()
    {
        var h = new Harness(flag: false);
        var vm = h.Build();

        await vm.InitializeAsync();

        h.Shortcut.Offers.Should().Equal(false);
    }

    [Fact]
    public async Task Before_the_server_has_answered_the_launcher_is_left_alone()
    {
        var h = new Harness();
        h.MonitorApi.MineAnswer = ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(ApiOutcomeKind.NetworkFailure);
        var vm = h.Build();

        await vm.InitializeAsync();

        h.Shortcut.Offers.Should().BeEmpty();
    }

    [Fact]
    public async Task The_entry_follows_a_session_that_starts_and_ends_without_a_refresh()
    {
        var h = new Harness(flag: false);
        var vm = h.Build();
        await vm.InitializeAsync();
        vm.ShowBabyMonitorEntry.Should().BeFalse();

        h.Sessions.Snapshot = [Live()];
        h.Sessions.RaiseChanged();
        vm.ShowBabyMonitorEntry.Should().BeTrue();

        h.Sessions.Snapshot = [];
        h.Sessions.RaiseChanged();
        vm.ShowBabyMonitorEntry.Should().BeFalse();
        h.Shortcut.Offers.Should().Equal(false, true, false);
    }

    [Fact]
    public async Task A_disposed_view_model_no_longer_reacts_to_the_sessions()
    {
        var h = new Harness(flag: false);
        var vm = h.Build();
        await vm.InitializeAsync();
        vm.Dispose();
        h.Shortcut.Offers.Clear();

        h.Sessions.Snapshot = [Live()];
        h.Sessions.RaiseChanged();

        vm.ShowBabyMonitorEntry.Should().BeFalse();
        h.Shortcut.Offers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_profile_read_does_not_leave_the_refresh_stuck()
    {
        var h = new Harness();
        var vm = h.Build();
        await vm.InitializeAsync();
        h.MonitorApi.MineBehaviour = _ => throw new OperationCanceledException();

        await vm.RefreshAsync(CancellationToken.None);

        vm.IsRefreshing.Should().BeFalse();
        var calls = h.MonitorApi.MineCalls;
        h.MonitorApi.MineBehaviour = null;
        await vm.RefreshAsync(CancellationToken.None);
        h.MonitorApi.MineCalls.Should().Be(calls + 1);
    }
}
