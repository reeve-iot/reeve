using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class WorkloadGatewayInstallFenceOptionsTests
{
    private static readonly WorkloadGatewayOptionsValidator Validator = new();

    [Fact]
    public void The_stock_deployment_fences_for_longer_than_it_evacuates()
    {
        var options = new WorkloadGatewayOptions();

        options.InstallFenceMaxHold.Should().BeGreaterThan(options.InstallEvacuationTimeout);
        Validator.Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(600, 60)]
    [InlineData(15, 15)]
    public void A_configuration_whose_fence_cannot_outlast_its_evacuation_refuses_to_boot(
        int evacuationSeconds, int maxHoldSeconds)
    {
        var options = new WorkloadGatewayOptions
        {
            InstallEvacuationTimeoutSeconds = evacuationSeconds,
            InstallFenceMaxHoldSeconds = maxHoldSeconds,
        };

        var result = Validator.Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("InstallFenceMaxHoldSeconds");
    }
}
