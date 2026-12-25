using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class SettingsViewModelTests
{
    private static SettingsViewModel BuildSut(FakeReeveApiClient apiClient, FakeDialogService dialog) =>
        new(
            apiClient,
            dialog,
            new FakeGeolocationService(),
            new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(), new RecordingBabyMonitorSessions());

    private sealed class StubLocationReportStatus : ILocationReportStatus
    {
        public string? Refusal { get; set; }

        public event Action? RefusalChanged
        {
            add { }
            remove { }
        }
    }

    private sealed class ReporterBackedHost(BackgroundLocationReporter reporter) : ILocationReportingHost
    {
        public bool IsPolling { get; private set; }

        public void StartPolling() => IsPolling = true;

        public void StopPolling()
        {
            IsPolling = false;
            reporter.ClearPending();
        }
    }

    private const string ReporterLimitDetail = "This account already has 10 location reporters.";

    private static (SettingsViewModel Sut, BackgroundLocationReporter Reporter, FakeMainThreadDispatcher Dispatcher, FakeTimeProvider Clock)
        BuildWithRealReporter(Func<bool> refusing)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-21T08:00:00Z"));
        var apiClient = new FakeReeveApiClient
        {
            UpdateMyLocationHandler = (_, _) => refusing() ? throw new ApiException(409, ReporterLimitDetail, LocationErrorCodes.ReporterLimitReached) : Task.CompletedTask,
        };
        var reporter = new BackgroundLocationReporter(
            apiClient, new FakeSessionManager(), new FakeInstallationIdProvider("install-test"), new FakeDeviceNameProvider(), clock);
        var settings = new FakeSettingsService();
        settings.SetShareLocationEnabledAsync(true).GetAwaiter().GetResult();
        var sharing = new LocationSharingController(
            settings, new FakeLocationPermissionService { HasFineLocation = true }, new ReporterBackedHost(reporter),
            new RecordingBackgroundServiceCoordinator(settings), new FakeSessionService(), new FakeDialogService());
        var dispatcher = new FakeMainThreadDispatcher { Defer = true };
        var sut = new SettingsViewModel(apiClient, new FakeDialogService(), new FakeGeolocationService(), settings,
            new FakeBiometricAuthenticator(), new FakeOnboardingApiClient(), new FakeAppVersionProvider(), new RecordingBabyMonitorSessions(),
            locationSharing: sharing, locationReportStatus: reporter, mainThreadDispatcher: dispatcher);
        return (sut, reporter, dispatcher, clock);
    }

    [Fact]
    public async Task A_refusal_that_arrives_while_settings_is_open_shows_on_the_ui_thread_and_clears_once_a_report_is_accepted()
    {
        var refusing = true;
        var (sut, reporter, dispatcher, clock) = BuildWithRealReporter(() => refusing);
        await sut.InitializeAsync();
        dispatcher.DrainPending();
        sut.HasLocationReportProblem.Should().BeFalse();

        await reporter.ReportAsync(new LocationInfo(1.0, 1.0), sessionEpoch: 0);
        sut.HasLocationReportProblem.Should().BeFalse("the row changes on the UI thread, not on the reporter's");
        dispatcher.DrainPending();
        sut.LocationReportProblem.Should().Contain(ReporterLimitDetail);

        refusing = false;
        clock.Advance(BackgroundLocationReporter.RefusalHoldOff);
        await reporter.ReportAsync(new LocationInfo(2.0, 2.0), sessionEpoch: 0);
        dispatcher.DrainPending();

        sut.HasLocationReportProblem.Should().BeFalse();
    }

    [Fact]
    public async Task Turning_sharing_off_on_the_open_page_clears_the_refusal_under_the_switch()
    {
        var (sut, reporter, dispatcher, _) = BuildWithRealReporter(() => true);
        await reporter.ReportAsync(new LocationInfo(1.0, 1.0), sessionEpoch: 0);
        await sut.InitializeAsync();
        dispatcher.DrainPending();
        sut.HasLocationReportProblem.Should().BeTrue();

        sut.ShareLocation = false;
        dispatcher.DrainPending();

        sut.HasLocationReportProblem.Should().BeFalse("sharing off forgets the refusal, and the row must not keep showing it");
    }

    [Fact]
    public async Task A_page_that_has_gone_stops_following_the_reporter()
    {
        var (sut, reporter, dispatcher, _) = BuildWithRealReporter(() => true);
        await sut.InitializeAsync();
        dispatcher.DrainPending();

        sut.Deactivate();
        await reporter.ReportAsync(new LocationInfo(1.0, 1.0), sessionEpoch: 0);

        dispatcher.DrainPending();
        sut.HasLocationReportProblem.Should().BeFalse();

        await sut.InitializeAsync();
        sut.HasLocationReportProblem.Should().BeTrue("reappearing reads the reporter again");
    }

    [Fact]
    public async Task The_location_row_shows_why_the_server_refuses_this_phone_and_clears_once_it_accepts()
    {
        var status = new StubLocationReportStatus { Refusal = "This account already has 10 location reporters." };
        var sut = new SettingsViewModel(new FakeReeveApiClient(), new FakeDialogService(), new FakeGeolocationService(),
            new FakeSettingsService(), new FakeBiometricAuthenticator(), new FakeOnboardingApiClient(), new FakeAppVersionProvider(),
            new RecordingBabyMonitorSessions(), locationReportStatus: status);

        await sut.InitializeAsync();

        sut.HasLocationReportProblem.Should().BeTrue();
        sut.LocationReportProblem.Should().Contain("10 location reporters");

        status.Refusal = null;
        await sut.InitializeAsync();

        sut.HasLocationReportProblem.Should().BeFalse();
    }

    [Fact]
    public async Task InitializeAsync_still_loads_biometric_and_onboarding_when_the_home_fetch_fails()
    {
        var apiClient = new FakeReeveApiClient
        {
            GetHomeHandler = _ => throw new ApiException(500, "home unavailable"),
        };
        var settingsService = new FakeSettingsService();
        await settingsService.SetBiometricUnlockEnabledAsync(true);
        var biometric = new FakeBiometricAuthenticator { IsAvailable = true };
        var onboarding = new FakeOnboardingApiClient
        {
            OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(
            [
                new DeviceOnboardingOfferDto("matter", Guid.NewGuid(), "Hub A", new DeviceOnboardingContextDto()),
                new DeviceOnboardingOfferDto("matter", Guid.NewGuid(), "Hub B", new DeviceOnboardingContextDto()),
            ]),
        };
        var sut = new SettingsViewModel(apiClient, new FakeDialogService(), new FakeGeolocationService(), settingsService, biometric, onboarding, new FakeAppVersionProvider(), new RecordingBabyMonitorSessions());

        await sut.InitializeAsync();

        sut.IsBiometricAvailable.Should().BeTrue("biometric availability must load despite the home fetch failing");
        sut.BiometricUnlockEnabled.Should().BeTrue("the persisted biometric-unlock flag must load despite the home fetch failing");
        sut.OnboardingDefaults.Should().NotBeEmpty("the onboarding-default picker must load despite the home fetch failing");
    }

    [Fact]
    public async Task A_user_who_may_not_add_devices_opens_settings_without_an_error()
    {
        var dialog = new FakeDialogService();
        var onboarding = new FakeOnboardingApiClient
        {
            OffersHandler = _ => throw new ApiException(403, "You do not have permission to perform this action."),
        };
        var session = new FakeSessionService
        {
            CurrentUser = new CurrentUserResponse(Guid.NewGuid(), "casey", "Casey", "casey@example.test", false, [], []),
        };
        var sut = new SettingsViewModel(new FakeReeveApiClient(), dialog, new FakeGeolocationService(), new FakeSettingsService(),
            new FakeBiometricAuthenticator(), onboarding, new FakeAppVersionProvider(), new RecordingBabyMonitorSessions(),
            sessionService: session);

        await sut.InitializeAsync();

        dialog.Alerts.Should().BeEmpty();
        sut.HasOnboardingDefaults.Should().BeFalse();
    }

    [Fact]
    public async Task InitializeAsync_shows_a_single_alert_when_both_independent_loads_fail()
    {
        var apiClient = new FakeReeveApiClient
        {
            GetHomeHandler = _ => throw new ApiException(500, "home unavailable"),
        };
        var onboarding = new FakeOnboardingApiClient
        {
            OffersHandler = _ => throw new ApiException(500, "offers unavailable"),
        };
        var dialog = new FakeDialogService();
        var sut = new SettingsViewModel(apiClient, dialog, new FakeGeolocationService(), new FakeSettingsService(), new FakeBiometricAuthenticator(), onboarding, new FakeAppVersionProvider(), new RecordingBabyMonitorSessions());

        await sut.InitializeAsync();

        dialog.Alerts.Should().HaveCount(1, "at most one error alert should surface even when both loads fail");
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task SaveAsync_refuses_to_PUT_when_the_current_home_never_loaded()
    {
        var updateCalled = false;
        var apiClient = new FakeReeveApiClient
        {
            GetHomeHandler = _ => throw new ApiException(500, "home unavailable"),
            UpdateHomeLocationHandler = (_, _) => { updateCalled = true; return Task.FromResult(TestData.DefaultHome); },
        };
        var dialog = new FakeDialogService();
        var sut = BuildSut(apiClient, dialog);
        await sut.InitializeAsync();

        await sut.SaveAsync();

        updateCalled.Should().BeFalse("saving before the current home has loaded would overwrite it with null-island (0,0)");
        dialog.Alerts.Should().Contain(a => a.Title == "Home not loaded");
    }

    [Fact]
    public async Task SaveAsync_PUTs_the_loaded_coordinates_after_a_successful_load()
    {
        UpdateHomeLocationRequest? sent = null;
        var apiClient = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(TestData.DefaultHome),
            UpdateHomeLocationHandler = (req, _) => { sent = req; return Task.FromResult(TestData.DefaultHome); },
        };
        var sut = BuildSut(apiClient, new FakeDialogService());
        await sut.InitializeAsync();

        await sut.SaveAsync();

        sent.Should().NotBeNull();
        sent!.Latitude.Should().Be(52.2297);
        sent.Longitude.Should().Be(21.0122);
        sent.RadiusMeters.Should().Be(100);
    }

    [Fact]
    public async Task SaveAsync_refuses_a_home_without_a_location_instead_of_PUTting_zeros()
    {
        var updateCalled = false;
        var apiClient = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(TestData.DefaultHome with { Latitude = null, Longitude = null }),
            UpdateHomeLocationHandler = (_, _) => { updateCalled = true; return Task.FromResult(TestData.DefaultHome); },
        };
        var dialog = new FakeDialogService();
        var sut = BuildSut(apiClient, dialog);
        await sut.InitializeAsync();

        await sut.SaveAsync();

        updateCalled.Should().BeFalse();
        dialog.Alerts.Should().Contain(a => a.Title == "No location");
    }

    [Theory]
    [InlineData(999, 21.0122, 100)]
    [InlineData(52.2297, 400, 100)]
    [InlineData(52.2297, 21.0122, 0)]
    [InlineData(52.2297, 21.0122, 200000)]
    public async Task SaveAsync_rejects_invalid_values_without_PUTting(double lat, double lon, double radius)
    {
        var updateCalled = false;
        var apiClient = new FakeReeveApiClient
        {
            GetHomeHandler = _ => Task.FromResult(TestData.DefaultHome),
            UpdateHomeLocationHandler = (_, _) => { updateCalled = true; return Task.FromResult(TestData.DefaultHome); },
        };
        var dialog = new FakeDialogService();
        var sut = BuildSut(apiClient, dialog);
        await sut.InitializeAsync();
        sut.Latitude = lat;
        sut.Longitude = lon;
        sut.RadiusMeters = radius;

        await sut.SaveAsync();

        updateCalled.Should().BeFalse();
        dialog.Alerts.Should().Contain(a => a.Title == "Invalid values");
    }

    [Fact]
    public void AppVersion_surfaces_the_stamped_version_and_build_number()
    {
        var version = new FakeAppVersionProvider { DisplayVersion = "2.19.0", BuildNumber = "8771" };

        var sut = new SettingsViewModel(
            new FakeReeveApiClient(),
            new FakeDialogService(),
            new FakeGeolocationService(),
            new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            version,
            new RecordingBabyMonitorSessions());

        sut.AppVersion.Should().Be("2.19.0 (build 8771)",
            "the About row must show the stamped versionName plus the versionCode that identifies the build");
    }

    private sealed class FakeQuickSettingsTileInstaller : IQuickSettingsTileInstaller
    {
        public int Requests { get; private set; }

        public bool Added { get; set; } = true;

        public Task<bool> RequestAddOnceAsync()
        {
            Requests++;
            return Task.FromResult(Added);
        }
    }

    private static SceneSummaryResponse Scene(Guid id, string name) =>
        new(id, name, Description: null, Icon: null, Color: null, IsEnabled: true, ActionCount: 2,
            LastActivatedAtUtc: null, CreatedAtUtc: DateTimeOffset.UnixEpoch, UpdatedAtUtc: DateTimeOffset.UnixEpoch);

    private static SettingsViewModel BuildQuickSettingsSut(
        FakeSettingsService settings,
        FakeDialogService dialog,
        FakeQuickSettingsTileInstaller? installer = null,
        FakeReeveApiClient? apiClient = null,
        ISessionService? sessionService = null) =>
        new(
            apiClient ?? new FakeReeveApiClient(),
            dialog,
            new FakeGeolocationService(),
            settings,
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(), new RecordingBabyMonitorSessions(),
            sessionService: sessionService,
            apiConfigurationStore: null,
            signOutSheet: null,
            quickSettingsTileInstaller: installer);

    [Fact]
    public async Task A_role_without_a_scene_permission_has_no_scene_slots_row_and_is_never_asked_for_scenes()
    {
        var settings = new FakeSettingsService();
        await settings.SetSceneSlotAsync(1, Guid.NewGuid());
        var requested = false;
        var api = new FakeReeveApiClient
        {
            ScenesHandler = _ =>
            {
                requested = true;
                return Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([]);
            },
        };
        var session = new FakeSessionService { CurrentUser = TestData.DefaultUser with { Permissions = ["devices.view"] } };
        var sut = BuildQuickSettingsSut(settings, new FakeDialogService(), apiClient: api, sessionService: session);

        await sut.InitializeAsync();

        sut.CanUseScenes.Should().BeFalse();
        requested.Should().BeFalse();
        sut.SceneSlots[0].ValueLabel.Should().Be(SettingsViewModel.UnmappedSceneSlotLabel);
    }

    [Fact]
    public async Task Turning_on_the_Quick_Settings_row_offers_the_system_add_tile_prompt_exactly_once()
    {
        var settings = new FakeSettingsService();
        var installer = new FakeQuickSettingsTileInstaller();
        var sut = BuildQuickSettingsSut(settings, new FakeDialogService(), installer);

        sut.ShowInQuickSettings = false;
        sut.ShowInQuickSettings = true;
        await sut.QuickSettingsTileOffer;

        installer.Requests.Should().Be(1, "turning the row on offers the add-tile prompt");

        sut.ShowInQuickSettings = false;
        sut.ShowInQuickSettings = true;
        await sut.QuickSettingsTileOffer;

        installer.Requests.Should().Be(1, "the app offers the prompt ONCE — a second turn-on must not re-ask");
    }

    [Fact]
    public async Task The_add_tile_prompt_is_offered_once_across_view_model_lifetimes()
    {
        var settings = new FakeSettingsService();
        var installer = new FakeQuickSettingsTileInstaller();

        var first = BuildQuickSettingsSut(settings, new FakeDialogService(), installer);
        await first.InitializeAsync();
        await first.QuickSettingsTileOffer;
        installer.Requests.Should().Be(1, "the first visit offers the prompt");

        var second = BuildQuickSettingsSut(settings, new FakeDialogService(), installer);
        await second.InitializeAsync();
        await second.QuickSettingsTileOffer;
        installer.Requests.Should().Be(1, "the persisted flag must stop a brand-new view-model re-offering");

        (await settings.GetAddTilePromptShownAsync()).Should().BeTrue("the offer must be recorded to persist 'once'");
    }

    [Fact]
    public async Task An_unavailable_add_tile_prompt_explains_the_manual_add_instead_of_claiming_success()
    {
        var dialog = new FakeDialogService();
        var installer = new FakeQuickSettingsTileInstaller { Added = false };
        var sut = BuildQuickSettingsSut(new FakeSettingsService(), dialog, installer);

        await sut.InitializeAsync();
        await sut.QuickSettingsTileOffer;

        installer.Requests.Should().Be(1);
        dialog.Alerts.Should().ContainSingle(a => a.Title == SettingsViewModel.ManualAddTileTitle)
            .Which.Message.Should().Be(SettingsViewModel.ManualAddTileMessage);
    }

    [Fact]
    public async Task A_tile_the_system_actually_added_shows_no_manual_add_explanation()
    {
        var dialog = new FakeDialogService();
        var installer = new FakeQuickSettingsTileInstaller { Added = true };
        var sut = BuildQuickSettingsSut(new FakeSettingsService(), dialog, installer);

        await sut.InitializeAsync();
        await sut.QuickSettingsTileOffer;

        dialog.Alerts.Should().NotContain(a => a.Title == SettingsViewModel.ManualAddTileTitle,
            "the tile is on the shade — telling the user to add it by hand would be wrong");
    }

    [Fact]
    public async Task The_add_tile_prompt_is_never_offered_while_the_Quick_Settings_row_is_off()
    {
        var settings = new FakeSettingsService();
        await settings.SetShowInQuickSettingsEnabledAsync(false);
        var installer = new FakeQuickSettingsTileInstaller();
        var sut = BuildQuickSettingsSut(settings, new FakeDialogService(), installer);

        await sut.InitializeAsync();
        await sut.QuickSettingsTileOffer;

        installer.Requests.Should().Be(0);
        (await settings.GetAddTilePromptShownAsync()).Should().BeFalse(
            "not offering must not burn the one-shot — the user may turn the row on later");
    }

    [Fact]
    public async Task Initialize_labels_each_slot_with_its_mapped_scene_name_and_Choose_a_scene_when_unmapped()
    {
        var evening = Guid.NewGuid();
        var settings = new FakeSettingsService();
        await settings.SetSceneSlotAsync(2, evening);
        var api = new FakeReeveApiClient
        {
            ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([Scene(evening, "Evening")]),
        };
        var sut = BuildQuickSettingsSut(settings, new FakeDialogService(), apiClient: api);

        await sut.InitializeAsync();

        sut.SceneSlots.Should().HaveCount(3, "the hard limit is exactly three manifest-declared tiles");
        sut.SceneSlots.Select(s => s.Slot).Should().Equal(1, 2, 3);
        sut.SceneSlots.Select(s => s.Title).Should().Equal(
            "Quick Settings tile 1", "Quick Settings tile 2", "Quick Settings tile 3");
        sut.SceneSlots[1].ValueLabel.Should().Be("Evening", "slot 2 is mapped to the Evening scene");
        sut.SceneSlots[0].ValueLabel.Should().Be(SettingsViewModel.UnmappedSceneSlotLabel);
        sut.SceneSlots[2].ValueLabel.Should().Be(SettingsViewModel.UnmappedSceneSlotLabel);
    }

    [Fact]
    public async Task A_slot_mapped_to_a_scene_the_server_no_longer_returns_reads_as_unmapped()
    {
        var stale = Guid.NewGuid();
        var settings = new FakeSettingsService();
        await settings.SetSceneSlotAsync(1, stale);
        var sut = BuildQuickSettingsSut(settings, new FakeDialogService());

        await sut.InitializeAsync();

        sut.SceneSlots[0].ValueLabel.Should().Be(SettingsViewModel.UnmappedSceneSlotLabel);
        sut.SceneSlots[0].SceneId.Should().BeNull(
            "keeping the stale id would make the slot sheet tick a scene that is not in its own option list");
    }

    [Fact]
    public async Task Opening_a_slot_selector_offers_the_runnable_scenes_plus_a_clear_option_and_marks_the_current_one()
    {
        var evening = Guid.NewGuid();
        var movie = Guid.NewGuid();
        var settings = new FakeSettingsService();
        await settings.SetSceneSlotAsync(3, movie);
        var api = new FakeReeveApiClient
        {
            ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>(
                [Scene(evening, "Evening"), Scene(movie, "Movie night")]),
        };
        var sut = BuildQuickSettingsSut(settings, new FakeDialogService(), apiClient: api);
        await sut.InitializeAsync();

        SceneSlotPickerViewModel? presented = null;
        sut.SceneSlotPickerRequested += picker => presented = picker;

        await sut.SceneSlots[2].OpenCommand.ExecuteAsync(null);

        presented.Should().NotBeNull("the selector is a host SHEET, not a Picker (locked exit criterion)");
        presented!.Slot.Should().Be(3);
        presented.Title.Should().Be("Quick Settings tile 3");
        presented.Options.Select(o => o.Name).Should().Equal(
            SettingsViewModel.NoSceneOptionLabel, "Evening", "Movie night");
        presented.Options.Single(o => o.IsSelected).SceneId.Should().Be(movie);
    }

    [Fact]
    public async Task Choosing_a_scene_persists_it_to_the_slot_and_relabels_the_row()
    {
        var evening = Guid.NewGuid();
        var settings = new FakeSettingsService();
        var api = new FakeReeveApiClient
        {
            ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([Scene(evening, "Evening")]),
        };
        var sut = BuildQuickSettingsSut(settings, new FakeDialogService(), apiClient: api);
        await sut.InitializeAsync();

        SceneSlotPickerViewModel? presented = null;
        sut.SceneSlotPickerRequested += picker => presented = picker;
        await sut.SceneSlots[0].OpenCommand.ExecuteAsync(null);

        var closed = false;
        presented!.Closed = () => closed = true;
        await presented.ChooseCommand.ExecuteAsync(presented.Options.Single(o => o.SceneId == evening));

        (await settings.GetSceneSlotAsync(1)).Should().Be(evening, "the tile mapping must survive process death");
        sut.SceneSlots[0].ValueLabel.Should().Be("Evening", "the row must show what the tile will now run");
        closed.Should().BeTrue("choosing dismisses the sheet");
    }

    [Fact]
    public async Task Choosing_no_scene_unmaps_the_slot_and_restores_the_Choose_a_scene_label()
    {
        var evening = Guid.NewGuid();
        var settings = new FakeSettingsService();
        await settings.SetSceneSlotAsync(1, evening);
        var api = new FakeReeveApiClient
        {
            ScenesHandler = _ => Task.FromResult<IReadOnlyCollection<SceneSummaryResponse>>([Scene(evening, "Evening")]),
        };
        var sut = BuildQuickSettingsSut(settings, new FakeDialogService(), apiClient: api);
        await sut.InitializeAsync();
        sut.SceneSlots[0].ValueLabel.Should().Be("Evening");

        SceneSlotPickerViewModel? presented = null;
        sut.SceneSlotPickerRequested += picker => presented = picker;
        await sut.SceneSlots[0].OpenCommand.ExecuteAsync(null);
        await presented!.ChooseCommand.ExecuteAsync(presented.Options.Single(o => o.SceneId is null));

        (await settings.GetSceneSlotAsync(1)).Should().BeNull();
        sut.SceneSlots[0].ValueLabel.Should().Be(SettingsViewModel.UnmappedSceneSlotLabel);
    }

    [Fact]
    public async Task A_failed_scene_fetch_says_so_rather_than_opening_an_empty_selector()
    {
        var dialog = new FakeDialogService();
        var api = new FakeReeveApiClient
        {
            ScenesHandler = _ => throw new ApiException(500, "scenes unavailable"),
        };
        var sut = BuildQuickSettingsSut(new FakeSettingsService(), dialog, apiClient: api);
        await sut.InitializeAsync();

        var presented = false;
        sut.SceneSlotPickerRequested += _ => presented = true;
        dialog.Alerts.Clear();

        await sut.SceneSlots[0].OpenCommand.ExecuteAsync(null);

        presented.Should().BeFalse("an empty sheet would read as 'you have no scenes', which is not what happened");
        dialog.Alerts.Should().ContainSingle(a => a.Title == SettingsViewModel.SceneLoadFailedTitle);
    }

    [Fact]
    public async Task The_security_row_opens_the_account_security_screen()
    {
        var navigator = new FakeNavigator();
        var sut = new SettingsViewModel(
            new FakeReeveApiClient(),
            new FakeDialogService(),
            new FakeGeolocationService(),
            new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(), new RecordingBabyMonitorSessions(),
            navigator: navigator);

        await sut.OpenSecurityCommand.ExecuteAsync(null);

        navigator.LastRoute.Should().Be("security");
        navigator.SecurityNavigations.Should().Be(1);
    }

    [Fact]
    public async Task The_security_row_is_inert_rather_than_fatal_when_no_navigator_is_wired()
    {
        var sut = new SettingsViewModel(
            new FakeReeveApiClient(),
            new FakeDialogService(),
            new FakeGeolocationService(),
            new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(), new RecordingBabyMonitorSessions());

        var act = async () => await sut.OpenSecurityCommand.ExecuteAsync(null);

        await act.Should().NotThrowAsync(
            "the navigator is an optional trailing dependency on this view-model, exactly as it is for the "
            + "ecosystems row; a null must be a no-op and never an unhandled exception from a tap");
    }
}
