using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

internal sealed class RecordedEvents : IBusinessEvents
{
    private static readonly TimeSpan HangBound = TimeSpan.FromMinutes(1);
    private static readonly BusinessEventType[] Types = RegisteredTypes();

    private readonly System.Collections.Concurrent.ConcurrentQueue<DbContextOptions<ReeveDbContext>> stores = new();
    private readonly HashSet<Guid> own = [];
    private readonly HashSet<Guid> forgotten = [];
    private readonly Channel<BusinessEventEnvelope> sent = Channel.CreateUnbounded<BusinessEventEnvelope>();
    private readonly BusinessEventRaiser raiser;

    public RecordedEvents()
    {
        var publisher = Substitute.For<IBusinessEventPublisherGrain>();
        publisher.Publish(Arg.Any<BusinessEventEnvelope>()).Returns(call =>
        {
            sent.Writer.TryWrite(call.Arg<BusinessEventEnvelope>());
            return Task.CompletedTask;
        });
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.GetGrain<IBusinessEventPublisherGrain>(0).Returns(publisher);
        raiser = new BusinessEventRaiser(new BusinessEventRegistry(Types, []),
            new DirectBusinessEventSender(cluster, NullLogger<DirectBusinessEventSender>.Instance), TimeProvider.System);
    }

    public IReadOnlyList<T> Of<T>() => [.. All.OfType<T>()];

    public IReadOnlyList<object> All => [.. Stored().Where(row => !forgotten.Contains(row.Id)).Select(row => Read(row.Type, row.Payload))];

    public void Clear() => forgotten.UnionWith(Stored().Select(row => row.Id));

    public async Task<T> SentAsync<T>()
    {
        using var hang = new CancellationTokenSource(HangBound);
        var envelope = await sent.Reader.ReadAsync(hang.Token);
        return (T)Read(envelope.Type, envelope.Payload);
    }

    public void Raise<TEvent>(ReeveDbContext db, TEvent happened)
        where TEvent : class
    {
        stores.Enqueue((DbContextOptions<ReeveDbContext>)db.GetService<IDbContextOptions>());
        var before = Added(db);
        raiser.Raise(db, happened);
        own.UnionWith(Added(db).Except(before));
    }

    public Task DeliverAsync(ReeveDbContext db, DateTimeOffset now) => DeliverAsync(db, All, now);

    public static async Task DeliverAsync(ReeveDbContext db, IReadOnlyList<object> events, DateTimeOffset now)
    {
        foreach (var happened in events)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await (happened switch
            {
                FindingsChanged findings => Broken(db, now).SettleAsync(findings.DeviceIds, CancellationToken.None),
                AutomationHoldsChanged holds => Disabled(db, now).SettleAsync(holds.AutomationIds, holds.Resumed, CancellationToken.None),
                _ => Task.CompletedTask,
            });
            await transaction.CommitAsync();
        }
    }

    public static BrokenDependencyAlerts Broken(ReeveDbContext db, DateTimeOffset now) => new(db, new EfAlertRegistry(db), Clock(now));

    public static DisabledAutomationAlerts Disabled(ReeveDbContext db, DateTimeOffset now) => new(db, new EfAlertRegistry(db), Clock(now));

    private static Guid[] Added(ReeveDbContext db) =>
        [.. db.ChangeTracker.Entries<BusinessEventRow>().Where(entry => entry.State == EntityState.Added).Select(entry => entry.Entity.Id)];

    private BusinessEventRow[] Stored()
    {
        var rows = new Dictionary<Guid, BusinessEventRow>();
        foreach (var options in stores)
        {
            using var reader = new ReeveDbContext(options);
            foreach (var row in reader.Set<BusinessEventRow>().AsNoTracking().Where(row => own.Contains(row.Id)))
                rows[row.Id] = row;
        }

        return [.. rows.Values.OrderBy(row => row.RaisedAtUtc).ThenBy(row => row.Id)];
    }

    private static object Read(string name, string payload) =>
        typeof(BusinessEventRegistry).GetMethod(nameof(BusinessEventRegistry.Read))!
            .MakeGenericMethod(Types.Single(type => type.Name == name).Payload).Invoke(null, [payload])!;

    private static BusinessEventType[] RegisteredTypes()
    {
        var services = new ServiceCollection();
        services.AddBusinessEvent<FindingsChanged>("devices.findings-changed");
        services.AddBusinessEvent<AutomationHoldsChanged>("automations.holds-changed");
        services.AddBusinessEvent<DeviceRemoved>("devices.removed");
        services.AddHomeAlertFollowers();
        return [.. services.Select(service => service.ImplementationInstance).OfType<BusinessEventType>()];
    }

    private static ISystemClock Clock(DateTimeOffset now)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        return clock;
    }
}
