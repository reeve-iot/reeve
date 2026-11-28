using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Pages;

public partial class SecurityPage : ContentPage
{
    private readonly SecurityViewModel viewModel;

    public SecurityPage(SecurityViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = this.viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SetSecureWindow(true);
        await viewModel.InitializeAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        SetSecureWindow(false);
    }

    private async void OnCopyBackupCodesTapped(object? sender, TappedEventArgs e)
    {
        await CopySensitiveAsync(viewModel.BackupCodesText);
    }

    private async void OnCopyPasskeyBackupCodesTapped(object? sender, TappedEventArgs e)
    {
        await CopySensitiveAsync(viewModel.PasskeyBackupCodesText);
    }

    private async void OnCopySecretTapped(object? sender, TappedEventArgs e)
    {
        await CopySensitiveAsync(viewModel.Secret);
    }

    private async Task CopySensitiveAsync(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            if (!TrySetSensitiveClip(value))
            {
                await Clipboard.Default.SetTextAsync(value);
            }
        }
        catch (Exception)
        {
            viewModel.NoteClipboardFailure();
        }
    }

    private static bool TrySetSensitiveClip(string value)
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            return false;
        }

        if (Microsoft.Maui.ApplicationModel.Platform.AppContext.GetSystemService(
                global::Android.Content.Context.ClipboardService) is not global::Android.Content.ClipboardManager manager)
        {
            return false;
        }

        var clip = global::Android.Content.ClipData.NewPlainText(
            Reeve.Mobile.Core.Android.SensitiveClipScrub.TwoFactorClipLabel, value);
        if (clip?.Description is not { } description)
        {
            return false;
        }

        var extras = new global::Android.OS.PersistableBundle();
        extras.PutBoolean(global::Android.Content.ClipDescription.ExtraIsSensitive, true);
        description.Extras = extras;
        manager.PrimaryClip = clip;
        return true;
#else
        _ = value;
        return false;
#endif
    }

    private static void SetSecureWindow(bool secure)
    {
#if ANDROID
        var window = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity?.Window;
        if (window is null)
        {
            return;
        }

        if (secure)
        {
            window.AddFlags(global::Android.Views.WindowManagerFlags.Secure);
        }
        else
        {
            window.ClearFlags(global::Android.Views.WindowManagerFlags.Secure);
        }
#endif
    }
}
