using Android.Content;
using Android.Net;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Platforms.Android;

public sealed class AndroidNetworkAvailability : INetworkAvailability
{
    public AndroidNetworkAvailability(Context context)
    {
        var connectivity = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager
            ?? throw new InvalidOperationException("This phone offers no connectivity service.");
        connectivity.RegisterDefaultNetworkCallback(new DefaultNetworkCallback(() => BecameAvailable?.Invoke()));
    }

    public event Action? BecameAvailable;

    private sealed class DefaultNetworkCallback(Action available) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => available();
    }
}
