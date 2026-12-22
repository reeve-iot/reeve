using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.ClusterCapture;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Secrets;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Secrets;

[Collection("InfrastructureIntegration")]
public sealed class SecretReferencesStepTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    [Fact]
    public async Task The_registered_step_asks_its_own_replica_and_records_the_scan()
    {
        var definition = world.Services.GetServices<MaintenanceStepDefinition>().Single(step => step.Name == SecretReferencesStep.Name);
        await using var scope = world.Scope();
        var step = (IMaintenanceStep)scope.ServiceProvider.GetRequiredService(definition.Step);

        (await step.RunAsync(CancellationToken.None)).Should().Be(new StepOutcome.Done());

        world.Services.GetRequiredService<SecretDiagnosticsSnapshot>().UnresolvedReferenceCount.Should().Be(0);
    }
}
