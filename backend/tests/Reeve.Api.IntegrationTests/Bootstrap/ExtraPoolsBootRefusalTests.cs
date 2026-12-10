using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class ExtraPoolsBootRefusalTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private const string PoolId = "boot-refusal-pool";

    public async ValueTask InitializeAsync() => await factory.ResetDatabaseAsync();

    public async ValueTask DisposeAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await db.PluginPools.Where(pool => pool.Id == PoolId).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task A_clustered_host_whose_database_holds_a_pool_fails_its_boot_and_says_why()
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPools.Add(new PluginPool(PoolId, "Boot refusal", new string('a', 64), DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings { Provider = ManualProvider.Id },
            EffectiveProvider = ManualProvider.Id,
            AutoDetected = false,
            Providers = [],
        });
        using var clustered = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Coordination:Clustered", "true");
            builder.UseSetting("Workflow:Engine:ReplicaId", $"extra-pools-refusal-{Guid.NewGuid():N}");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IWorkloadOrchestratorSettingsService>();
                services.AddScoped(_ => settings);
            });
        });

        var start = () => clustered.CreateClient();

        start.Should().Throw<Exception>().Where(e => e.ToString().Contains($"has extra plugin pools ({PoolId})"));
    }
}
