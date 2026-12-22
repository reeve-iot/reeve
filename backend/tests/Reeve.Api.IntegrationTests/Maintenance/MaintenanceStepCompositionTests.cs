using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Api.IntegrationTests.Maintenance;

[Collection("IntegrationTests")]
public sealed class MaintenanceStepCompositionTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task The_host_can_build_every_registered_step()
    {
        await using var scope = factory.Services.CreateAsyncScope();

        foreach (var definition in factory.Services.GetServices<MaintenanceStepDefinition>())
        {
            scope.ServiceProvider.GetRequiredService(definition.Step).Should().BeAssignableTo<IMaintenanceStep>(definition.Name);
        }

        factory.Services.GetServices<MaintenanceStepDefinition>().Should().Contain(definition => definition.Name == "idle-sign-ins");
    }
}
