using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class ExtraPoolsBootTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private const string PoolId = "boot-refusal-pool";

    public async ValueTask InitializeAsync() => await factory.ResetDatabaseAsync();

    public async ValueTask DisposeAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.RemoveRange(await db.PluginPools.Where(pool => pool.Id == PoolId).ToListAsync());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_clustered_host_whose_database_holds_a_pool_boots_and_serves()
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

        using var client = clustered.CreateClient();
        await clustered.Services.WaitUntilServingAsync();

        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_default_token_that_is_the_token_of_a_pool_fails_the_boot_naming_the_pool_and_never_the_token()
    {
        var shared = PoolTokens.Generate();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPools.Add(new PluginPool(PoolId, "Boot refusal", shared.Hash, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        using var launchless = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Plugins:Pools:Default:Launch", "None");
            builder.UseSetting("Plugins:Pools:Default:Token", shared.Raw);
        });

        var start = () => launchless.CreateClient();

        var failure = start.Should().Throw<Exception>().Which.ToString();
        failure.Should().Contain($"The pool '{PoolId}' has the token of Plugins:Pools:Default:Token")
            .And.NotContain(shared.Raw).And.NotContain(shared.Hash);
    }

    [Fact]
    public void A_heartbeat_whose_grace_does_not_outlast_the_mutex_validity_fails_the_boot_and_names_the_three_keys()
    {
        using var shortHeartbeat = factory.WithWebHostBuilder(builder => builder.UseSetting("Plugins:Pools:HeartbeatSeconds", "4"));

        var start = () => shortHeartbeat.CreateClient();

        var failure = start.Should().Throw<Exception>().Which.ToString();
        failure.Should().Contain("Plugins:Pools:HeartbeatSeconds").And.Contain("ClusterMutex:TimeToLive").And.Contain("Cluster:SafetyMargin");
    }
}
