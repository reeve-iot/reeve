using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Services.Ecosystems;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private const string ErrorDialogTitle = "Error";

    private readonly IReeveApiClient apiClient;
    private readonly IDialogService dialogService;
    private readonly IGeolocationService geolocationService;
    private readonly ISettingsService settingsService;
    private readonly IBiometricAuthenticator biometricAuthenticator;
    private readonly IOnboardingApiClient onboardingApiClient;

    private readonly ISessionService? sessionService;
    private readonly IApiConfigurationStore? apiConfigurationStore;
    private readonly ISignOutSheet? signOutSheet;

    private readonly IAppNavigator? navigator;

    private readonly ILocationSharingController? locationSharing;
    private readonly ILocationReportStatus? locationReportStatus;
    private readonly IMainThreadDispatcher? mainThreadDispatcher;
    private bool watchingLocationReportStatus;

    private readonly IBackgroundDeliveryController? backgroundDelivery;
    private readonly IBabyMonitorSessions babyMonitor;
    private readonly TimeProvider timeProvider;

    private IQuickSettingsTileInstaller? quickSettingsTileInstaller;

    private bool offeringQuickSettingsTile;

    private bool homeLoaded;

    private bool loadingPreferences;

    private bool revertingShareLocation;

    [ObservableProperty]
    public partial double? Latitude { get; set; }

    [ObservableProperty]
    public partial double? Longitude { get; set; }

    [ObservableProperty]
    public partial double RadiusMeters { get; set; } = 100;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool BiometricUnlockEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsBiometricAvailable { get; set; }
    public ObservableCollection<OnboardingDefaultViewModel> OnboardingDefaults { get; } = [];

    [ObservableProperty]
    public partial bool HasOnboardingDefaults { get; set; }
    public string AppVersion { get; }

    public const string ServerVersionPending = "Checking";

    public static readonly TimeSpan ServerVersionBudget = TimeSpan.FromSeconds(8);

    public const string ServerConnected = "Connected";
    public const string ServerNotReachable = "Not reachable";

    [ObservableProperty]
    public partial string ServerStatus { get; set; } = ServerVersionPending;

    [ObservableProperty]
    public partial ReadinessLight ServerStatusLight { get; set; } = ReadinessLight.Info;

    [ObservableProperty]
    public partial string ServerVersion { get; set; } = ServerVersionPending;

    [ObservableProperty]
    public partial bool HasUser { get; set; }

    [ObservableProperty]
    public partial string DisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Email { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RoleSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AccountInitial { get; set; } = "?";

    [ObservableProperty]
    public partial bool ShowsEcosystemsRow { get; set; }

    [ObservableProperty]
    public partial bool ShowsIntegrationActionsRow { get; set; }

    [ObservableProperty]
    public partial bool ShareLocation { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLocationReportProblem))]
    public partial string LocationReportProblem { get; set; } = string.Empty;

    public const string LocationPermissionMissingMessage =
        "Android does not let Reeve use your location. Allow it in this phone's app settings.";

    public bool HasLocationReportProblem => LocationReportProblem.Length > 0;

    [ObservableProperty]
    public partial bool ShowInQuickSettings { get; set; } = true;

    [ObservableProperty]
    public partial bool AutoPreviewCameras { get; set; }

    [ObservableProperty]
    public partial bool NotifyWhenClosed { get; set; }

    [ObservableProperty]
    public partial AppThemePreference ThemePreference { get; set; } = AppThemePreference.Dark;

    [ObservableProperty]
    public partial string ServerAddress { get; set; } = string.Empty;

    public const string UnmappedSceneSlotLabel = "Choose a scene";

    public const string NoSceneOptionLabel = "No scene";

    public const string ManualAddTileTitle = "Add the tile yourself";

    public const string ManualAddTileMessage =
        "This phone can't add the tile for you. Open Quick Settings, tap the edit (pencil) button, then drag the " +
        "Reeve scene tiles into the panel.";

    public const string SceneLoadFailedTitle = "Couldn't load your scenes";

    [ObservableProperty]
    public partial string SceneSlotsSummary { get; set; } = QuickSettingsSceneSummary.Describe([], QuickSettingsSceneSlots.SlotNumbers.Count);
    public ObservableCollection<SceneSlotRowViewModel> SceneSlots { get; } = [];

    [ObservableProperty]
    public partial bool CanUseScenes { get; set; } = true;

    public event Action<SceneSlotPickerViewModel>? SceneSlotPickerRequested;

    public event Action? SceneSlotsOverviewRequested;

    public Task QuickSettingsTileOffer { get; private set; } = Task.CompletedTask;

    public SettingsViewModel(
        IReeveApiClient apiClient,
        IDialogService dialogService,
        IGeolocationService geolocationService,
        ISettingsService settingsService,
        IBiometricAuthenticator biometricAuthenticator,
        IOnboardingApiClient onboardingApiClient,
        IAppVersionProvider appVersionProvider,
        IBabyMonitorSessions babyMonitor,
        ISessionService? sessionService = null,
        IApiConfigurationStore? apiConfigurationStore = null,
        ISignOutSheet? signOutSheet = null,
        IQuickSettingsTileInstaller? quickSettingsTileInstaller = null,
        IAppNavigator? navigator = null,
        ILocationSharingController? locationSharing = null,
        IBackgroundDeliveryController? backgroundDelivery = null,
        TimeProvider? timeProvider = null,
        ILocationReportStatus? locationReportStatus = null,
        IMainThreadDispatcher? mainThreadDispatcher = null)
    {
        this.locationReportStatus = locationReportStatus;
        this.mainThreadDispatcher = mainThreadDispatcher;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.apiClient = apiClient;
        this.dialogService = dialogService;
        this.geolocationService = geolocationService;
        this.settingsService = settingsService;
        this.biometricAuthenticator = biometricAuthenticator;
        this.onboardingApiClient = onboardingApiClient;
        this.sessionService = sessionService;
        this.apiConfigurationStore = apiConfigurationStore;
        this.signOutSheet = signOutSheet;
        this.quickSettingsTileInstaller = quickSettingsTileInstaller;
        this.navigator = navigator;
        this.locationSharing = locationSharing;
        this.backgroundDelivery = backgroundDelivery;
        this.babyMonitor = babyMonitor;
        AppVersion = $"{appVersionProvider.DisplayVersion} (build {appVersionProvider.BuildNumber})";

        RefreshEcosystemsEntry();

        foreach (var slot in QuickSettingsSceneSlots.SlotNumbers)
        {
            SceneSlots.Add(new SceneSlotRowViewModel(slot, OpenSceneSlotPickerAsync));
        }
    }

    public void AttachQuickSettingsTileInstaller(IQuickSettingsTileInstaller installer) =>
        quickSettingsTileInstaller = installer;

    [RelayCommand]
    public async Task InitializeAsync()
    {
        IsBusy = true;
        try
        {
            var serverVersionRead = LoadServerVersionAsync();

            var alerted = false;

            try
            {
                var home = await apiClient.GetHomeAsync();
                Latitude = home.Latitude;
                Longitude = home.Longitude;
                RadiusMeters = home.RadiusMeters;
                homeLoaded = true;
            }
            catch (Exception ex)
            {
                await dialogService.DisplayAlertAsync(ErrorDialogTitle, $"Failed to load home settings: {ex.Message}", "OK");
                alerted = true;
            }

            try
            {
                IsBiometricAvailable = await biometricAuthenticator.IsAvailableAsync();
                BiometricUnlockEnabled = await settingsService.GetBiometricUnlockEnabledAsync();
                await LoadOnboardingDefaultsAsync();
            }
            catch (Exception ex)
            {
                if (!alerted)
                {
                    await dialogService.DisplayAlertAsync(ErrorDialogTitle, $"Failed to load device settings: {ex.Message}", "OK");
                }
            }

            try
            {
                await LoadAccountAndPreferencesAsync();
            }
            catch
            {
            }

            try
            {
                await LoadSceneSlotsAsync();
            }
            catch
            {
            }

            QuickSettingsTileOffer = OfferQuickSettingsTileOnceAsync();

            await serverVersionRead;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadServerVersionAsync()
    {
        try
        {
            using var budget = new CancellationTokenSource(ServerVersionBudget, timeProvider);
            ServerVersion = ServerVersionLabel.Describe(await apiClient.GetServerVersionAsync(budget.Token));
            SetServerStatus(true);
        }
        catch (ApiException ex)
        {
            ServerVersion = ServerVersionLabel.Unavailable;
            SetServerStatus(ex.StatusCode < 500);
        }
        catch (Exception)
        {
            ServerVersion = ServerVersionLabel.Unavailable;
            SetServerStatus(false);
        }
    }

    private void SetServerStatus(bool reachable)
    {
        ServerStatus = reachable ? ServerConnected : ServerNotReachable;
        ServerStatusLight = reachable ? ReadinessLight.Green : ReadinessLight.Red;
    }

    [RelayCommand]
    private void OpenSceneSlots() => SceneSlotsOverviewRequested?.Invoke();

    private void RefreshSceneSlotsSummary() =>
        SceneSlotsSummary = QuickSettingsSceneSummary.Describe(
            SceneSlots.Where(row => row.SceneId is not null).Select(row => row.ValueLabel),
            SceneSlots.Count);

    private async Task LoadSceneSlotsAsync(CancellationToken cancellationToken = default)
    {
        CanUseScenes = MobilePermissions.MayOfferScenes(sessionService?.CurrentUser);
        var mapped = new Guid?[SceneSlots.Count];
        for (var i = 0; i < SceneSlots.Count; i++)
        {
            mapped[i] = await settingsService.GetSceneSlotAsync(SceneSlots[i].Slot, cancellationToken);
        }

        var names = new Dictionary<Guid, string>();
        if (CanUseScenes && Array.Exists(mapped, id => id is not null))
        {
            foreach (var scene in await apiClient.GetScenesAsync(cancellationToken))
            {
                names[scene.Id] = scene.Name;
            }
        }

        for (var i = 0; i < SceneSlots.Count; i++)
        {
            if (mapped[i] is { } sceneId && names.TryGetValue(sceneId, out var name))
            {
                SceneSlots[i].Apply(sceneId, name);
            }
            else
            {
                SceneSlots[i].Apply(null, UnmappedSceneSlotLabel);
            }
        }

        RefreshSceneSlotsSummary();
    }

    public async Task OfferQuickSettingsTileOnceAsync(CancellationToken cancellationToken = default)
    {
        if (quickSettingsTileInstaller is not { } installer || offeringQuickSettingsTile)
        {
            return;
        }

        if (!ShowInQuickSettings)
        {
            return;
        }

        offeringQuickSettingsTile = true;
        try
        {
            if (await settingsService.GetAddTilePromptShownAsync(cancellationToken))
            {
                return;
            }

            await settingsService.SetAddTilePromptShownAsync(true, cancellationToken);

            bool added;
            try
            {
                added = await installer.RequestAddOnceAsync();
            }
            catch
            {
                added = false;
            }

            if (!added)
            {
                await dialogService.DisplayAlertAsync(ManualAddTileTitle, ManualAddTileMessage, "OK");
            }
        }
        catch
        {
        }
        finally
        {
            offeringQuickSettingsTile = false;
        }
    }

    private async Task OpenSceneSlotPickerAsync(SceneSlotRowViewModel row)
    {
        if (!CanUseScenes)
        {
            return;
        }

        IReadOnlyCollection<SceneSummaryResponse> scenes;
        try
        {
            scenes = await apiClient.GetScenesAsync();
        }
        catch (Exception ex)
        {
            await dialogService.DisplayAlertAsync(SceneLoadFailedTitle, $"Failed to load your scenes: {ex.Message}", "OK");
            return;
        }

        var options = new List<SceneSlotOption> { new(null, NoSceneOptionLabel) };
        options.AddRange(scenes.Select(scene => new SceneSlotOption(scene.Id, scene.Name)));
        foreach (var option in options)
        {
            option.IsSelected = option.SceneId == row.SceneId;
        }

        var picker = new SceneSlotPickerViewModel(row.Slot, row.Title, options, option => AssignSceneSlotAsync(row, option));
        SceneSlotPickerRequested?.Invoke(picker);
    }

    private async Task AssignSceneSlotAsync(SceneSlotRowViewModel row, SceneSlotOption option)
    {
        await settingsService.SetSceneSlotAsync(row.Slot, option.SceneId);
        row.Apply(option.SceneId, option.SceneId is null ? UnmappedSceneSlotLabel : option.Name);
        RefreshSceneSlotsSummary();
    }

    public async Task LoadOnboardingDefaultsAsync(CancellationToken cancellationToken = default)
    {
        OnboardingDefaults.Clear();

        if (!MobilePermissions.MayAddDevices(sessionService?.CurrentUser))
        {
            HasOnboardingDefaults = false;
            return;
        }

        var offers = await onboardingApiClient.GetOffersAsync(cancellationToken);
        var groups = offers
            .GroupBy(offer => offer.Kind, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() >= 2)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var choices = group.Select(offer => new OnboardingDefaultChoice(offer.PluginInstanceId, offer.DisplayName));
            var picker = new OnboardingDefaultViewModel(group.Key, choices, settingsService);

            var stored = await settingsService.GetDefaultOnboardingInstanceAsync(group.Key, cancellationToken);
            picker.PreselectWithoutPersist(stored);

            OnboardingDefaults.Add(picker);
        }

        HasOnboardingDefaults = OnboardingDefaults.Count > 0;
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (!homeLoaded)
        {
            await dialogService.DisplayAlertAsync(
                "Home not loaded",
                "Your current home location hasn't loaded yet. Reopen Settings once it loads before saving, so you don't overwrite it.",
                "OK");
            return;
        }

        if (Latitude is null || Longitude is null)
        {
            await dialogService.DisplayAlertAsync(
                "No location",
                "The home has no location yet. Use the current location first, then save.",
                "OK");
            return;
        }

        if (!IsValidLatitude(Latitude.Value) || !IsValidLongitude(Longitude.Value) || !IsValidRadius(RadiusMeters))
        {
            await dialogService.DisplayAlertAsync(
                "Invalid values",
                "Enter a latitude between -90 and 90, a longitude between -180 and 180, and a radius between 1 and 100000 meters.",
                "OK");
            return;
        }

        IsBusy = true;
        try
        {
            await apiClient.UpdateHomeLocationAsync(new UpdateHomeLocationRequest(Latitude, Longitude, RadiusMeters));
            await dialogService.DisplayAlertAsync("Success", "Home location updated successfully.", "OK");
        }
        catch (Exception ex)
        {
            await dialogService.DisplayAlertAsync(ErrorDialogTitle, $"Failed to save home settings: {ex.Message}", "OK");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static bool IsValidLatitude(double value) => double.IsFinite(value) && value is >= -90 and <= 90;

    private static bool IsValidLongitude(double value) => double.IsFinite(value) && value is >= -180 and <= 180;

    private static bool IsValidRadius(double value) => double.IsFinite(value) && value is >= 1 and <= 100_000;

    [RelayCommand]
    public async Task SetCurrentLocationAsync()
    {
        IsBusy = true;
        try
        {
            var location = await geolocationService.GetCurrentLocationAsync();
            if (location != null)
            {
                Latitude = location.Latitude;
                Longitude = location.Longitude;
                homeLoaded = true;
            }
        }
        catch (Exception ex)
        {
            await dialogService.DisplayAlertAsync(ErrorDialogTitle, $"Failed to get current location: {ex.Message}", "OK");
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnBiometricUnlockEnabledChanged(bool value)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await settingsService.SetBiometricUnlockEnabledAsync(value);
            }
            catch (Exception ex)
            {
                await dialogService.DisplayAlertAsync(ErrorDialogTitle, $"Failed to save biometric unlock setting: {ex.Message}", "OK");
            }
        });
    }

    private async Task LoadAccountAndPreferencesAsync(CancellationToken cancellationToken = default)
    {
        loadingPreferences = true;
        try
        {
            var user = sessionService?.CurrentUser;
            if (user is not null)
            {
                var name = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName;
                DisplayName = name;
                Email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
                RoleSummary = DeriveRoleSummary(user);
                AccountInitial = DeriveInitial(name);
                HasUser = true;
            }
            else
            {
                HasUser = false;
            }

            var address = sessionService?.BaseUrl;
            if (string.IsNullOrWhiteSpace(address) && apiConfigurationStore is not null)
            {
                address = await apiConfigurationStore.GetBaseUrlAsync(cancellationToken);
            }

            ServerAddress = address ?? string.Empty;

            RefreshEcosystemsEntry();

            ThemePreference = await settingsService.GetThemeAsync(cancellationToken);
            ShareLocation = await settingsService.GetShareLocationEnabledAsync(cancellationToken);
            WatchLocationReportStatus();
            LocationReportProblem = locationReportStatus?.Refusal ?? await DescribeMissingLocationPermissionAsync(cancellationToken);
            ShowInQuickSettings = await settingsService.GetShowInQuickSettingsEnabledAsync(cancellationToken);
            NotifyWhenClosed = await settingsService.GetNotifyWhenClosedEnabledAsync(cancellationToken);
            AutoPreviewCameras = await settingsService.GetAutoPreviewCamerasEnabledAsync(cancellationToken);
        }
        finally
        {
            loadingPreferences = false;
        }
    }

    private async Task<string> DescribeMissingLocationPermissionAsync(CancellationToken cancellationToken) =>
        ShareLocation && locationSharing is not null && !await locationSharing.CanReadLocationAsync(cancellationToken)
            ? LocationPermissionMissingMessage
            : string.Empty;

    public void Deactivate()
    {
        if (locationReportStatus is null || !watchingLocationReportStatus)
        {
            return;
        }

        watchingLocationReportStatus = false;
        locationReportStatus.RefusalChanged -= OnLocationReportRefusalChanged;
    }

    private void WatchLocationReportStatus()
    {
        if (locationReportStatus is null || watchingLocationReportStatus)
        {
            return;
        }

        watchingLocationReportStatus = true;
        locationReportStatus.RefusalChanged += OnLocationReportRefusalChanged;
    }

    private void OnLocationReportRefusalChanged()
    {
        void Show() => LocationReportProblem = locationReportStatus?.Refusal ?? string.Empty;

        if (mainThreadDispatcher is null)
        {
            Show();
            return;
        }

        mainThreadDispatcher.Post(Show);
    }

    private void RefreshEcosystemsEntry()
    {
        ShowsEcosystemsRow = EcosystemsEntry.ShowsRow(sessionService?.CurrentUser);
        ShowsIntegrationActionsRow = sessionService?.CurrentUser?.Permissions?.Contains(
            MobilePermissions.IntegrationsManage, StringComparer.Ordinal) == true;
    }

    [RelayCommand]
    public Task OpenIntegrationActionsAsync() => navigator?.GoToIntegrationActionsAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task OpenEcosystemsAsync() => navigator?.GoToEcosystemsAsync() ?? Task.CompletedTask;

    [RelayCommand]
    public Task OpenSecurityAsync() => navigator?.GoToSecurityAsync() ?? Task.CompletedTask;

    private static string DeriveRoleSummary(CurrentUserResponse user)
    {
        var roles = user.Roles ?? [];
        var permissions = user.Permissions ?? [];

        var controlsEverything =
            roles.Any(r => r.Equals("owner", StringComparison.OrdinalIgnoreCase) || r.Equals("admin", StringComparison.OrdinalIgnoreCase) || r.Equals("administrator", StringComparison.OrdinalIgnoreCase)) ||
            permissions.Any(p => p is "*" || p.Equals("admin", StringComparison.OrdinalIgnoreCase));

        if (controlsEverything)
        {
            return "can control everything";
        }

        return roles.Count > 0 ? roles.First().ToLowerInvariant() : "limited access";
    }

    private static string DeriveInitial(string name)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) ? "?" : trimmed[..1].ToUpperInvariant();
    }

    partial void OnThemePreferenceChanged(AppThemePreference value)
    {
        if (loadingPreferences)
        {
            return;
        }

        _ = settingsService.SetThemeAsync(value);
    }

    private async Task ApplyShareLocationAsync(ILocationSharingController sharing, bool requested)
    {
        var enabled = await sharing.SetSharingEnabledAsync(requested, CancellationToken.None);
        LocationReportProblem = string.Empty;
        if (enabled == ShareLocation)
        {
            return;
        }

        revertingShareLocation = true;
        try
        {
            ShareLocation = enabled;
        }
        finally
        {
            revertingShareLocation = false;
        }
    }

    partial void OnShareLocationChanged(bool value)
    {
        if (loadingPreferences || revertingShareLocation)
        {
            return;
        }

        if (locationSharing is not null)
        {
            _ = ApplyShareLocationAsync(locationSharing, value);
            return;
        }

        _ = settingsService.SetShareLocationEnabledAsync(value);
    }

    partial void OnNotifyWhenClosedChanged(bool value)
    {
        if (loadingPreferences)
        {
            return;
        }

        if (backgroundDelivery is not null)
        {
            _ = backgroundDelivery.SetEnabledAsync(value, CancellationToken.None);
            return;
        }

        _ = settingsService.SetNotifyWhenClosedEnabledAsync(value);
    }

    partial void OnAutoPreviewCamerasChanged(bool value)
    {
        if (loadingPreferences)
        {
            return;
        }

        _ = settingsService.SetAutoPreviewCamerasEnabledAsync(value);
    }

    partial void OnShowInQuickSettingsChanged(bool value)
    {
        if (loadingPreferences)
        {
            return;
        }

        _ = settingsService.SetShowInQuickSettingsEnabledAsync(value);

        if (value)
        {
            QuickSettingsTileOffer = OfferQuickSettingsTileOnceAsync();
        }
    }

    [RelayCommand]
    public void BeginSignOut() => signOutSheet?.Show(ConfirmSignOutCommand, CancelSignOutCommand);

    [RelayCommand]
    public void CancelSignOut() => signOutSheet?.Close();

    [RelayCommand]
    public async Task ConfirmSignOutAsync()
    {
        signOutSheet?.Close();

        if (sessionService is null)
        {
            return;
        }

        try
        {
            await babyMonitor.StopAllAsync(StopReason.SignOut, TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SettingsViewModel: stopping the baby monitor failed — {ex.Message}");
        }

        try
        {
            await sessionService.LogoutAsync();
        }
        catch (Exception ex)
        {
            await dialogService.DisplayAlertAsync(ErrorDialogTitle, $"Failed to sign out: {ex.Message}", "OK");
        }
    }
}

