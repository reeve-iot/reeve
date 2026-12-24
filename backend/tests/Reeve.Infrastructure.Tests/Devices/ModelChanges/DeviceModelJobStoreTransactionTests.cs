using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelJobStoreTransactionTests
{
    [Fact]
    public async Task Transactional_event_enqueue_stages_the_row_without_asking_for_a_run_before_commit()
    {
        var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=unused;Database=unused;Username=unused;Password=unused").Options);
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var store = new EfDeviceModelJobStore(db, signal, TimeProvider.System);
        var deviceId = Guid.NewGuid();
        var eventId = Guid.NewGuid();

        await store.EnqueueRevalidateInTransactionAsync(deviceId, eventId, null, CancellationToken.None);

        db.ChangeTracker.Entries<DeviceModelJob>().Should().ContainSingle(entry =>
            entry.Entity.DeviceId == deviceId && entry.Entity.ModelEventId == eventId);
        signal.DidNotReceive().Pulse();
    }
}
