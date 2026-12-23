using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class StorageSwitchOnAClusterTests : IAsyncLifetime
{
    private const string OtherStep = "other-step";

    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private static readonly string[] Keys = ["one", "two", "three"];

    private readonly string fsRoot = Directory.CreateTempSubdirectory("storage-switch-cluster-").FullName;

    private ReeveDbContext database = null!;
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        database = await TestDbContextFactory.CreateAsync();
        cluster = await BackendTestCluster.StartAsync(
            3, new SiloSetup { Services = ConfigureMain, GrainAssemblies = BackendSilo.GrainAssemblies });
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        await database.DisposeAsync();
        Directory.Delete(fsRoot, recursive: true);
    }

    [Fact]
    public async Task A_switch_whose_replica_dies_in_the_middle_of_the_copy_ends_on_another_one_with_an_exact_copy()
    {
        var replicas = cluster.Silos.ToDictionary(silo => silo, silo => ObjectStorageReplica.Of(silo.Main, silo.Name));
        var first = replicas[cluster.Silos[0]];
        foreach (var key in Keys)
        {
            await first.PutAsync(key, Content(key));
        }

        await first.WriteFsDirectlyAsync("left-over", Content("left-over"));
        foreach (var replica in replicas.Values)
        {
            replica.Hold.ArmReads(passing: 1);
        }

        var id = await first.StartSwitchAsync("fs");
        var entered = replicas.ToDictionary(pair => pair.Value.Hold.Entered, pair => pair.Key);
        var owner = entered[await Task.WhenAny(entered.Keys).WaitAsync(Generous)];
        (await first.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Copying);
        replicas.Remove(owner);
        foreach (var replica in replicas.Values)
        {
            replica.Hold.Release();
        }

        await cluster.KillAsync(owner);

        var survivor = replicas[cluster.Silos[0]];
        await Spin.UntilAsync(
            async () => await StepsRunAsync(cluster.Silos[0]) && await survivor.StatusAsync(id) == ObjectStorageMigrationStatus.Done,
            Generous,
            "the switch did not end on another replica");
        (await survivor.Fs.EnumerateAsync().Select(entry => entry.Key).ToListAsync()).Should().BeEquivalentTo(Keys);
        foreach (var replica in replicas.Values)
        {
            await replica.States.ReloadAsync(CancellationToken.None);
            (await replica.GetBackendStateAsync()).ActiveBackend.Should().Be("fs");
            foreach (var key in Keys)
            {
                (await replica.GetAsync(key)).Should().Equal(Content(key));
            }
        }
    }

    private static byte[] Content(string key) => System.Text.Encoding.UTF8.GetBytes("content of " + key);

    private static async Task<bool> StepsRunAsync(ClusterSilo silo)
    {
        try
        {
            var maintenance = silo.Grains.GetGrain<IMaintenanceGrain>(0);
            await maintenance.EnsureRunning();
            return (await maintenance.GetStatusAsync()).All(step => step.LastSuccess is not null);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void ConfigureMain(IServiceCollection services)
    {
        services.AddLogging();
        services.AddClusterBus();
        ObjectStorageReplica.AddStorage(services, database.Database.GetConnectionString()!, fsRoot, new ObjectStorageHold());
        services.AddSingleton<ObjectStorageStateCache>();
        services.AddSingleton<ObjectStorageStateFollower>();
        services.AddSingleton(provider =>
            ActivatorUtilities.CreateInstance<ObjectStorageMigrationEngine>(provider, new StorageSwitchTime()));
        services.AddReplicaRequestHandler<PrepareStorageSwitchHandler, PrepareStorageSwitch, StorageSwitchReadiness>();
        services.AddSingleton(Substitute.For<IAlertRegistry>());
        services.AddSingleton(Substitute.For<IOpenAlertReader>());
        services.AddScoped<MaintenanceStepAlert>();
        services.AddMaintenanceStep<StorageSwitchStep>(StorageSwitchStep.Name, TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
        services.AddMaintenanceStep<EmptyStep>(OtherStep, TimeSpan.FromHours(1));
    }

    private sealed class EmptyStep : IMaintenanceStep
    {
        public Task<StepOutcome> RunAsync(CancellationToken stop) => Task.FromResult<StepOutcome>(new StepOutcome.Done());
    }
}
