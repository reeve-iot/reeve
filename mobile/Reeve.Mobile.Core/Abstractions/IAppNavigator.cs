namespace Reeve.Mobile.Core.Abstractions;

public interface IAppNavigator
{
    Task GoToLoginAsync();

    Task GoToHomeAsync();

    Task GoToChangePasswordAsync();

    Task GoToDeviceAsync(Guid deviceId);

    Task GoToDeviceAsync(Guid deviceId, int? channelIndex);

    Task GoToSettingsAsync(string? settingsTarget);

    Task GoToDevicesAsync(Guid? roomId);

    Task GoToLogicalDeviceAsync(Guid logicalDeviceId);

    Task GoToOnboardingAsync();

    Task GoToEcosystemsAsync();

    Task GoToTwoFactorChallengeAsync();

    Task GoToSecurityAsync();

    Task GoToBackupCodesLowAsync();

    Task GoToIntegrationActionsAsync();

    Task GoBackAsync();

    Task GoToBabyMonitorAsync();

    Task GoToBabyMonitorReadinessAsync();

    Task GoToBabyMonitorSettingsAsync();
}
