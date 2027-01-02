using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;

internal sealed class RecordedEvents : IBusinessEvents
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<object> raised = new();

    public IReadOnlyList<T> Of<T>() => [.. raised.OfType<T>()];

    public IReadOnlyList<object> All => [.. raised];

    public void Clear() => raised.Clear();

    public void Raise<TEvent>(ReeveDbContext db, TEvent happened)
        where TEvent : class => raised.Enqueue(happened);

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

    private static ISystemClock Clock(DateTimeOffset now)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        return clock;
    }
}
