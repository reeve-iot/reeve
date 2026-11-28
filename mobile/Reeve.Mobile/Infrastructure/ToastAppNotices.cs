using CommunityToolkit.Maui.Alerts;
using CommunityToolkit.Maui.Core;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class ToastAppNotices : IAppNotices
{
    public void Post(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                _ = Toast.Make(message, ToastDuration.Long).Show();
            }
            catch (Exception)
            {
            }
        });
    }
}
