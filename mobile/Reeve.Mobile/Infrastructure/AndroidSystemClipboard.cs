using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class AndroidSystemClipboard : ISystemClipboard
{
    public string? CurrentClipLabel
    {
        get
        {
#if ANDROID
            return Manager()?.PrimaryClipDescription?.Label;
#else
            return null;
#endif
        }
    }

    public void ClearPrimaryClip()
    {
#if ANDROID
        if (Manager() is not { } manager)
        {
            return;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            manager.ClearPrimaryClip();
            return;
        }

        manager.PrimaryClip = global::Android.Content.ClipData.NewPlainText(string.Empty, string.Empty);
#endif
    }

#if ANDROID
    private static global::Android.Content.ClipboardManager? Manager() =>
        Microsoft.Maui.ApplicationModel.Platform.AppContext.GetSystemService(
            global::Android.Content.Context.ClipboardService) as global::Android.Content.ClipboardManager;
#endif
}
