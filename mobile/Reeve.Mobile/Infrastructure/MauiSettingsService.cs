using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiSettingsService : ISettingsService, IInstallationIdFallbackStore
{
    private const string BiometricUnlockEnabledKey = "reeve.biometric.unlock.enabled";
    private const string InstallationIdKey = "reeve.installationId";
    private const string DefaultOnboardingInstanceKeyPrefix = "onboarding.default.";
    private const string ThemeKey = "reeve.theme";
    private const string ShareLocationKey = "reeve.share-location";
    private const string ShowInQuickSettingsKey = "reeve.quicksettings.visible";
    private const string AutoPreviewCamerasKey = "reeve.cameras.auto-preview";
    private const string NotifyWhenClosedKey = "reeve.notify-when-closed";
    private const string SceneSlotKeyPrefix = "reeve.quicksettings.slot.";

    private const string SceneSlotOwnerKey = "reeve.quicksettings.slotowner";
    private const string AddTilePromptShownKey = "reeve.quicksettings.addtile.prompted";

    private static string PresenceDeviceHiddenKeyFor(string deviceId) => $"reeve.map.hidden.{deviceId}";

    public Task<bool> GetPresenceDeviceHiddenAsync(string deviceId)
        => Task.FromResult(Preferences.Default.Get(PresenceDeviceHiddenKeyFor(deviceId), false));

    public Task SetPresenceDeviceHiddenAsync(string deviceId, bool hidden)
    {
        Preferences.Default.Set(PresenceDeviceHiddenKeyFor(deviceId), hidden);
        return Task.CompletedTask;
    }

    public Task<string?> GetInstallationIdAsync()
    {
        var raw = Preferences.Default.Get(InstallationIdKey, string.Empty);
        return Task.FromResult(string.IsNullOrWhiteSpace(raw) ? null : raw);
    }

    public Task SetInstallationIdAsync(string installationId)
    {
        Preferences.Default.Set(InstallationIdKey, installationId);
        return Task.CompletedTask;
    }

    public Task<bool> GetBiometricUnlockEnabledAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Preferences.Default.Get(BiometricUnlockEnabledKey, false));
    }

    public Task SetBiometricUnlockEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(BiometricUnlockEnabledKey, enabled);
        return Task.CompletedTask;
    }

    public Task<Guid?> GetDefaultOnboardingInstanceAsync(string kind, CancellationToken cancellationToken = default)
    {
        var raw = Preferences.Default.Get(KeyFor(kind), string.Empty);
        return Task.FromResult(Guid.TryParse(raw, out var id) ? id : (Guid?)null);
    }

    public Task SetDefaultOnboardingInstanceAsync(string kind, Guid pluginInstanceId, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(KeyFor(kind), pluginInstanceId.ToString());
        return Task.CompletedTask;
    }

    public Task<AppThemePreference> GetThemeAsync(CancellationToken cancellationToken = default)
    {
        var raw = Preferences.Default.Get(ThemeKey, AppThemePreference.Dark.ToString());
        return Task.FromResult(Enum.TryParse<AppThemePreference>(raw, out var theme) ? theme : AppThemePreference.Dark);
    }

    public Task SetThemeAsync(AppThemePreference theme, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(ThemeKey, theme.ToString());
        return Task.CompletedTask;
    }

    public Task<bool?> GetShareLocationChoiceAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<bool?>(
            Preferences.Default.ContainsKey(ShareLocationKey) ? Preferences.Default.Get(ShareLocationKey, false) : null);
    }

    public Task<bool> GetShareLocationEnabledAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Preferences.Default.Get(ShareLocationKey, false));
    }

    public Task SetShareLocationEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(ShareLocationKey, enabled);
        return Task.CompletedTask;
    }

    public Task<bool> GetNotifyWhenClosedEnabledAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Preferences.Default.Get(NotifyWhenClosedKey, false));
    }

    public Task SetNotifyWhenClosedEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(NotifyWhenClosedKey, enabled);
        return Task.CompletedTask;
    }

    public Task<bool> GetShowInQuickSettingsEnabledAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Preferences.Default.Get(ShowInQuickSettingsKey, true));
    }

    public Task SetShowInQuickSettingsEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(ShowInQuickSettingsKey, enabled);
        return Task.CompletedTask;
    }

    public event Action? AutoPreviewCamerasChanged;

    public Task<bool> GetAutoPreviewCamerasEnabledAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Preferences.Default.Get(AutoPreviewCamerasKey, false));
    }

    public Task SetAutoPreviewCamerasEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(AutoPreviewCamerasKey, enabled);
        AutoPreviewCamerasChanged?.Invoke();
        return Task.CompletedTask;
    }

    public Task<Guid?> GetSceneSlotAsync(int slot, CancellationToken cancellationToken = default)
    {
        var raw = Preferences.Default.Get(SceneSlotKeyFor(slot), string.Empty);
        return Task.FromResult(Guid.TryParse(raw, out var id) ? id : (Guid?)null);
    }

    public Task SetSceneSlotAsync(int slot, Guid? sceneId, CancellationToken cancellationToken = default)
    {
        var key = SceneSlotKeyFor(slot);
        if (sceneId is { } id)
        {
            Preferences.Default.Set(key, id.ToString());
        }
        else
        {
            Preferences.Default.Remove(key);
        }

        return Task.CompletedTask;
    }

    public Task ClearSceneSlotsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var slot in QuickSettingsSceneSlots.SlotNumbers)
        {
            Preferences.Default.Remove(SceneSlotKeyFor(slot));
        }

        return Task.CompletedTask;
    }

    public Task<Guid?> GetSceneSlotOwnerAsync(CancellationToken cancellationToken = default)
    {
        var raw = Preferences.Default.Get(SceneSlotOwnerKey, string.Empty);
        return Task.FromResult(Guid.TryParse(raw, out var id) ? id : (Guid?)null);
    }

    public Task SetSceneSlotOwnerAsync(Guid? userId, CancellationToken cancellationToken = default)
    {
        if (userId is { } id)
        {
            Preferences.Default.Set(SceneSlotOwnerKey, id.ToString());
        }
        else
        {
            Preferences.Default.Remove(SceneSlotOwnerKey);
        }

        return Task.CompletedTask;
    }

    public Task<bool> GetAddTilePromptShownAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Preferences.Default.Get(AddTilePromptShownKey, false));
    }

    public Task SetAddTilePromptShownAsync(bool shown, CancellationToken cancellationToken = default)
    {
        Preferences.Default.Set(AddTilePromptShownKey, shown);
        return Task.CompletedTask;
    }

    private static string KeyFor(string kind) => $"{DefaultOnboardingInstanceKeyPrefix}{kind}";

    private static string SceneSlotKeyFor(int slot)
    {
        if (!QuickSettingsSceneSlots.SlotNumbers.Contains(slot))
        {
            throw new ArgumentOutOfRangeException(
                nameof(slot), slot, $"Quick Settings scene slots are 1-based and there are exactly {QuickSettingsSceneSlots.SlotCount} of them.");
        }

        return $"{SceneSlotKeyPrefix}{slot}";
    }
}
