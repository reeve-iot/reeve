using System.Text.Json.Nodes;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Alerts;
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

    public EventFaults Faults { get; } = new();

    public HeldDelivery Held { get; } = new();

    public Stall Stall { get; } = new();

    public FakeTimeProvider Clock { get; private init; } = new(
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    public BackendTestCluster Cluster { get; private set; } = null!;

    public ClusterSilo Silo => Cluster.Silos[0];

    public static Task<BusinessEventsWorld> StartAsync() => StartAsync(1, fakeClock: false);

    public static Task<BusinessEventsWorld> StartOnFakeTimeAsync(int silos = 1) => StartAsync(silos, fakeClock: true);

    private static async Task<BusinessEventsWorld> StartAsync(int silos, bool fakeClock)
    {
        var world = new BusinessEventsWorld();
        world.Cluster = await BackendTestCluster.StartAsync(0, new SiloSetup
        {
            Services = world.ConfigureMain,
            Silo = silo =>
            {
                BusinessEventChannel.Add(silo);
                silo.AddIncomingGrainCallFilter(new RefusedWakes(world.Faults));
                silo.AddIncomingGrainCallFilter(new AfterDeliveries(world.Faults));
            },
            Clock = fakeClock ? world.Clock : null,
        });
        try
        {
            for (var index = 0; index < silos; index++)
            {
                await world.Cluster.AddSiloAsync();
            }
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

    public async Task ChangeAsync(IInterceptor also, Func<ReeveDbContext, IBusinessEvents, Task> change)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(Cluster.ConnectionString)
            .UseTimescaleDb()
            .AddInterceptors([.. Silo.Main.GetServices<IInterceptor>(), also])
            .Options;
        await using var db = new ReeveDbContext(options);
        await change(db, Silo.Main.GetRequiredService<IBusinessEvents>());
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

    public async Task<BusinessEventRow?> RowOfAsync<TEvent>(TEvent happened) => Find(await RowsAsync(), happened);

    public async Task<IReadOnlyList<string>> OpenAlertsAsync()
    {
        var open = await Silo.Main.GetRequiredService<IOpenAlertReader>().ListOpenAsync([StuckEventAlerts.KindCode]);
        return [.. open.Select(alert => alert.Message!).Order(StringComparer.Ordinal)];
    }

    public Task AttemptedAsync<TEvent>(TEvent happened, int attempts) =>
        AdvanceUntilAsync(rows => Find(rows, happened)?.Attempts >= attempts);

    public Task GoneAsync<TEvent>(TEvent happened) => AdvanceUntilAsync(rows => Find(rows, happened) is null);

    public static Task WaitUntilAsync(Func<Task<bool>> condition) => Spin.UntilAsync(condition, Generous);

    public Task SecondsPassUntilAsync(Func<bool> condition) =>
        Spin.UntilAsync(
            () =>
            {
                if (condition())
                {
                    return true;
                }

                Clock.Advance(TimeSpan.FromSeconds(1));
                return false;
            },
            Generous);

    public async Task DeliveredMeanwhileAsync(int number)
    {
        await RaiseAsync(new Noted(number));
        await WaitUntilAsync(async () => await RowOfAsync(new Noted(number)) is null);
    }

    public async Task<SiloAddress?> DispatcherAddressAsync()
    {
        var address = await Silo.Grains.GetGrain<IManagementGrain>(0)
            .GetActivationAddress(Silo.Grains.GetGrain<IBusinessEventDispatcher>(0));
        return Cluster.Silos.Any(silo => silo.Address.Equals(address)) ? address : null;
    }

    public Task PublishAsync<TItem>(TItem item)
        where TItem : notnull =>
        BusinessEventChannel.Writer<TItem>(Silo.Services).Publish(item);

    public ValueTask DisposeAsync() => Cluster.DisposeAsync();

    private static bool SameDocument(string stored, string written) =>
        JsonNode.DeepEquals(JsonNode.Parse(stored), JsonNode.Parse(written));

    private Task AdvanceUntilAsync(Func<IReadOnlyList<BusinessEventRow>, bool> reached) =>
        Spin.UntilAsync(
            async () =>
            {
                var rows = await RowsAsync();
                if (reached(rows))
                {
                    return true;
                }

                if (await DispatcherAddressAsync() is null)
                {
                    Clock.Advance(TimeSpan.FromMinutes(1));
                }
                else
                {
                    AdvanceToTheEarliestAttempt(rows);
                }

                return false;
            },
            Generous);

    private async Task<IReadOnlyList<BusinessEventRow>> RowsAsync()
    {
        await using var db = PlainContext(Cluster.ConnectionString);
        return await db.Set<BusinessEventRow>().AsNoTracking().ToListAsync();
    }

    private BusinessEventRow? Find<TEvent>(IReadOnlyList<BusinessEventRow> rows, TEvent happened)
    {
        var payload = BusinessEventRegistry.Write(happened);
        var type = Silo.Main.GetRequiredService<BusinessEventRegistry>().Of(typeof(TEvent)).Name;
        return rows.SingleOrDefault(row => row.Type == type && SameDocument(row.Payload, payload));
    }

    private void AdvanceToTheEarliestAttempt(IReadOnlyList<BusinessEventRow> rows)
    {
        var now = Clock.GetUtcNow();
        if (rows.Count > 0 && rows.All(row => row.NextAttemptAtUtc > now))
        {
            Clock.Advance(rows.Min(row => row.NextAttemptAtUtc)!.Value - now);
        }
    }

    private void ConfigureMain(IServiceCollection services)
    {
        services.AddLogging();
        services.AddSingleton(Recorder);
        services.AddSingleton(Faults);
        services.AddSingleton(Held);
        services.AddSingleton(Stall);
        services.AddSingleton<IInterceptor>(Faults.Commands);
        services.AddAlertStore();
        services.AddSingleton<IAlertRegistry>(provider =>
            new FaultyAlertRegistry(provider.GetRequiredService<CoalescingAlertRegistry>(), Faults));
        services.AddSingleton<IOpenAlertReader, EfOpenAlertReader>();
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
        services.AddBusinessEvent<Fragile>("tests.fragile");
        services.AddBusinessEvent<Split>("tests.split");
        services.AddBusinessEvent<Stalled>("tests.stalled");
        services.AddFollower<FirstDomainGrain, Stalled, StallsOnce>();
        services.AddFollower<FirstDomainGrain, Fragile, FirstBreaks>();
        services.AddFollower<SecondDomainGrain, Fragile, SecondBreaks>();
        services.AddFollower<FirstDomainGrain, Split, FirstRecords<Split>>();
        services.AddFollower<SecondDomainGrain, Split, HeldOnce>();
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
