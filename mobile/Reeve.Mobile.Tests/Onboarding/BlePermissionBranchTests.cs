using AwesomeAssertions;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public class BlePermissionBranchTests
{
    private const string BluetoothScan = "android.permission.BLUETOOTH_SCAN";
    private const string BluetoothConnect = "android.permission.BLUETOOTH_CONNECT";
    private const string FineLocation = "android.permission.ACCESS_FINE_LOCATION";
    private const string LegacyBluetooth = "android.permission.BLUETOOTH";
    private const string LegacyBluetoothAdmin = "android.permission.BLUETOOTH_ADMIN";

    [Theory]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(34)]
    public void ApiLevel31Plus_RequestsGranularBluetooth_AndFineLocation_NotLegacyBluetooth(int sdkInt)
    {
        var perms = BlePermissions.RequiredFor(sdkInt);

        perms.Should().Contain(BluetoothScan);
        perms.Should().Contain(BluetoothConnect);
        perms.Should().Contain(FineLocation);

        perms.Should().NotContain(LegacyBluetooth);
        perms.Should().NotContain(LegacyBluetoothAdmin);
    }

    [Theory]
    [InlineData(24)]
    [InlineData(30)]
    public void ApiLevelPre31_RequestsLegacyBluetooth_AndFineLocation_NotGranular(int sdkInt)
    {
        var perms = BlePermissions.RequiredFor(sdkInt);

        perms.Should().Contain(LegacyBluetooth);
        perms.Should().Contain(LegacyBluetoothAdmin);
        perms.Should().Contain(FineLocation);

        perms.Should().NotContain(BluetoothScan);
        perms.Should().NotContain(BluetoothConnect);
    }

    [Fact]
    public void ApiLevel31Plus_ReturnsExactlyTheGranularTriple()
    {
        BlePermissions.RequiredFor(31)
            .Should().BeEquivalentTo(new[] { BluetoothScan, BluetoothConnect, FineLocation });
    }

    [Fact]
    public void ApiLevelPre31_ReturnsExactlyTheLegacyTriple()
    {
        BlePermissions.RequiredFor(30)
            .Should().BeEquivalentTo(new[] { LegacyBluetooth, LegacyBluetoothAdmin, FineLocation });
    }
}
