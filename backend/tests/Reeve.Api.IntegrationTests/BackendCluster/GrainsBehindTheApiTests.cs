using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Api.IntegrationTests.BackendCluster;

[Collection("IntegrationTests")]
public sealed class GrainsBehindTheApiTests(ReeveApiFactory factory)
{
    [Fact]
    public async Task A_request_to_a_second_replica_reads_from_a_grain_what_the_first_replica_wrote()
    {
        var grain = $"note-{Guid.NewGuid():N}";
        await factory.Services.GetRequiredService<IBackendCluster>().Grains.GetGrain<IBackendProbeGrain>(grain).Write("written by the first");
        await using var second = ReplicaThatServesGrains();
        using var client = second.CreateClient();

        var read = await client.GetStringAsync($"{GrainReads.Path}?grain={grain}");

        read.Should().Be("written by the first");
        second.Services.GetRequiredService<IBackendReplicas>().Active.Select(replica => replica.ReplicaId).Should()
            .Contain(factory.Services.GetRequiredService<IBackendReplicas>().Self.ReplicaId);
    }

    private WebApplicationFactory<Program> ReplicaThatServesGrains() => factory.WithWebHostBuilder(builder =>
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, GrainReads>()));

    private sealed class GrainReads(IBackendCluster backend) : IStartupFilter
    {
        public const string Path = "/test-grain-reads";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Map(Path, branch => branch.Run(async context =>
                await context.Response.WriteAsync(
                    await backend.Grains.GetGrain<IBackendProbeGrain>(context.Request.Query["grain"].ToString()).Read() ?? string.Empty)));
            next(app);
        };
    }
}
