using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelRedescribeJobStoreTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(3);

    private static EfDeviceModelJobStore Store(Reeve.Infrastructure.Persistence.ReeveDbContext db) =>
        new(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);

    private static Task<DeviceModelJob> Enqueue(EfDeviceModelJobStore store, Guid sourceId) =>
        store.EnqueueRedescribeAsync(sourceId, Guid.NewGuid(), "{}", Guid.NewGuid(), Deadline, CancellationToken.None);

    [Theory]
    [InlineData(DeviceModelJobStates.Queued)]
    [InlineData(DeviceModelJobStates.Running)]
    public async Task A_second_enqueue_for_a_source_returns_its_open_job(string openState)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var store = new EfDeviceModelJobStore(db, signal, TimeProvider.System);
        var sourceId = Guid.NewGuid();
        var first = await Enqueue(store, sourceId);
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state={openState} WHERE id={first.Id}");
        signal.ClearReceivedCalls();

        var second = await Enqueue(store, sourceId);

        second.Id.Should().Be(first.Id);
        signal.Received(1).Pulse();
        (await db.DeviceModelJobs.AsNoTracking().CountAsync(job => job.SourceId == sourceId)).Should().Be(1);
    }

    [Fact]
    public async Task Open_redescribes_of_different_sources_are_independent()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Store(db);

        var first = await Enqueue(store, Guid.NewGuid());
        var second = await Enqueue(store, Guid.NewGuid());

        second.Id.Should().NotBe(first.Id);
    }

    [Theory]
    [InlineData(DeviceModelJobStates.Done)]
    [InlineData(DeviceModelJobStates.Failed)]
    public async Task A_finished_redescribe_does_not_block_the_next_one(string terminalState)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = Store(db);
        var sourceId = Guid.NewGuid();
        var first = await Enqueue(store, sourceId);
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state={terminalState} WHERE id={first.Id}");

        var second = await Enqueue(store, sourceId);

        second.Id.Should().NotBe(first.Id);
        second.State.Should().Be(DeviceModelJobStates.Queued);
    }

    [Fact]
    public async Task An_enqueue_that_loses_the_race_returns_the_winners_job_and_leaves_one_row()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var setup = await TestDbContextFactory.CreateAsync(name);
        var sourceId = Guid.NewGuid();
        Guid winnerId = default;
        var interceptor = new InsertCompetitorBeforeFirstSave(async () =>
        {
            await using var rival = TestDbContextFactory.Create(name, ensureFresh: false);
            winnerId = (await Enqueue(Store(rival), sourceId)).Id;
        });
        await using var loser = TestDbContextFactory.Create(name, ensureFresh: false, interceptors: [interceptor]);

        var result = await Enqueue(Store(loser), sourceId);

        result.Id.Should().Be(winnerId);
        var next = async () => await loser.SaveChangesAsync();
        await next.Should().NotThrowAsync();
        (await setup.DeviceModelJobs.AsNoTracking().Where(job => job.SourceId == sourceId).Select(job => job.Id).ToListAsync())
            .Should().ContainSingle().Which.Should().Be(winnerId);
    }

    [Fact]
    public async Task Concurrent_enqueues_for_one_source_all_get_the_same_open_job_and_leave_one_row()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var setup = await TestDbContextFactory.CreateAsync(name);
        var sourceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();

        var jobs = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var db = TestDbContextFactory.Create(name, ensureFresh: false);
            return await Store(db).EnqueueRedescribeAsync(sourceId, deviceId, "{}", Guid.NewGuid(), Deadline, CancellationToken.None);
        })));

        jobs.Select(job => job.Id).Distinct().Should().ContainSingle();
        (await setup.DeviceModelJobs.AsNoTracking().CountAsync(job => job.SourceId == sourceId)).Should().Be(1);
    }

    [Fact]
    public async Task A_job_is_read_with_its_paired_revalidation_while_pending_and_once_done()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var eventId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var redescribe = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, Guid.NewGuid(), deviceId, "{}",
            Guid.NewGuid(), eventId, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(3));
        var revalidate = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, deviceId, "{}", null,
            eventId, null, DateTimeOffset.UtcNow);
        db.DeviceModelJobs.AddRange(redescribe, revalidate);
        await db.SaveChangesAsync();
        var store = Store(db);

        var pending = await store.ReadWithRevalidationAsync(redescribe.Id, CancellationToken.None);
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state='done' WHERE id={revalidate.Id}");
        var done = await store.ReadWithRevalidationAsync(redescribe.Id, CancellationToken.None);

        pending!.Job.Id.Should().Be(redescribe.Id);
        pending.RevalidationJob!.Id.Should().Be(revalidate.Id);
        pending.RevalidationJob.State.Should().Be(DeviceModelJobStates.Queued);
        done!.RevalidationJob!.State.Should().Be(DeviceModelJobStates.Done);
    }

    [Fact]
    public async Task A_job_without_a_model_event_or_without_a_paired_revalidation_reads_no_revalidation()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var unchanged = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, Guid.NewGuid(), Guid.NewGuid(), "{}",
            Guid.NewGuid(), null, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(3));
        var unpaired = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, Guid.NewGuid(), Guid.NewGuid(), "{}",
            Guid.NewGuid(), Guid.NewGuid(), [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(3));
        db.DeviceModelJobs.AddRange(unchanged, unpaired);
        await db.SaveChangesAsync();
        var store = Store(db);

        (await store.ReadWithRevalidationAsync(unchanged.Id, CancellationToken.None))!.RevalidationJob.Should().BeNull();
        (await store.ReadWithRevalidationAsync(unpaired.Id, CancellationToken.None))!.RevalidationJob.Should().BeNull();
        (await store.ReadWithRevalidationAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    private sealed class InsertCompetitorBeforeFirstSave(Func<Task> competitor) : SaveChangesInterceptor
    {
        private int fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref fired, 1) == 0) await competitor();
            return result;
        }
    }
}
