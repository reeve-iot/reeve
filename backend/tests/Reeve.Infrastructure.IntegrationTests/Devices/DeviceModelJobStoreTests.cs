using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelJobStoreTests
{
    [Fact]
    public async Task Concurrent_claim_skips_the_row_held_by_the_first_transaction()
    {
        var name = Guid.NewGuid().ToString("N");
        await using (var setup = await TestDbContextFactory.CreateAsync(name))
        {
            setup.DeviceModelJobs.Add(Job());
            await setup.SaveChangesAsync();
        }
        var barrier = new ClaimReaderBarrier();
        await using var firstDb = TestDbContextFactory.Create(name, ensureFresh: false, interceptors: [barrier]);
        await using var secondDb = await TestDbContextFactory.CreateAsync(name, ensureFresh: false);
        await using var firstTransaction = await firstDb.Database.BeginTransactionAsync();
        await using var secondTransaction = await secondDb.Database.BeginTransactionAsync();
        try
        {
            var firstTask = new EfDeviceModelJobStore(firstDb, new DeviceModelJobSignal(), TimeProvider.System).TryClaimAsync("one",
                TimeSpan.FromMinutes(1), CancellationToken.None);
            await barrier.FirstCommandExecuted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await new EfDeviceModelJobStore(secondDb, new DeviceModelJobSignal(), TimeProvider.System).TryClaimAsync("two",
                TimeSpan.FromMinutes(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            second.Should().BeNull();
            barrier.ReleaseFirst.TrySetResult();
            (await firstTask).Should().NotBeNull();
        }
        finally { barrier.ReleaseFirst.TrySetResult(); }
    }

    [Fact]
    public async Task Expired_lease_is_reclaimed_using_database_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        (await store.TryClaimAsync("first", TimeSpan.FromSeconds(1), CancellationToken.None)).Should().NotBeNull();
        await db.Database.ExecuteSqlRawAsync("UPDATE core.device_model_jobs SET lease_until = now() - interval '1 second'");
        var reclaimed = await store.TryClaimAsync("second", TimeSpan.FromMinutes(1), CancellationToken.None);
        reclaimed.Should().NotBeNull();
        reclaimed!.ClaimedBy.Should().Be("second");
    }

    [Fact]
    public async Task Deadline_sweep_uses_database_time_and_leaves_unattempted_redescribes_open()
    {
        var name = Guid.NewGuid().ToString("N");
        var pluginId = Guid.NewGuid();
        var deviceIdA = Guid.NewGuid();
        var deviceIdB = Guid.NewGuid();
        var deviceIdC = Guid.NewGuid();
        var deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
        var unattemptedId = Guid.NewGuid();
        var attemptedId = Guid.NewGuid();
        var retryId = Guid.NewGuid();
        await using (var setup = await TestDbContextFactory.CreateAsync(name))
        {
            setup.SeedPluginInstance(pluginId);
            var sourceA = new DeviceSource(pluginId, "unattempted", "Light", null, DateTimeOffset.UtcNow);
            var sourceB = new DeviceSource(pluginId, "attempted", "Light", null, DateTimeOffset.UtcNow);
            var sourceC = new DeviceSource(pluginId, "retry", "Light", null, DateTimeOffset.UtcNow);
            setup.LogicalDevices.Add(new LogicalDevice(deviceIdA, "Light", "Test A", null, sourceA, DateTimeOffset.UtcNow));
            setup.LogicalDevices.Add(new LogicalDevice(deviceIdB, "Light", "Test B", null, sourceB, DateTimeOffset.UtcNow));
            setup.LogicalDevices.Add(new LogicalDevice(deviceIdC, "Light", "Test C", null, sourceC, DateTimeOffset.UtcNow));
            setup.DeviceModelJobs.Add(new DeviceModelJob(unattemptedId, DeviceModelJobKinds.Redescribe, sourceA.Id,
                deviceIdA, "{}", Guid.NewGuid(), null, [], DateTimeOffset.UtcNow, deadline));
            setup.DeviceModelJobs.Add(new DeviceModelJob(attemptedId, DeviceModelJobKinds.Redescribe, sourceB.Id,
                deviceIdB, "{}", Guid.NewGuid(), null, [], DateTimeOffset.UtcNow, deadline));
            setup.DeviceModelJobs.Add(new DeviceModelJob(retryId, DeviceModelJobKinds.Redescribe, sourceC.Id,
                deviceIdC, "{}", Guid.NewGuid(), null, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)));
            await setup.SaveChangesAsync();
            await setup.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET attempts=1, result_reason='timeout' WHERE id={attemptedId}");
            await setup.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET attempts=1, result_reason='no-owner', next_attempt_at=now()+interval '1 hour' WHERE id={retryId}");
        }

        await using var db = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var swept = await store.FailExpiredRedescribeAsync(CancellationToken.None);

        swept.Should().Be(1);
        (await db.DeviceModelJobs.AsNoTracking().Where(job => job.Id == unattemptedId).Select(job => job.State).SingleAsync())
            .Should().Be(DeviceModelJobStates.Queued);
        var failed = await db.DeviceModelJobs.AsNoTracking().SingleAsync(job => job.Id == attemptedId);
        failed.State.Should().Be(DeviceModelJobStates.Failed);
        failed.ResultReason.Should().Be("timeout");
        await db.DeviceModelJobs.Where(job => job.Id == unattemptedId).ExecuteDeleteAsync();
        (await store.GetNextWakeDelayAsync(CancellationToken.None)).Should()
            .BeGreaterThan(TimeSpan.Zero).And.BeLessThan(TimeSpan.FromMinutes(6));
    }

    [Fact]
    public async Task Deadline_sweep_requires_a_recorded_attempt_reason()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET kind='redescribe', source_id={Guid.NewGuid()}, attempts=0, result_reason='relay-unavailable', deadline=now()-interval '1 minute' WHERE id={job.Id}");

        await new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System).FailExpiredRedescribeAsync(CancellationToken.None);

        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).State.Should().Be(DeviceModelJobStates.Queued);
    }

    [Fact]
    public async Task Deadline_sweep_requires_a_reason_even_after_an_attempt()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET kind='redescribe', attempts=1, deadline=now()-interval '1 minute' WHERE id={job.Id}");

        await new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System).FailExpiredRedescribeAsync(CancellationToken.None);

        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).State.Should().Be(DeviceModelJobStates.Queued);
    }

    [Fact]
    public async Task Running_deadline_is_the_next_wake_even_when_lease_is_later()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, Guid.NewGuid(), Guid.NewGuid(), "{}",
            Guid.NewGuid(), null, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(10));
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state='running', claimed_by='worker', attempts=1, result_reason='relay-unavailable', deadline=now()+interval '1 minute', lease_until=now()+interval '10 minutes' WHERE id={job.Id}");

        var delay = await new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System).GetNextWakeDelayAsync(CancellationToken.None);

        delay.Should().BeLessThan(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Retry_is_not_claimed_before_database_due_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET next_attempt_at=now()+interval '1 hour' WHERE id={job.Id}");

        (await new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System).TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task Redescribe_enqueue_sets_deadline_from_the_database_clock()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);

        var job = await store.EnqueueRedescribeAsync(Guid.NewGuid(), Guid.NewGuid(), "{}", Guid.NewGuid(),
            TimeSpan.FromMinutes(3), CancellationToken.None);
        var remaining = await db.Database.SqlQuery<TimeSpan>($"SELECT deadline - now() AS \"Value\" FROM core.device_model_jobs WHERE id={job.Id}")
            .SingleAsync();

        remaining.Should().BeGreaterThan(TimeSpan.FromMinutes(2)).And.BeLessThan(TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task Live_lease_is_not_stolen()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);

        (await store.TryClaimAsync("owner", TimeSpan.FromMinutes(1), CancellationToken.None)).Should().NotBeNull();
        (await store.TryClaimAsync("other", TimeSpan.FromMinutes(1), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Revalidate_enqueue_coalesces_event_and_passthrough_duplicates()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        var eventId = Guid.NewGuid();

        await store.EnqueueRevalidateAsync(deviceId, eventId, null, CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, eventId, null, CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, null, CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, null, CancellationToken.None);

        (await db.DeviceModelJobs.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Queued_passthrough_enqueue_merges_changed_keys()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);

        var queued = await db.DeviceModelJobs.AsNoTracking().SingleAsync();
        queued.ChangedKeys.Should().BeEquivalentTo("alpha", "beta");
    }

    [Fact]
    public async Task Queued_passthrough_enqueue_preserves_null_keys()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.EnqueueRevalidateAsync(Guid.NewGuid(), null, null, CancellationToken.None);

        var queued = await db.DeviceModelJobs.AsNoTracking().SingleAsync();
        queued.ChangedKeys.Should().BeNull();
    }

    [Fact]
    public async Task Queued_passthrough_enqueue_with_null_keys_makes_merged_request_complete()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, null, CancellationToken.None);

        var queued = await db.DeviceModelJobs.AsNoTracking().SingleAsync();
        queued.ChangedKeys.Should().BeNull();
    }

    [Fact]
    public async Task Passthrough_enqueue_while_running_creates_a_queued_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        var running = await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().OrderBy(j => j.State).ToListAsync();
        rows.Should().HaveCount(2);
        rows.Should().Contain(j => j.Id == running!.Id && j.State == DeviceModelJobStates.Running);
        var queued = rows.Should().ContainSingle(j => j.Id != running!.Id && j.State == DeviceModelJobStates.Queued).Subject;
        queued.ChangedKeys.Should().BeEquivalentTo("beta");
    }

    [Fact]
    public async Task Concurrent_passthrough_enqueues_merge_keys_into_one_queued_row()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var setup = await TestDbContextFactory.CreateAsync(name);
        var deviceId = Guid.NewGuid();
        await using var firstDb = TestDbContextFactory.Create(name, ensureFresh: false);
        await using var secondDb = TestDbContextFactory.Create(name, ensureFresh: false);

        await Task.WhenAll(
            new EfDeviceModelJobStore(firstDb, new DeviceModelJobSignal(), TimeProvider.System).EnqueueRevalidateAsync(deviceId, null,
                new HashSet<string> { "alpha" }, CancellationToken.None),
            new EfDeviceModelJobStore(secondDb, new DeviceModelJobSignal(), TimeProvider.System).EnqueueRevalidateAsync(deviceId, null,
                new HashSet<string> { "beta" }, CancellationToken.None));

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false);
        var queued = await verify.DeviceModelJobs.AsNoTracking().SingleAsync();
        queued.State.Should().Be(DeviceModelJobStates.Queued);
        queued.ChangedKeys.Should().BeEquivalentTo("alpha", "beta");
    }

    [Fact]
    public async Task Settle_enqueue_twice_leaves_one_queued_row_per_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        var otherDeviceId = Guid.NewGuid();

        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        await store.EnqueueSettleAsync(otherDeviceId, CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(row => row.Kind == DeviceModelJobKinds.Settle && row.State == DeviceModelJobStates.Queued
            && row.ChangedKeys == null && row.ModelEventId == null);
        rows.Select(row => row.DeviceId).Should().BeEquivalentTo([deviceId, otherDeviceId]);
    }

    [Fact]
    public async Task Settle_enqueue_while_one_runs_adds_a_second_queued_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        var running = await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        running!.Kind.Should().Be(DeviceModelJobKinds.Settle);

        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2);
        rows.Should().ContainSingle(row => row.Id == running.Id && row.State == DeviceModelJobStates.Running);
        rows.Should().ContainSingle(row => row.Id != running.Id && row.State == DeviceModelJobStates.Queued && row.Kind == DeviceModelJobKinds.Settle);
    }

    [Fact]
    public async Task Concurrent_settle_enqueues_leave_one_queued_row()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var setup = await TestDbContextFactory.CreateAsync(name);
        var deviceId = Guid.NewGuid();
        await using var firstDb = TestDbContextFactory.Create(name, ensureFresh: false);
        await using var secondDb = TestDbContextFactory.Create(name, ensureFresh: false);

        await Task.WhenAll(
            new EfDeviceModelJobStore(firstDb, new DeviceModelJobSignal(), TimeProvider.System).EnqueueSettleAsync(deviceId, CancellationToken.None),
            new EfDeviceModelJobStore(secondDb, new DeviceModelJobSignal(), TimeProvider.System).EnqueueSettleAsync(deviceId, CancellationToken.None));

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false);
        (await verify.DeviceModelJobs.AsNoTracking().SingleAsync()).Kind.Should().Be(DeviceModelJobKinds.Settle);
    }

    [Fact]
    public async Task A_queued_settle_row_is_never_a_merge_target_for_passthrough_keys()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);

        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2);
        rows.Single(row => row.Kind == DeviceModelJobKinds.Settle).ChangedKeys.Should().BeNull();
        rows.Single(row => row.Kind != DeviceModelJobKinds.Settle).ChangedKeys.Should().BeEquivalentTo("alpha", "beta");
    }

    [Fact]
    public async Task A_queued_settle_row_does_not_stop_the_gates_in_transaction_passthrough_enqueue()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);

        await store.EnqueueRevalidateInTransactionAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        await store.EnqueueRevalidateInTransactionAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2);
        rows.Single(row => row.Kind == DeviceModelJobKinds.Settle).ChangedKeys.Should().BeNull();
        rows.Single(row => row.Kind != DeviceModelJobKinds.Settle).ChangedKeys.Should().BeEquivalentTo("alpha", "beta");
    }

    [Fact]
    public async Task A_queued_passthrough_row_does_not_stop_a_settle_enqueue()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);

        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2);
        rows.Single(row => row.Kind != DeviceModelJobKinds.Settle).ChangedKeys.Should().BeEquivalentTo("alpha");
    }

    [Fact]
    public async Task Settle_enqueue_wakes_the_worker_and_brings_a_backed_off_row_due()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var signal = new DeviceModelJobSignal();
        var store = new EfDeviceModelJobStore(db, signal, TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        var claimed = await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        await store.ScheduleRetryAsync(claimed!.Id, "worker", TimeSpan.FromHours(1), CancellationToken.None);
        (await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None)).Should().BeNull();
        await signal.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);

        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);

        await signal.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        (await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None)).Should().NotBeNull();
    }

    private static async Task<(Guid RunningId, Guid SiblingId)> RunningWithQueuedSiblingAsync(EfDeviceModelJobStore store,
        ReeveDbContext db, string kind, string worker)
    {
        var deviceId = Guid.NewGuid();
        await EnqueueKindAsync(store, kind, deviceId, "alpha");
        var running = await store.TryClaimAsync(worker, TimeSpan.FromMinutes(1), CancellationToken.None);
        await EnqueueKindAsync(store, kind, deviceId, "beta");
        var sibling = await db.DeviceModelJobs.AsNoTracking().SingleAsync(j => j.State == DeviceModelJobStates.Queued);
        return (running!.Id, sibling.Id);
    }

    private static Task EnqueueKindAsync(EfDeviceModelJobStore store, string kind, Guid deviceId, string key)
        => kind == DeviceModelJobKinds.Settle
            ? store.EnqueueSettleAsync(deviceId, CancellationToken.None)
            : store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { key }, CancellationToken.None);

    [Theory]
    [InlineData(DeviceModelJobKinds.Revalidate)]
    [InlineData(DeviceModelJobKinds.Settle)]
    public async Task Startup_recovery_with_a_queued_sibling_expires_the_running_lease_and_violates_nothing(string kind)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var (runningId, siblingId) = await RunningWithQueuedSiblingAsync(store, db, kind, "host:old");
        await db.Database.ExecuteSqlRawAsync("UPDATE core.device_model_jobs SET lease_until = now() - interval '1 second' WHERE state = 'running'");

        (await store.RecoverOnStartupAsync(CancellationToken.None)).Should().Be(1);

        var claimed = new[]
        {
            (await store.TryClaimAsync("host:new", TimeSpan.FromMinutes(1), CancellationToken.None))!.Id,
            (await store.TryClaimAsync("host:new", TimeSpan.FromMinutes(1), CancellationToken.None))!.Id,
        };
        claimed.Should().BeEquivalentTo([runningId, siblingId]);
    }

    [Theory]
    [InlineData(DeviceModelJobKinds.Revalidate)]
    [InlineData(DeviceModelJobKinds.Settle)]
    public async Task Releasing_a_claim_with_a_queued_sibling_expires_the_lease_and_violates_nothing(string kind)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var (runningId, siblingId) = await RunningWithQueuedSiblingAsync(store, db, kind, "worker");

        (await store.ReleaseClaimAsync(runningId, "worker", CancellationToken.None)).Should().BeTrue();

        (await store.RenewLeaseAsync(runningId, "worker", TimeSpan.FromMinutes(1), CancellationToken.None)).Should().BeFalse();
        var claimed = new[]
        {
            (await store.TryClaimAsync("other", TimeSpan.FromMinutes(1), CancellationToken.None))!.Id,
            (await store.TryClaimAsync("other", TimeSpan.FromMinutes(1), CancellationToken.None))!.Id,
        };
        claimed.Should().BeEquivalentTo([runningId, siblingId]);
    }

    [Fact]
    public async Task A_passthrough_retry_with_a_queued_sibling_folds_its_keys_into_it_and_completes()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var (runningId, siblingId) = await RunningWithQueuedSiblingAsync(store, db, DeviceModelJobKinds.Revalidate, "worker");

        (await store.ScheduleRetryAsync(runningId, "worker", TimeSpan.FromHours(1), CancellationToken.None)).Should().Be(DeviceModelJobRetryOutcome.Merged);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Single(j => j.Id == runningId).State.Should().Be(DeviceModelJobStates.Done);
        var sibling = rows.Single(j => j.Id == siblingId);
        sibling.State.Should().Be(DeviceModelJobStates.Queued);
        sibling.ChangedKeys.Should().BeEquivalentTo("alpha", "beta");
        (await store.TryClaimAsync("worker-2", TimeSpan.FromMinutes(1), CancellationToken.None))!.Id.Should().Be(siblingId);
    }

    [Fact]
    public async Task A_complete_passthrough_retry_makes_the_queued_sibling_complete()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueRevalidateAsync(deviceId, null, null, CancellationToken.None);
        var running = await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);

        await store.ScheduleRetryAsync(running!.Id, "worker", TimeSpan.Zero, CancellationToken.None);

        (await db.DeviceModelJobs.AsNoTracking().SingleAsync(j => j.State == DeviceModelJobStates.Queued)).ChangedKeys.Should().BeNull();
    }

    [Fact]
    public async Task A_settle_retry_with_a_queued_sibling_completes_and_leaves_the_sibling_queued()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var (runningId, siblingId) = await RunningWithQueuedSiblingAsync(store, db, DeviceModelJobKinds.Settle, "worker");

        (await store.ScheduleRetryAsync(runningId, "worker", TimeSpan.FromHours(1), CancellationToken.None)).Should().Be(DeviceModelJobRetryOutcome.Merged);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Single(j => j.Id == runningId).State.Should().Be(DeviceModelJobStates.Done);
        rows.Single(j => j.Id == siblingId).State.Should().Be(DeviceModelJobStates.Queued);
    }

    [Fact]
    public async Task A_retry_that_collides_with_a_sibling_committed_after_its_snapshot_folds_into_it()
    {
        var name = Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(name);
        await using var producer = await TestDbContextFactory.CreateAsync(name, ensureFresh: false);
        await using var observer = await TestDbContextFactory.CreateAsync(name, ensureFresh: false);
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        var running = await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        await using var pending = await producer.Database.BeginTransactionAsync();
        await new EfDeviceModelJobStore(producer, new DeviceModelJobSignal(), TimeProvider.System)
            .EnqueueRevalidateInTransactionAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);

        var retry = store.ScheduleRetryAsync(running!.Id, "worker", TimeSpan.FromHours(1), CancellationToken.None);
        await WaitForBlockedStatementAsync(observer);
        await pending.CommitAsync();

        (await retry.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(DeviceModelJobRetryOutcome.Merged);
        var queued = await observer.DeviceModelJobs.AsNoTracking().SingleAsync(j => j.State == DeviceModelJobStates.Queued);
        queued.Id.Should().NotBe(running.Id);
        queued.ChangedKeys.Should().BeEquivalentTo("alpha", "beta");
    }

    [Fact]
    public async Task A_retry_is_not_folded_into_a_queued_row_of_another_kind_or_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        var running = await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        await store.EnqueueRevalidateAsync(Guid.NewGuid(), null, new HashSet<string> { "gamma" }, CancellationToken.None);

        await store.ScheduleRetryAsync(running!.Id, "worker", TimeSpan.FromHours(1), CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(3).And.OnlyContain(j => j.State == DeviceModelJobStates.Queued);
        rows.Single(j => j.Kind == DeviceModelJobKinds.Settle).ChangedKeys.Should().BeNull();
    }

    [Fact]
    public async Task Wake_delay_query_reads_database_due_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var delay = await new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System).GetNextWakeDelayAsync(CancellationToken.None);

        delay.Should().NotBeNull();
        delay!.Value.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task Superseded_claimant_cannot_renew_a_reclaimed_job()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.TryClaimAsync("old-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        await db.Database.ExecuteSqlRawAsync("UPDATE core.device_model_jobs SET lease_until = now() - interval '1 second'");
        await store.TryClaimAsync("new-owner", TimeSpan.FromMinutes(1), CancellationToken.None);

        (await store.RenewLeaseAsync(job.Id, "old-owner", TimeSpan.FromMinutes(1), CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task Startup_recovery_leaves_another_hosts_live_claim_alone()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.TryClaimAsync("other-host:worker", TimeSpan.FromMinutes(1), CancellationToken.None);

        await store.RecoverOnStartupAsync(CancellationToken.None);

        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).State.Should().Be(DeviceModelJobStates.Running);
    }

    [Fact]
    public async Task Scheduled_retry_is_claimable_after_its_due_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        (await store.ScheduleRetryAsync(job.Id, "worker", TimeSpan.Zero, CancellationToken.None)).Should().Be(DeviceModelJobRetryOutcome.Requeued);

        (await store.TryClaimAsync("worker-2", TimeSpan.FromMinutes(1), CancellationToken.None))!.Id.Should().Be(job.Id);
    }

    [Fact]
    public async Task Scheduled_retry_is_not_claimable_before_its_due_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.TryClaimAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        await store.ScheduleRetryAsync(job.Id, "worker", TimeSpan.FromHours(1), CancellationToken.None);

        (await store.TryClaimAsync("worker-2", TimeSpan.FromMinutes(1), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Retention_deletes_old_terminal_rows_but_keeps_open_jobs_and_their_events()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var oldEventId = Guid.NewGuid();
        var oldEvent = new DeviceModelEvent(oldEventId, Guid.NewGuid(), Guid.NewGuid(), "test", "structural", null, null, "[]", DateTimeOffset.UtcNow);
        var protectedEventId = Guid.NewGuid();
        var protectedEvent = new DeviceModelEvent(protectedEventId, Guid.NewGuid(), Guid.NewGuid(), "test", "structural", null, null, "[]", DateTimeOffset.UtcNow);
        var terminal = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null, oldEventId, [], DateTimeOffset.UtcNow);
        var open = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null, protectedEventId, [], DateTimeOffset.UtcNow);
        db.DeviceModelEvents.AddRange(oldEvent, protectedEvent);
        db.DeviceModelJobs.AddRange(terminal, open);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_events SET created_at=now()-interval '40 days'");
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET state='done', updated_at=now()-interval '40 days' WHERE id={terminal.Id}");
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET updated_at=now()-interval '40 days' WHERE id={open.Id}");

        await new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System).DeleteExpiredAsync(TimeSpan.FromDays(30), CancellationToken.None);

        (await db.DeviceModelJobs.AsNoTracking().Select(j => j.Id).ToListAsync()).Should().ContainSingle().Which.Should().Be(open.Id);
        (await db.DeviceModelEvents.AsNoTracking().Select(e => e.Id).ToListAsync()).Should().ContainSingle().Which.Should().Be(protectedEventId);
    }

    [Fact]
    public async Task Terminal_row_never_changes()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.TryClaimAsync("first", TimeSpan.FromMinutes(1), CancellationToken.None);
        var first = await store.TryCompleteAsync(job.Id, "first", DeviceModelJobStates.Done, null, null, CancellationToken.None);
        var second = await store.TryCompleteAsync(job.Id, "first", DeviceModelJobStates.Failed, "late", null, CancellationToken.None);
        first.Should().BeTrue();
        second.Should().BeFalse();
        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).State.Should().Be(DeviceModelJobStates.Done);
    }

    [Fact]
    public async Task Superseded_claimant_cannot_complete_a_reclaimed_job()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, new DeviceModelJobSignal(), TimeProvider.System);
        await store.TryClaimAsync("old-owner", TimeSpan.FromMinutes(1), CancellationToken.None);
        await db.Database.ExecuteSqlRawAsync("UPDATE core.device_model_jobs SET lease_until = now() - interval '1 second'");
        await store.TryClaimAsync("new-owner", TimeSpan.FromMinutes(1), CancellationToken.None);

        (await store.TryCompleteAsync(job.Id, "old-owner", DeviceModelJobStates.Done, null, null, CancellationToken.None)).Should().BeFalse();
        (await store.TryCompleteAsync(job.Id, "new-owner", DeviceModelJobStates.Done, null, null, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task Startup_recovery_requeues_a_predecessors_job_whose_lease_lapsed()
    {
        var name = Guid.NewGuid().ToString("N");
        var job = Job();
        await using (var firstProcess = await TestDbContextFactory.CreateAsync(name))
        {
            firstProcess.DeviceModelJobs.Add(job);
            await firstProcess.SaveChangesAsync();
            await new EfDeviceModelJobStore(firstProcess, new DeviceModelJobSignal(), TimeProvider.System).TryClaimAsync("host:old",
                TimeSpan.FromHours(1), CancellationToken.None);
            await firstProcess.Database.ExecuteSqlRawAsync("UPDATE core.device_model_jobs SET lease_until = now() - interval '1 second'");
        }
        await using var restarted = await TestDbContextFactory.CreateAsync(name, ensureFresh: false);
        await new EfDeviceModelJobStore(restarted, new DeviceModelJobSignal(), TimeProvider.System).RecoverOnStartupAsync(CancellationToken.None);
        var claimed = await new EfDeviceModelJobStore(restarted, new DeviceModelJobSignal(), TimeProvider.System).TryClaimAsync("host:new",
            TimeSpan.FromMinutes(1), CancellationToken.None);
        claimed!.Id.Should().Be(job.Id);
    }

    private static DeviceModelJob Job()
        => new(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null, null, [], DateTimeOffset.UtcNow);

    private static async Task WaitForBlockedStatementAsync(ReeveDbContext observer)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await observer.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync() == 0)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The retry never blocked on the uncommitted sibling.");
            await Task.Delay(20);
        }
    }

    private sealed class ClaimReaderBarrier : DbCommandInterceptor
    {
        private int arrivals;
        public TaskCompletionSource FirstCommandExecuted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("WITH candidate AS", StringComparison.Ordinal)) return result;
            if (Interlocked.Increment(ref arrivals) == 1)
            {
                FirstCommandExecuted.TrySetResult();
                await ReleaseFirst.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
