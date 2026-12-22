using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.HealthAlerts;

namespace Reeve.Api.IntegrationTests.Alerts;

[Collection("IntegrationTests")]
public sealed class HealthAlertChecksTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task Every_check_of_the_health_pass_runs_in_the_real_host()
    {
        await factory.ResetDatabaseAsync();
        var checks = factory.Services.GetServices<HealthAlertCheckRegistration>().ToList();

        foreach (var registration in checks)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await ((IHealthAlertCheck)scope.ServiceProvider.GetRequiredService(registration.Check)).RunAsync(CancellationToken.None);
        }

        checks.Should().NotBeEmpty();
        var work = await factory.Services.GetRequiredService<IBackendCluster>().Grains.GetGrain<IHealthAlertsGrain>(0).Report();
        work.Should().ContainSingle().Which.LastError.Should().BeNull();
    }
}
