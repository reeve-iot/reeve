namespace Reeve.Mobile.Core.Abstractions;

public enum AppThemePreference
{
    Dark,
    Light,
    System,
}

public interface ISettingsService
{
    Task<bool> GetBiometricUnlockEnabledAsync(CancellationToken cancellationToken = default);

    Task SetBiometricUnlockEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task<Guid?> GetDefaultOnboardingInstanceAsync(string kind, CancellationToken cancellationToken = default);

    Task SetDefaultOnboardingInstanceAsync(string kind, Guid pluginInstanceId, CancellationToken cancellationToken = default);

    Task<AppThemePreference> GetThemeAsync(CancellationToken cancellationToken = default);

    Task SetThemeAsync(AppThemePreference theme, CancellationToken cancellationToken = default);

    Task<bool?> GetShareLocationChoiceAsync(CancellationToken cancellationToken = default);

    Task<bool> GetShareLocationEnabledAsync(CancellationToken cancellationToken = default);

    Task SetShareLocationEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task<bool> GetNotifyWhenClosedEnabledAsync(CancellationToken cancellationToken = default);

    Task SetNotifyWhenClosedEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task<bool> GetShowInQuickSettingsEnabledAsync(CancellationToken cancellationToken = default);

    Task SetShowInQuickSettingsEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    Task<bool> GetAutoPreviewCamerasEnabledAsync(CancellationToken cancellationToken = default);

    Task SetAutoPreviewCamerasEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    event Action? AutoPreviewCamerasChanged;

    Task<Guid?> GetSceneSlotAsync(int slot, CancellationToken cancellationToken = default);

    Task SetSceneSlotAsync(int slot, Guid? sceneId, CancellationToken cancellationToken = default);

    Task ClearSceneSlotsAsync(CancellationToken cancellationToken = default);

    Task<Guid?> GetSceneSlotOwnerAsync(CancellationToken cancellationToken = default);

    Task SetSceneSlotOwnerAsync(Guid? userId, CancellationToken cancellationToken = default);

    Task<bool> GetAddTilePromptShownAsync(CancellationToken cancellationToken = default);

    Task SetAddTilePromptShownAsync(bool shown, CancellationToken cancellationToken = default);

    Task<bool> GetPresenceDeviceHiddenAsync(string deviceId);

    Task SetPresenceDeviceHiddenAsync(string deviceId, bool hidden);
}
