using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Plugins.Workloads;

namespace Reeve.Api.IntegrationTests.Maintenance;

[Collection("IntegrationTests")]
public sealed class MaintenanceStepCompositionTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task The_host_can_build_every_step()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var steps = typeof(IMaintenanceStep).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(IMaintenanceStep)))
            .Except([typeof(WorkloadOrphansStep)]);

        foreach (var step in steps)
        {
            scope.ServiceProvider.GetRequiredService(step).Should().BeAssignableTo<IMaintenanceStep>(step.Name);
        }
    }
}
