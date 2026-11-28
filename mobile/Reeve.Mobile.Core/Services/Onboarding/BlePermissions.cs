namespace Reeve.Mobile.Core.Services.Onboarding;

public static class BlePermissions
{
    private const string BluetoothScan = "android.permission.BLUETOOTH_SCAN";
    private const string BluetoothConnect = "android.permission.BLUETOOTH_CONNECT";
    private const string AccessFineLocation = "android.permission.ACCESS_FINE_LOCATION";
    private const string LegacyBluetooth = "android.permission.BLUETOOTH";
    private const string LegacyBluetoothAdmin = "android.permission.BLUETOOTH_ADMIN";

    public const int GranularBluetoothApiLevel = 31;

    public static IReadOnlyList<string> RequiredFor(int sdkInt) =>
        sdkInt >= GranularBluetoothApiLevel
            ? [BluetoothScan, BluetoothConnect, AccessFineLocation]
            : [LegacyBluetooth, LegacyBluetoothAdmin, AccessFineLocation];
}
