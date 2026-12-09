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
public sealed class ManagedPoolsClusteredBootRefusalTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private const string PoolId = "managed-clustered-pool";

    public async ValueTask InitializeAsync() => await factory.ResetDatabaseAsync();

    public async ValueTask DisposeAsync() => await factory.ResetDatabaseAsync();

    [Fact]
    public async Task A_clustered_host_with_one_declared_pool_does_not_start_and_the_text_names_Managed_Pools()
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

        var start = () => clustered.CreateClient();

        var refusal = start.Should().Throw<Exception>().Which.ToString();
        refusal.Contains(token, StringComparison.Ordinal).Should().BeFalse("a refusal never carries a token");
        refusal.Should().Contain("Managed:Pools is invalid").And.Contain("Coordination:Clustered");
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPools.AsNoTracking().CountAsync(pool => pool.Id == PoolId))
            .Should().Be(0, "the section is refused before the migrations and any write");
    }
}
