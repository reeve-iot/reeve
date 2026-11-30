using AwesomeAssertions;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Domain.Tests;

public class LocationContractsTests
{
    [Fact]
    public void UpdateUserLocationRequest_defaults_DeviceName_to_null()
    {
        var request = new UpdateUserLocationRequest(
            54.0, 18.0, null, null, null, null, DateTimeOffset.UtcNow);

        request.DeviceName.Should().BeNull();
    }

    [Fact]
    public void UserLocationResponse_carries_the_owning_logical_device()
    {
        var deviceId = Guid.NewGuid();

        var response = new UserLocationResponse(
            Guid.NewGuid(), 54.0, 18.0, null, null, null, null,
            DateTimeOffset.UtcNow, DeviceKind.Phone, "abc123", deviceId, "Pixel 8");

        response.LogicalDeviceId.Should().Be(deviceId);
        response.DeviceLabel.Should().Be("Pixel 8");
    }
}
