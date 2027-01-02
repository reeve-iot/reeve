using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

internal sealed class TestEventDelivery : IEventContext
{
    private readonly List<Func<CancellationToken, Task>> actions = [];

    private TestEventDelivery(ReeveDbContext database) => Database = database;

    public ReeveDbContext Database { get; }

    public void AfterCommit(Func<CancellationToken, Task> action) => actions.Add(action);

    public static async Task DeliverAsync<TEvent>(ReeveDbContext db, IFollow<TEvent> follower, TEvent happened)
        where TEvent : class
    {
        db.ChangeTracker.Clear();
        var delivery = new TestEventDelivery(db);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await follower.HandleAsync(happened, delivery, CancellationToken.None);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        foreach (var action in delivery.actions)
        {
            await action(CancellationToken.None);
        }
    }

    public static async Task FollowInstanceRemovalAsync(ReeveDbContext db, Guid instanceId)
    {
        var removed = new PluginInstanceRemoved(instanceId);
        var clock = new SystemClock();
        var gate = GateTestKit.Gate(db, Substitute.For<IDeviceModelJobStore>(), Substitute.For<IDeviceModelJobSignal>());
        await DeliverAsync(db, new RemovedPluginInstanceDevices(gate, Substitute.For<IBusinessEvents>(),
            Substitute.For<IActiveSourceSwitches>(), clock), removed);
        await DeliverAsync(db, new RemovedPluginInstanceExposure(clock), removed);
        await DeliverAsync(db, new RemovedPluginInstanceSinks(clock), removed);
    }
}
