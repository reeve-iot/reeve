using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

internal sealed class BusinessEventsWorld : IAsyncDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    public EventRecorder Recorder { get; } = new();

    public BackendTestCluster Cluster { get; private set; } = null!;

    public ClusterSilo Silo => Cluster.Silos[0];

    public static async Task<BusinessEventsWorld> StartAsync()
    {
        var world = new BusinessEventsWorld();
        world.Cluster = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            Services = world.ConfigureMain,
            Silo = BusinessEventChannel.Add,
        });
        try
        {
            await world.Cluster.AddSiloAsync();
        }
        catch
        {
            await world.Cluster.DisposeAsync();
            throw;
        }

        return world;
    }

    public static ReeveDbContext PlainContext(string connectionString) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).UseTimescaleDb().Options);

    public async Task ChangeAsync(Func<ReeveDbContext, IBusinessEvents, Task> change)
    {
        await using var scope = Silo.Main.CreateAsyncScope();
        await change(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            scope.ServiceProvider.GetRequiredService<IBusinessEvents>());
    }

    public Task RaiseAsync<TEvent>(params TEvent[] happened)
        where TEvent : class =>
        ChangeAsync(async (db, events) =>
        {
            foreach (var item in happened)
            {
                events.Raise(db, item);
            }

            await db.SaveChangesAsync();
        });

    public async Task<int> WaitingAsync()
    {
        await using var db = PlainContext(Cluster.ConnectionString);
        return await db.Set<BusinessEventRow>().CountAsync();
    }

    public async Task<int> ReceiptsAsync()
    {
        await using var db = PlainContext(Cluster.ConnectionString);
        return await db.Set<BusinessEventReceiptRow>().CountAsync();
    }

    public Task AllFinishedAsync() => Spin.UntilAsync(async () => await WaitingAsync() == 0, Generous);

    public Task PublishAsync<TItem>(TItem item)
        where TItem : notnull =>
        BusinessEventChannel.Writer<TItem>(Silo.Services).Publish(item);

    public ValueTask DisposeAsync() => Cluster.DisposeAsync();

    private void ConfigureMain(IServiceCollection services)
    {
        services.AddLogging();
        services.AddSingleton(Recorder);
        services.AddSingleton<IClusterBus>(new FakeClusterBus());
        services.AddSingleton<IChangeChannel, ChangeChannel>();
        services.AddChangeWatch();
        services.AddDbContext<ReeveDbContext>((provider, options) => options
            .UseNpgsql(Cluster.ConnectionString)
            .UseTimescaleDb()
            .AddInterceptors(provider.GetServices<IInterceptor>()));
        services.AddBusinessEvents();
        services.AddBusinessEvent<Noted>("tests.noted");
        services.AddBusinessEvent<Echoed>("tests.echoed");
        services.AddBusinessEvent<Unheard>("tests.unheard");
        services.AddBusinessEvent<Committed>("tests.committed");
        services.AddBusinessEvent<Seized>("tests.seized");
        services.AddDirectBusinessEvent<Glanced>("tests.glanced");
        services.AddFollower<FirstDomainGrain, Noted, FirstRecords<Noted>>();
        services.AddFollower<FirstDomainGrain, Noted, EchoesNoted>();
        services.AddFollower<SecondDomainGrain, Noted, SecondRecords<Noted>>();
        services.AddFollower<SecondDomainGrain, Echoed, SecondRecords<Echoed>>();
        services.AddFollower<FirstDomainGrain, Glanced, FirstRecords<Glanced>>();
        services.AddFollower<SecondDomainGrain, Glanced, SecondRecords<Glanced>>();
        services.AddFollower<FirstDomainGrain, Committed, CountsReceiptsAfterCommit>();
        services.AddFollower<FirstDomainGrain, Seized, CommitsByItself>();
    }
}
