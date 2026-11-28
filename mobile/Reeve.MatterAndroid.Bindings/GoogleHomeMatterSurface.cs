using Android.Gms.Home.Matter.Commissioning;
using Android.Gms.Home.Matter.Common;

namespace Reeve.MatterAndroid.Bindings;

public static class GoogleHomeMatterSurface
{
    public static readonly IReadOnlyList<System.Type> RequiredTypes =
    [
        typeof(global::Android.Gms.Home.Matter.Matter),

        typeof(ICommissioningClient),
        typeof(CommissioningRequest),

        typeof(CommissioningRequestMetadata),
        typeof(ICommissioningService),
        typeof(ICommissioningServiceCallback),
        typeof(CommissioningCompleteMetadata),

        typeof(NetworkLocation),
    ];
}
