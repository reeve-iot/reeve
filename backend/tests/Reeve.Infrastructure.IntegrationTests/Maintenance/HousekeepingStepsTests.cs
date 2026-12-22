using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.ClusterCapture;
using Reeve.Infrastructure.Maintenance;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Maintenance;

[Collection("InfrastructureIntegration")]
public sealed class HousekeepingStepsTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    [Theory]
    [InlineData("workload-orphans")]
    [InlineData("storage-class-seed")]
    [InlineData("blueprint-validation")]
    [InlineData("discovery-clean-up")]
    [InlineData("audit-retention")]
    [InlineData("blocked-egress-retention")]
    public async Task The_registered_step_runs_against_the_real_services_and_is_done(string name)
    {
        var definition = world.Services.GetServices<MaintenanceStepDefinition>().Single(step => step.Name == name);
        await using var scope = world.Scope();
        var step = (IMaintenanceStep)scope.ServiceProvider.GetRequiredService(definition.Step);

        (await step.RunAsync(CancellationToken.None)).Should().BeOfType<StepOutcome.Done>();
    }
}
