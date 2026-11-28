using System.Linq;
using Android.Content;
using Android.Gms.Common;
using Android.Gms.Extensions;
using Android.Gms.Home.Matter.Commissioning;
using Android.OS;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Platforms.Android;

public sealed class AndroidCommissioningBoundary : ICommissioningBoundary
{
    internal const int CommissioningRequestCode = 0x0C0D;

    public async Task<CommissioningMetadata> CommissionAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var activity = Platform.CurrentActivity
            ?? throw new CommissioningUnavailableException(
                "Open the Reeve app to the foreground and try adding the device again.");

        var availability = GoogleApiAvailability.Instance.IsGooglePlayServicesAvailable(activity);
        if (availability != ConnectionResult.Success)
        {
            throw new CommissioningUnavailableException(
                "Adding a device needs an up-to-date Google Play services on this phone. "
                + "Update Google Play services from the Play Store, then try again.");
        }

        await EnsurePermissionsAsync();

        var pending = CommissioningCoordinator.BeginSession(ct);
        try
        {
            var serviceComponent = new ComponentName(
                activity,
                Java.Lang.Class.FromType(typeof(ReeveCommissioningService)));

            var request = CommissioningRequest.Builder()
                .SetCommissioningService(serviceComponent)
                .Build();

            var client = global::Android.Gms.Home.Matter.Matter.GetCommissioningClient(activity);

            IntentSender? sender;
            try
            {
                sender = await client.CommissionDevice(request).AsAsync<IntentSender>();
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new CommissioningUnavailableException(
                    "This phone is still finishing its own setup for adding devices (it may need to download a "
                    + "Google component). Please try again in a few minutes.");
            }

            if (sender is null)
            {
                throw new CommissioningUnavailableException(
                    "Couldn't start device setup on this phone. Please try again.");
            }

            activity.StartIntentSenderForResult(sender, CommissioningRequestCode, null, 0, 0, 0);
        }
        catch (Exception ex)
        {
            CommissioningCoordinator.TryFail(ex);
            throw;
        }

        return await pending;
    }

    private static async Task EnsurePermissionsAsync()
    {
        var status = await Permissions.CheckStatusAsync<BleCommissioningPermission>();
        if (status != PermissionStatus.Granted)
        {
            status = await Permissions.RequestAsync<BleCommissioningPermission>();
        }

        if (status != PermissionStatus.Granted)
        {
            throw new CommissioningUnavailableException(
                "Reeve needs Bluetooth and Location access to find and set up nearby devices. "
                + "Please grant Bluetooth and Location in Settings, then try again.");
        }
    }

    private sealed class BleCommissioningPermission : Permissions.BasePlatformPermission
    {
        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            BlePermissions.RequiredFor((int)Build.VERSION.SdkInt)
                .Select(permission => (permission, true))
                .ToArray();
    }
}

internal static class CommissioningCoordinator
{
    private static readonly object Gate = new();
    private static TaskCompletionSource<CommissioningMetadata>? pending;
    private static CancellationTokenRegistration cancellationRegistration;

    public static Task<CommissioningMetadata> BeginSession(CancellationToken ct)
    {
        lock (Gate)
        {
            pending?.TrySetCanceled();

            cancellationRegistration.Unregister();

            var tcs = new TaskCompletionSource<CommissioningMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = tcs;
            cancellationRegistration = ct.Register(() =>
            {
                lock (Gate)
                {
                    if (ReferenceEquals(pending, tcs) && tcs.TrySetCanceled(ct))
                    {
                        ClearLocked();
                    }
                }
            });
            return tcs.Task;
        }
    }

    public static bool TryComplete(CommissioningMetadata metadata)
    {
        lock (Gate)
        {
            if (pending is null || !pending.TrySetResult(metadata))
            {
                return false;
            }

            ClearLocked();
            return true;
        }
    }

    public static bool TrySettleFromActivityResult(int requestCode, global::Android.App.Result resultCode)
    {
        if (requestCode != AndroidCommissioningBoundary.CommissioningRequestCode)
        {
            return false;
        }

        TryFail(resultCode == global::Android.App.Result.Canceled
            ? new System.OperationCanceledException("Device setup was cancelled on the phone.")
            : new CommissioningUnavailableException("Device setup didn't finish on this phone. Please try again."));
        return true;
    }

    public static void TryFail(Exception ex)
    {
        lock (Gate)
        {
            if (pending is null)
            {
                return;
            }

            var settled = ex is System.OperationCanceledException
                ? pending.TrySetCanceled()
                : pending.TrySetException(ex);

            if (settled)
            {
                ClearLocked();
            }
        }
    }

    private static void ClearLocked()
    {
        pending = null;

        cancellationRegistration.Unregister();
        cancellationRegistration = default;
    }
}
