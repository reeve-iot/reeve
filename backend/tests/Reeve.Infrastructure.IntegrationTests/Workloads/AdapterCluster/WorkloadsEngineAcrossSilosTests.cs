using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.Engine;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.DependencyInjection;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.AdapterCluster;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadsEngineAcrossSilosTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private ReeveDbContext database = null!;
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        database = await TestDbContextFactory.CreateAsync();
        cluster = await BackendTestCluster.StartAsync(2, AddEngine);
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        await database.DisposeAsync();
    }

    [Fact]
    public async Task The_engine_leaves_a_killed_silo_and_runs_again_on_another_one()
    {
        await Spin.UntilAsync(() => cluster.Silos.Count(Runs) == 1, Generous, "the engine does not run on exactly one silo");
        var killed = cluster.Silos.Single(Runs);
        var killedRequests = RequestsOf(killed);

        await cluster.KillAsync(killed);

        IsHeard(killedRequests).Should().BeFalse();
        await cluster.EnsureRunningAsync<IWorkloadsEngineGrain>();
        await Spin.UntilAsync(() => cluster.Silos.Any(Runs), Generous, "the engine does not run again after its silo was killed");
    }

    private static bool Runs(ClusterSilo silo) => IsHeard(RequestsOf(silo));

    private static FakeClusterBus RequestsOf(ClusterSilo silo) => silo.Main.GetRequiredService<FakeClusterBus>();

    private static bool IsHeard(FakeClusterBus requests) => requests.HandlerCount(ClusterChannels.WorkloadReconcileRequest) > 0;

    private void AddEngine(IServiceCollection services)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workloads:EngineHosting:LeaderRetryInterval"] = "00:00:00.200",
        }).Build();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<FakeClusterBus>();
        services.AddSingleton<WorkloadsEngineSeat>();
        services.AddBackendSiloService<WorkloadsEngineSeat>();
        services.AddHomeSingleton<IWorkloadsEngineGrain>();
        var engine = services
            .AddReeveWorkloads(configuration, ports => ports
                .Use<IWorkloadClusterBus>(provider => provider.GetRequiredService<FakeClusterBus>(), ServiceLifetime.Singleton)
                .Use<IWorkloadLeaderElection>(provider => provider.GetRequiredService<WorkloadsEngineSeat>(), ServiceLifetime.Singleton))
            .AddEngine()
            .AddEntityFrameworkStores(options => options.UseNpgsql(database.Database.GetConnectionString()))
            .AddManualProvider();
        foreach (var missing in engine.FindMissingHostPorts())
        {
            services.AddSingleton(missing.Port, Substitute.For([missing.Port], []));
        }

        services.AddHostedService<EngineStart>();
    }

    private sealed class EngineStart(IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => services.RunReeveWorkloadsAsync(cancellationToken: CancellationToken.None);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
