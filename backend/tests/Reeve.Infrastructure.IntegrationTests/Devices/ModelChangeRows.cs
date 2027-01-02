using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.Scenes;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

internal sealed class ModelChangeRows : IBusinessEvents
{
    private const string Name = "devices.model-changed";

    public void Raise<TEvent>(ReeveDbContext db, TEvent happened)
        where TEvent : class
    {
        if (happened is not DeviceModelChanged) return;
        db.Set<BusinessEventRow>().Add(new BusinessEventRow
        {
            Id = Guid.CreateVersion7(),
            Type = Name,
            Payload = BusinessEventRegistry.Write(happened),
            RaisedAtUtc = DateTimeOffset.UtcNow,
        });
    }

    public static async Task<IReadOnlyList<DeviceModelChanged>> OfAsync(ReeveDbContext db, Guid? deviceId = null)
    {
        var rows = await db.Set<BusinessEventRow>().AsNoTracking().Where(row => row.Type == Name)
            .OrderBy(row => row.Id).Select(row => row.Payload).ToListAsync();
        return [.. rows.Select(BusinessEventRegistry.Read<DeviceModelChanged>).Where(happened => deviceId is null || happened.DeviceId == deviceId)];
    }

    public static async Task DeliverAsync(Func<ReeveDbContext> open, DateTimeOffset now)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        var events = new RecordedEvents();
        await using var pending = open();
        var rows = await pending.Set<BusinessEventRow>().Where(row => row.Type == Name).OrderBy(row => row.Id).ToListAsync();
        foreach (var row in rows)
        {
            var happened = BusinessEventRegistry.Read<DeviceModelChanged>(row.Payload);
            foreach (var follower in Followers)
            {
                await using var db = open();
                await using var transaction = await db.Database.BeginTransactionAsync();
                await follower(db, events, clock).HandleAsync(happened, new Delivery(db), CancellationToken.None);
                await transaction.CommitAsync();
            }

            pending.Set<BusinessEventRow>().Remove(row);
        }

        await pending.SaveChangesAsync();
    }

    private static readonly Func<ReeveDbContext, IBusinessEvents, ISystemClock, IFollow<DeviceModelChanged>>[] Followers =
    [
        (db, events, clock) => new AutomationModelFindings(db.WorkflowStore(), events, clock, NullLogger<AutomationModelFindings>.Instance),
        (_, events, clock) => new SceneModelFindings(events, clock, NullLogger<SceneModelFindings>.Instance),
        (_, events, clock) => new MeterModelFindings(events, clock, NullLogger<MeterModelFindings>.Instance),
        (_, events, clock) => new BabyMonitorModelFindings(events, clock, NullLogger<BabyMonitorModelFindings>.Instance),
    ];

    private sealed class Delivery(ReeveDbContext database) : IEventContext
    {
        public ReeveDbContext Database => database;

        public void AfterCommit(Func<CancellationToken, Task> action) =>
            throw new NotSupportedException("A model change follower has nothing to run after its commit.");
    }
}
