using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Maintenance;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Maintenance;

[Collection("InfrastructureIntegration")]
public sealed class DeviceStepsTests(MaintenanceStepWorld world) : IClassFixture<MaintenanceStepWorld>
{
    [Theory]
    [InlineData("command-clean-up")]
    [InlineData("onboarding-sessions")]
    [InlineData("onboarding-purge")]
    [InlineData("device-model-jobs")]
    [InlineData("device-redescribe")]
    [InlineData("device-model-retention")]
    [InlineData("device-follow-ups")]
    [InlineData("device-history-orphans")]
    [InlineData("media-paths")]
    public async Task The_registered_step_runs_against_the_real_services_and_is_done(string name)
    {
        var definition = world.Services.GetServices<MaintenanceStepDefinition>().Single(step => step.Name == name);
        await using var scope = world.Scope();
        var step = (IMaintenanceStep)scope.ServiceProvider.GetRequiredService(definition.Step);

        (await step.RunAsync(CancellationToken.None)).Should().BeOfType<StepOutcome.Done>();
    }

    [Fact]
    public void The_device_follow_ups_wait_to_be_asked()
    {
        var definition = world.Services.GetServices<MaintenanceStepDefinition>()
            .Single(step => step.Name == DeviceFollowUpsStep.Name);

        definition.Period.Should().BeNull();
    }
}
