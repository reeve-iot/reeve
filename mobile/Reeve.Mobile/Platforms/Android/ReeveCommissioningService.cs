using System.Globalization;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Gms.Home.Matter.Commissioning;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Platforms.Android;

[Service(Name = "dev.reeve_iot.mobile.ReeveCommissioningService", Exported = true)]
[IntentFilter(new[] { "com.google.android.gms.home.COMMISSIONING_SERVICE" })]
public sealed class ReeveCommissioningService : Service, ICommissioningServiceCallback
{
    private const int GenericCommissioningError = 0;

    private ICommissioningService? commissioningDelegate;

    public override void OnCreate()
    {
        base.OnCreate();

        commissioningDelegate = new CommissioningServiceBuilder(this)
            .SetCallback(this)
            .Build();
    }

    public override IBinder? OnBind(Intent? intent) => commissioningDelegate?.AsBinder();

    public void OnCommissioningRequested(CommissioningRequestMetadata metadata)
    {
        try
        {
            var location = metadata.NetworkLocation;
            var descriptor = metadata.DeviceDescriptor;

            var mapped = new CommissioningMetadata(
                IpAddress: location?.FormattedIpAddress ?? string.Empty,
                Port: location?.Port ?? 0,
                Passcode: metadata.Passcode.ToString(CultureInfo.InvariantCulture),
                VendorId: descriptor?.VendorId ?? 0,
                ProductId: descriptor?.ProductId ?? 0,
#pragma warning disable CS0618 // Play services marks DeviceDescriptor.DeviceType deprecated with no replacement; the host still takes it as an onboarding hint.
                DeviceType: descriptor?.DeviceType ?? 0);
#pragma warning restore CS0618

            if (!CommissioningCoordinator.TryComplete(mapped))
            {
                commissioningDelegate?.SendCommissioningError(GenericCommissioningError);
                return;
            }

            commissioningDelegate?.SendCommissioningComplete(new CommissioningCompleteMetadata.Builder().Build());
        }
        catch (Exception ex)
        {
            CommissioningCoordinator.TryFail(ex);
            commissioningDelegate?.SendCommissioningError(GenericCommissioningError);
        }
    }
}
