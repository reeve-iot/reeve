using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.DemoContent;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Tests.Plugins.DemoContent;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class DemoContentGrainAcrossSilosTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);
    private static readonly DemoContentTarget Target = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ManageFavorites: true);

    private readonly ScriptedSeeder seeder = new();

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup(Configure, BackendSilo.GrainAssemblies));

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Every_replica_reads_and_joins_the_run_that_another_replica_carries()
    {
        var first = Runs(cluster.Silos[0]);
        var second = Runs(cluster.Silos[1]);
        var started = await first.StartAsync(Target, CancellationToken.None);
        var call = await seeder.NextAsync();

        (await second.GetLatestAsync(CancellationToken.None)).Should().Be(started with { State = DemoContentSeedStates.Running });
        (await second.StartAsync(Target, CancellationToken.None)).RunId.Should().Be(started.RunId);

        call.Target.Should().Be(Target);
        call.Result.SetResult(DemoSeedResult.Seeded(4));
        var ended = await EndedAsync(second);
        ended.Should().Be(new DemoContentSeedStatusResponse(
            started.RunId, DemoContentSeedStates.Succeeded, "seeded", "Demo content is ready (4 devices).", 4));
        seeder.Waiting.Should().Be(0);
    }

    [Fact]
    public async Task A_run_whose_replica_stopped_reads_as_interrupted_on_the_other_replica_and_can_be_started_there()
    {
        var carrier = cluster.Silos[0];
        var survivor = Runs(cluster.Silos[1]);
        var started = await Runs(carrier).StartAsync(Target, CancellationToken.None);
        await seeder.NextAsync();

        await cluster.StopUngracefullyAsync(carrier);

        var ended = await EndedAsync(survivor);
        ended.RunId.Should().Be(started.RunId);
        ended.State.Should().Be(DemoContentSeedStates.Failed);
        ended.Detail.Should().Be("The run was interrupted by a restart. Start it again.");
        var again = await survivor.StartAsync(Target, CancellationToken.None);
        again.RunId.Should().NotBe(started.RunId);
        (await seeder.NextAsync()).Result.SetResult(DemoSeedResult.Seeded(1));
        (await EndedAsync(survivor)).State.Should().Be(DemoContentSeedStates.Succeeded);
    }

    private static DemoContentSeedRuns Runs(ClusterSilo silo) =>
        new(silo.Main.GetRequiredService<IBackendCluster>(), TimeProvider.System);

    private static async Task<DemoContentSeedStatusResponse> EndedAsync(DemoContentSeedRuns runs)
    {
        DemoContentSeedStatusResponse? latest = null;
        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    latest = await runs.GetLatestAsync(CancellationToken.None);
                    return latest.State is DemoContentSeedStates.Succeeded or DemoContentSeedStates.Failed;
                }
                catch (Exception)
                {
                    return false;
                }
            },
            Generous,
            "the run did not end");
        return latest!;
    }

    private void Configure(IServiceCollection services, string siloName)
    {
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.AddSingleton<IDemoContentSeeder>(seeder);
        services.AddSingleton(Substitute.For<IAuditWriter>());
        services.AddScoped<DemoContentRunner>();
    }
}
