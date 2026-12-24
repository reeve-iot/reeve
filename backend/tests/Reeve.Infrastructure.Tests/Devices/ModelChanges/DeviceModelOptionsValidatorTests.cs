using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelOptionsValidatorTests
{
    [Fact]
    public void The_defaults_are_accepted()
    {
        new DeviceModelOptionsValidator().Validate(null, new DeviceModelOptions()).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_redescribe_call_without_time_is_rejected(int seconds)
    {
        var options = new DeviceModelOptions { RedescribeCallTimeout = TimeSpan.FromSeconds(seconds) };

        new DeviceModelOptionsValidator().Validate(null, options).Failed.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3651)]
    public void A_retention_out_of_range_is_rejected(int days)
    {
        var options = new DeviceModelOptions { EventRetention = TimeSpan.FromDays(days) };

        new DeviceModelOptionsValidator().Validate(null, options).Failed.Should().BeTrue();
    }
}
