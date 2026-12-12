using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class ManagedPoolsClusteredBootTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private const string PoolId = "managed-clustered-pool";

    public async ValueTask InitializeAsync() => await factory.ResetDatabaseAsync();

    public async ValueTask DisposeAsync() => await factory.ResetDatabaseAsync();

    [Fact]
    public async Task A_clustered_host_with_one_declared_pool_boots_and_writes_its_row()
    {
        var token = PoolTokens.Generate().Raw;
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
            builder.UseSetting("Workflow:Engine:ReplicaId", $"managed-pools-refusal-{Guid.NewGuid():N}");
            builder.UseSetting("Managed:Pools:Pools:0:Id", PoolId);
            builder.UseSetting("Managed:Pools:Pools:0:Name", "Declared pool");
            builder.UseSetting("Managed:Pools:Pools:0:Token", token);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IWorkloadOrchestratorSettingsService>();
                services.AddScoped(_ => settings);
            });
        });

        using var client = clustered.CreateClient();
        await clustered.Services.WaitUntilServingAsync();

        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPools.AsNoTracking().CountAsync(pool => pool.Id == PoolId))
            .Should().Be(1, "the declared pool's row is written");
    }
}
