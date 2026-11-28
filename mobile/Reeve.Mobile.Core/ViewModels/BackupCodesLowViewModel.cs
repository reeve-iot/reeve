using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.ViewModels;

public sealed partial class BackupCodesLowViewModel(IAppNavigator navigator) : ObservableObject
{
    public const string Eyebrow = "Account recovery";

    public const string Headline = "Your backup codes are running low";

    public const string Explanation =
        "Backup codes are what get you back in when your authenticator is not available. Run out of them and "
        + "lose that device, and only an administrator can restore access to this account. Generating a new set "
        + "takes a minute and replaces every code you have now.";

    public const string RegenerateActionLabel = "Generate new codes";

    public const string LaterActionLabel = "Later";

    [RelayCommand]
    private async Task RegenerateAsync()
    {
        await navigator.GoBackAsync();
        await navigator.GoToSecurityAsync();
    }

    [RelayCommand]
    private Task Later() => navigator.GoBackAsync();
}