public partial class OnboardingDefaultViewModel : ObservableObject
{
    private readonly ISettingsService settingsService;
    private bool suppressPersist;

    public string Kind { get; }

    public ObservableCollection<OnboardingDefaultChoice> Choices { get; } = [];

    [ObservableProperty]
    public partial OnboardingDefaultChoice? SelectedChoice { get; set; }

    public OnboardingDefaultViewModel(string kind, IEnumerable<OnboardingDefaultChoice> choices, ISettingsService settingsService)
    {
        Kind = kind;
        this.settingsService = settingsService;
        foreach (var choice in choices)
        {
            Choices.Add(choice);
        }
    }

    public void PreselectWithoutPersist(Guid? defaultInstance)
    {
        suppressPersist = true;
        try
        {
            SelectedChoice = defaultInstance is Guid id
                ? Choices.FirstOrDefault(choice => choice.PluginInstanceId == id)
                : null;
        }
        finally
        {
            suppressPersist = false;
        }
    }

    partial void OnSelectedChoiceChanged(OnboardingDefaultChoice? value)
    {
        if (suppressPersist || value is null)
        {
            return;
        }

        _ = settingsService.SetDefaultOnboardingInstanceAsync(Kind, value.PluginInstanceId);
    }
}

public sealed record OnboardingDefaultChoice(Guid PluginInstanceId, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class SceneSlotRowViewModel : ObservableObject
{
    private readonly Func<SceneSlotRowViewModel, Task> open;

    public SceneSlotRowViewModel(int slot, Func<SceneSlotRowViewModel, Task> open)
    {
        Slot = slot;
        Title = $"Quick Settings tile {slot}";
        this.open = open;
    }

    public int Slot { get; }

    public string Title { get; }

    [ObservableProperty]
    public partial Guid? SceneId { get; set; }

    [ObservableProperty]
    public partial string ValueLabel { get; set; } = SettingsViewModel.UnmappedSceneSlotLabel;

    public void Apply(Guid? sceneId, string valueLabel)
    {
        SceneId = sceneId;
        ValueLabel = valueLabel;
    }

    [RelayCommand]
    private Task OpenAsync() => open(this);
}

public sealed partial class SceneSlotOption : ObservableObject
{
    public SceneSlotOption(Guid? sceneId, string name)
    {
        SceneId = sceneId;
        Name = name;
    }

    public Guid? SceneId { get; }

    public string Name { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public sealed partial class SceneSlotPickerViewModel : ObservableObject
{
    private readonly Func<SceneSlotOption, Task> chosen;

    public SceneSlotPickerViewModel(int slot, string title, IEnumerable<SceneSlotOption> options, Func<SceneSlotOption, Task> chosen)
    {
        Slot = slot;
        Title = title;
        Options = [.. options];
        this.chosen = chosen;
    }

    public int Slot { get; }

    public string Title { get; }

    public ObservableCollection<SceneSlotOption> Options { get; }

    public Action? Closed { get; set; }

    [RelayCommand]
    private async Task ChooseAsync(SceneSlotOption? option)
    {
        if (option is null)
        {
            return;
        }

        await chosen(option);

        foreach (var candidate in Options)
        {
            candidate.IsSelected = candidate.SceneId == option.SceneId;
        }

        Closed?.Invoke();
    }
}
