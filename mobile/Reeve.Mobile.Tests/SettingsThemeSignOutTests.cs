using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class SettingsThemeSignOutTests
{
    private static SettingsViewModel BuildSut(
        FakeSettingsService settings,
        FakeSessionService? session = null,
        FakeReeveApiClient? apiClient = null,
        FakeApiConfigurationStore? apiConfig = null,
        FakeSignOutSheet? signOutSheet = null,
        ILocationSharingController? sharing = null,
        IBackgroundDeliveryController? backgroundDelivery = null,
        IBabyMonitorSessions? babyMonitor = null) =>
        new(
            apiClient ?? new FakeReeveApiClient(),
            new FakeDialogService(),
            new FakeGeolocationService(),
            settings,
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(),
            babyMonitor ?? new RecordingBabyMonitorSessions(),
            session,
            apiConfig,
            signOutSheet,
            locationSharing: sharing,
            backgroundDelivery: backgroundDelivery);

    [Fact]
    public async Task ChangingThemePreference_persists_via_SetThemeAsync()
    {
        var settings = new FakeSettingsService();
        var sut = BuildSut(settings);

        sut.ThemePreference = AppThemePreference.Light;

        settings.ThemeWrites.Should().Be(1, "picking a theme must persist it");
        (await settings.GetThemeAsync()).Should().Be(AppThemePreference.Light);
    }

    [Fact]
    public async Task Initialize_seeding_the_theme_does_not_re_persist_it()
    {
        var settings = new FakeSettingsService();
        await settings.SetThemeAsync(AppThemePreference.Light);
        var sut = BuildSut(settings, new FakeSessionService());

        await sut.InitializeAsync();

        sut.ThemePreference.Should().Be(AppThemePreference.Light, "the persisted theme is loaded");
        settings.ThemeWrites.Should().Be(1, "seeding must not add a second write");
    }

    [Fact]
    public void NotifyWhenClosed_toggle_starts_the_keep_alive_not_just_a_saved_flag()
    {
        var delivery = new RecordingBackgroundDelivery();
        var settings = new FakeSettingsService();
        var sut = BuildSut(settings, backgroundDelivery: delivery);

        sut.NotifyWhenClosed = true;

        delivery.LastRequested.Should().BeTrue();
        delivery.Calls.Should().Be(1, "the switch must reach the service that keeps the process alive");
        settings.NotifyWhenClosedWrites.Should().Be(0, "the controller persists it — a second write here would race");
    }

    [Fact]
    public void NotifyWhenClosed_toggle_off_stops_the_keep_alive()
    {
        var delivery = new RecordingBackgroundDelivery();
        var sut = BuildSut(new FakeSettingsService(), backgroundDelivery: delivery);

        sut.NotifyWhenClosed = true;
        sut.NotifyWhenClosed = false;

        delivery.LastRequested.Should().BeFalse();
        delivery.Calls.Should().Be(2);
    }

    private sealed class RecordingBackgroundDelivery : IBackgroundDeliveryController
    {
        public int Calls { get; private set; }

        public bool? LastRequested { get; private set; }

        public Task ApplyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequested = enabled;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void NotifyWhenClosed_defaults_off_so_nobody_pays_battery_they_did_not_ask_for()
    {
        var sut = BuildSut(new FakeSettingsService());

        sut.NotifyWhenClosed.Should().BeFalse("holding the hub open while backgrounded is opt-in");
    }

    [Fact]
    public async Task NotifyWhenClosed_toggle_persists_so_the_suspend_path_can_read_it()
    {
        var settings = new FakeSettingsService();
        var sut = BuildSut(settings);

        sut.NotifyWhenClosed = true;

        settings.NotifyWhenClosedWrites.Should().Be(1);
        (await settings.GetNotifyWhenClosedEnabledAsync()).Should().BeTrue(
            "AppLifecycleManager reads this store on suspend — an unpersisted toggle would be a switch that does nothing");
    }

    [Fact]
    public async Task Initialize_seeds_NotifyWhenClosed_without_writing_it_back()
    {
        var settings = new FakeSettingsService();
        await settings.SetNotifyWhenClosedEnabledAsync(true);
        var sut = BuildSut(settings, new FakeSessionService());

        await sut.InitializeAsync();

        sut.NotifyWhenClosed.Should().BeTrue("the row must show what is actually stored, not the default");
        settings.NotifyWhenClosedWrites.Should().Be(1, "seeding must not add a second write");
    }

    [Fact]
    public void ShareLocation_toggle_off_stops_reporting_not_just_saves_a_flag()
    {
        var sharing = new RecordingSharingController();
        var sut = BuildSut(new FakeSettingsService(), sharing: sharing);

        sut.ShareLocation = false;

        sharing.Calls.Should().Be(1, "the switch must reach the consent gate");
        sharing.LastRequested.Should().BeFalse(
            "before this the handler only persisted a preference while GpsTrackingService ran unconditionally");
    }

    [Fact]
    public void ShareLocation_toggle_back_on_resumes_reporting()
    {
        var sharing = new RecordingSharingController();
        var sut = BuildSut(new FakeSettingsService(), sharing: sharing);

        sut.ShareLocation = false;
        sut.ShareLocation = true;

        sharing.Calls.Should().Be(2);
        sharing.LastRequested.Should().BeTrue();
    }

    [Fact]
    public void ShareLocation_goes_back_off_when_the_user_declines()
    {
        var sharing = new RecordingSharingController { Refuse = true };
        var sut = BuildSut(new FakeSettingsService(), sharing: sharing);
        sut.ShareLocation = false;

        sut.ShareLocation = true;

        sut.ShareLocation.Should().BeFalse();
        sharing.Calls.Should().Be(2, "showing the refusal is not a new request");
    }

    [Fact]
    public async Task ShareLocation_says_when_android_withholds_the_location()
    {
        var sharing = new RecordingSharingController { CanReadLocation = false };
        var sut = BuildSut(new FakeSettingsService(), sharing: sharing);

        await sut.InitializeAsync();

        sut.LocationReportProblem.Should().Be(SettingsViewModel.LocationPermissionMissingMessage);
    }

    [Fact]
    public void ShareLocation_still_persists_when_no_controller_is_wired()
    {
        var settings = new FakeSettingsService();
        var sut = BuildSut(settings);

        sut.ShareLocation = false;

        settings.ShareLocationWrites.Should().Be(1);
    }

    [Fact]
    public async Task ShowInQuickSettings_toggle_persists()
    {
        var settings = new FakeSettingsService();
        var sut = BuildSut(settings);

        sut.ShowInQuickSettings = false;

        settings.QuickSettingsWrites.Should().Be(1);
        (await settings.GetShowInQuickSettingsEnabledAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task AutoPreviewCameras_is_off_until_chosen_and_the_toggle_persists()
    {
        var settings = new FakeSettingsService();
        var sut = BuildSut(settings);
        sut.AutoPreviewCameras.Should().BeFalse();

        sut.AutoPreviewCameras = true;

        (await settings.GetAutoPreviewCamerasEnabledAsync()).Should().BeTrue();
    }

    [Fact]
    public void BeginSignOut_opens_the_host_confirmation_sheet_without_logging_out()
    {
        var session = new FakeSessionService();
        var sheet = new FakeSignOutSheet();
        var sut = BuildSut(new FakeSettingsService(), session, signOutSheet: sheet);

        sut.BeginSignOutCommand.Execute(null);

        sheet.ShowCalls.Should().Be(1, "confirmation must be presented via the host sheet, not an inline row");
        sheet.IsOpen.Should().BeTrue();
        session.LogoutCalls.Should().Be(0, "opening the sheet must not sign out yet");
    }

    [Fact]
    public void BeginSignOut_wires_the_sheet_affordances_to_the_confirm_and_cancel_commands()
    {
        var sheet = new FakeSignOutSheet();
        var sut = BuildSut(new FakeSettingsService(), new FakeSessionService(), signOutSheet: sheet);

        sut.BeginSignOutCommand.Execute(null);

        sheet.LastConfirmCommand.Should().BeSameAs(sut.ConfirmSignOutCommand);
        sheet.LastCancelCommand.Should().BeSameAs(sut.CancelSignOutCommand);
    }

    [Fact]
    public void CancelSignOut_closes_the_sheet_and_does_not_log_out()
    {
        var session = new FakeSessionService();
        var sheet = new FakeSignOutSheet();
        var sut = BuildSut(new FakeSettingsService(), session, signOutSheet: sheet);
        sut.BeginSignOutCommand.Execute(null);

        sut.CancelSignOutCommand.Execute(null);

        sheet.CloseCalls.Should().Be(1);
        sheet.IsOpen.Should().BeFalse();
        session.LogoutCalls.Should().Be(0);
    }

    [Fact]
    public async Task ConfirmSignOut_closes_the_sheet_and_calls_LogoutAsync()
    {
        var session = new FakeSessionService();
        var sheet = new FakeSignOutSheet();
        var sut = BuildSut(new FakeSettingsService(), session, signOutSheet: sheet);
        sut.BeginSignOutCommand.Execute(null);

        await sut.ConfirmSignOutCommand.ExecuteAsync(null);

        session.LogoutCalls.Should().Be(1, "confirming must log out");
        sheet.CloseCalls.Should().Be(1, "confirming must dismiss the sheet");
        sheet.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task ConfirmSignOut_ends_every_monitor_session_with_a_three_second_budget_before_logging_out()
    {
        var monitor = new RecordingBabyMonitorSessions();
        var session = new FakeSessionService();
        var loggedOutWhenStopped = new List<int>();
        monitor.StopAllBehaviour = () =>
        {
            loggedOutWhenStopped.Add(session.LogoutCalls);
            return Task.CompletedTask;
        };
        var sut = BuildSut(new FakeSettingsService(), session, signOutSheet: new FakeSignOutSheet(), babyMonitor: monitor);

        await sut.ConfirmSignOutCommand.ExecuteAsync(null);

        monitor.StopAllCalls.Should().Equal([(StopReason.SignOut, TimeSpan.FromSeconds(3))]);
        loggedOutWhenStopped.Should().Equal(0);
        session.LogoutCalls.Should().Be(1);
    }

    [Fact]
    public async Task ConfirmSignOut_still_logs_out_when_stopping_the_monitor_throws()
    {
        var monitor = new RecordingBabyMonitorSessions { StopAllBehaviour = () => throw new InvalidOperationException("boom") };
        var session = new FakeSessionService();
        var sut = BuildSut(new FakeSettingsService(), session, signOutSheet: new FakeSignOutSheet(), babyMonitor: monitor);

        await sut.ConfirmSignOutCommand.ExecuteAsync(null);

        session.LogoutCalls.Should().Be(1, "a monitor that cannot stop must never trap the user signed in");
    }

    [Fact]
    public async Task ConfirmSignOut_without_a_session_is_a_no_op()
    {
        var sheet = new FakeSignOutSheet();
        var sut = BuildSut(new FakeSettingsService(), session: null, signOutSheet: sheet);

        var act = async () => await sut.ConfirmSignOutCommand.ExecuteAsync(null);

        await act.Should().NotThrowAsync();
        sheet.CloseCalls.Should().Be(1, "the sheet still closes even when there is no session to log out");
    }

    [Fact]
    public void SignOut_commands_are_no_ops_when_the_sheet_dependency_is_absent()
    {
        var sut = BuildSut(new FakeSettingsService(), session: null, signOutSheet: null);

        var begin = () => sut.BeginSignOutCommand.Execute(null);
        var cancel = () => sut.CancelSignOutCommand.Execute(null);

        begin.Should().NotThrow();
        cancel.Should().NotThrow();
    }

    [Fact]
    public async Task Initialize_projects_the_account_from_the_session_user()
    {
        var session = new FakeSessionService
        {
            CurrentUser = new CurrentUserResponse(
                Guid.NewGuid(), "alex", "Alex Owner", "alex@example.com", false, ["Owner"], ["*"]),
        };
        var sut = BuildSut(new FakeSettingsService(), session);

        await sut.InitializeAsync();

        sut.HasUser.Should().BeTrue();
        sut.DisplayName.Should().Be("Alex Owner");
        sut.Email.Should().Be("alex@example.com");
        sut.AccountInitial.Should().Be("A");
        sut.RoleSummary.Should().Be("can control everything", "an owner controls everything");
    }

    [Fact]
    public async Task Initialize_gives_a_simple_role_label_for_a_non_admin()
    {
        var session = new FakeSessionService
        {
            CurrentUser = new CurrentUserResponse(
                Guid.NewGuid(), "sam", "Sam", "sam@example.com", false, ["Member"], ["devices.view"]),
        };
        var sut = BuildSut(new FakeSettingsService(), session);

        await sut.InitializeAsync();

        sut.RoleSummary.Should().Be("member", "a non-admin gets a plain label, not 'can control everything'");
    }

    [Fact]
    public async Task Initialize_reads_full_control_from_a_wildcard_permission_without_an_admin_role()
    {
        var session = new FakeSessionService
        {
            CurrentUser = new CurrentUserResponse(
                Guid.NewGuid(), "wild", "Wild Card", "wild@example.com", false, ["Scoped"], ["*"]),
        };
        var sut = BuildSut(new FakeSettingsService(), session);

        await sut.InitializeAsync();

        sut.RoleSummary.Should().Be("can control everything", "a wildcard permission grants full control");
    }

    [Fact]
    public async Task Initialize_reads_full_control_from_an_admin_permission_literal()
    {
        var session = new FakeSessionService
        {
            CurrentUser = new CurrentUserResponse(
                Guid.NewGuid(), "adm", "Admin Perm", "adm@example.com", false, ["Scoped"], ["admin"]),
        };
        var sut = BuildSut(new FakeSettingsService(), session);

        await sut.InitializeAsync();

        sut.RoleSummary.Should().Be("can control everything", "an 'admin' permission grants full control");
    }

    [Fact]
    public async Task Initialize_falls_back_to_limited_access_when_there_are_no_roles()
    {
        var session = new FakeSessionService
        {
            CurrentUser = new CurrentUserResponse(
                Guid.NewGuid(), "none", "No Roles", "none@example.com", false, [], ["devices.view"]),
        };
        var sut = BuildSut(new FakeSettingsService(), session);

        await sut.InitializeAsync();

        sut.RoleSummary.Should().Be("limited access", "a user with no roles gets the limited-access fallback");
    }

    [Fact]
    public async Task Initialize_takes_the_server_address_from_the_session_base_url()
    {
        var session = new FakeSessionService { BaseUrl = "https://home.reeve.example" };
        var sut = BuildSut(new FakeSettingsService(), session);

        await sut.InitializeAsync();

        sut.ServerAddress.Should().Be("https://home.reeve.example");
    }

    [Fact]
    public async Task Initialize_falls_back_to_the_api_config_store_when_the_session_base_url_is_blank()
    {
        var session = new FakeSessionService { BaseUrl = string.Empty };
        var apiConfig = new FakeApiConfigurationStore { Value = "https://stored.reeve.example" };
        var sut = BuildSut(new FakeSettingsService(), session, apiConfig: apiConfig);

        await sut.InitializeAsync();

        sut.ServerAddress.Should().Be("https://stored.reeve.example");
    }

    [Fact]
    public void SettingsViewModel_exposes_the_InitializeCommand_the_host_resolves_by_reflection()
    {
        var sut = BuildSut(new FakeSettingsService(), new FakeSessionService());

        HostTabInitializer.TryInvokeInitialize(sut, out _).Should().BeTrue(
            "ShellHostPage drives the reparented Settings tab's data-load only through the reflected " +
            "`InitializeCommand` — renaming InitializeAsync or dropping its [RelayCommand] silently breaks it");
    }

    [Fact]
    public async Task Executing_the_reflected_InitializeCommand_seeds_the_settings_rows_like_the_host_would()
    {
        var session = new FakeSessionService
        {
            BaseUrl = "https://home.reeve.example",
            CurrentUser = new CurrentUserResponse(
                Guid.NewGuid(), "alex", "Alex Owner", "alex@example.com", false, ["Owner"], ["*"]),
        };
        var sut = BuildSut(new FakeSettingsService(), session);

        var command = sut.GetType().GetProperty("InitializeCommand")?.GetValue(sut) as ICommand;
        command.Should().BeAssignableTo<IAsyncRelayCommand>("the [RelayCommand] on the async InitializeAsync");
        await ((IAsyncRelayCommand)command!).ExecuteAsync(null);

        sut.HasUser.Should().BeTrue("running the reflected InitializeCommand must project the account");
        sut.DisplayName.Should().Be("Alex Owner");
        sut.ServerAddress.Should().Be("https://home.reeve.example", "the reflected init seeds the home-server row too");
    }
}
