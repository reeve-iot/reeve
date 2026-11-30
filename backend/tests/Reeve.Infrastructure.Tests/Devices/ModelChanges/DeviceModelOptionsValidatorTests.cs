using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelOptionsValidatorTests
{
    [Fact]
    public void Lease_shorter_than_redescribe_call_timeout_is_rejected()
    {
        var result = new DeviceModelOptionsValidator().Validate(null, new DeviceModelOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(10),
            RedescribeCallTimeout = TimeSpan.FromSeconds(11),
            LeaseRenewalInterval = TimeSpan.FromSeconds(2)
        });

        result.Failed.Should().BeTrue();
    }
}
