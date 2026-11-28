namespace Reeve.Mobile.Core.Abstractions;

public interface IQuickSettingsTileInstaller
{
    Task<bool> RequestAddOnceAsync();
}
