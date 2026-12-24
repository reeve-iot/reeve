using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelJobStoreTests
{
    private static readonly string[] EveryKind =
        [DeviceModelJobKinds.Revalidate, DeviceModelJobKinds.Settle, DeviceModelJobKinds.Collapse, DeviceModelJobKinds.Redescribe];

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
            var firstTask = new EfDeviceModelJobStore(firstDb, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).TryClaimAsync(EveryKind, CancellationToken.None);
            await barrier.FirstCommandExecuted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await new EfDeviceModelJobStore(secondDb, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).TryClaimAsync(EveryKind, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            second.Should().BeNull();
            barrier.ReleaseFirst.TrySetResult();
            (await firstTask).Should().NotBeNull();
        }
        finally { barrier.ReleaseFirst.TrySetResult(); }
    }

    [Fact]
    public async Task A_job_left_running_is_claimed_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        (await store.TryClaimAsync(EveryKind, CancellationToken.None)).Should().NotBeNull();

        var again = await store.TryClaimAsync(EveryKind, CancellationToken.None);

        again!.Id.Should().Be(job.Id);
        again.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task A_job_held_by_a_worker_of_the_older_build_is_left_alone_until_its_lease_ends()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE core.device_model_jobs SET state='running', claimed_by='host:1', lease_until=now()+interval '1 minute' WHERE id={job.Id}");

        (await store.TryClaimAsync(EveryKind, CancellationToken.None)).Should().BeNull();

        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET lease_until=now()-interval '1 second' WHERE id={job.Id}");
        (await store.TryClaimAsync(EveryKind, CancellationToken.None))!.Id.Should().Be(job.Id);
    }

    [Fact]
    public async Task The_older_build_can_take_over_a_job_a_step_left_running()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();

        await new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System)
            .TryClaimAsync(EveryKind, CancellationToken.None);

        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).ClaimedBy.Should().BeNull();
        (await db.Database.SqlQuery<bool>($"SELECT lease_until > now() AS \"Value\" FROM core.device_model_jobs WHERE id={job.Id}").SingleAsync())
            .Should().BeTrue();
    }

    [Fact]
    public async Task A_claim_takes_only_the_kinds_it_was_asked_for()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var settle = DeviceModelJob.NewSettle(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var redescribe = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, Guid.NewGuid(), Guid.NewGuid(), "{}",
            Guid.NewGuid(), null, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5));
        var future = new DeviceModelJob(Guid.NewGuid(), "future-kind", null, Guid.NewGuid(), "{}", null, null, null, DateTimeOffset.UtcNow);
        db.DeviceModelJobs.AddRange(settle, redescribe, future);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);

        (await store.TryClaimAsync([DeviceModelJobKinds.Settle], CancellationToken.None))!.Id.Should().Be(settle.Id);
        await store.TryCompleteAsync(settle.Id, 1, DeviceModelJobStates.Done, null, null, CancellationToken.None);
        (await store.TryClaimAsync([DeviceModelJobKinds.Settle], CancellationToken.None)).Should().BeNull();

        var others = await db.DeviceModelJobs.AsNoTracking().Where(job => job.Id != settle.Id).ToListAsync();
        others.Select(job => job.Id).Should().BeEquivalentTo([redescribe.Id, future.Id]);
        others.Should().OnlyContain(job => job.State == DeviceModelJobStates.Queued && job.Attempts == 0);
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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var swept = await store.FailExpiredRedescribeAsync(CancellationToken.None);

        swept.Should().Be(1);
        (await db.DeviceModelJobs.AsNoTracking().Where(job => job.Id == unattemptedId).Select(job => job.State).SingleAsync())
            .Should().Be(DeviceModelJobStates.Queued);
        var failed = await db.DeviceModelJobs.AsNoTracking().SingleAsync(job => job.Id == attemptedId);
        failed.State.Should().Be(DeviceModelJobStates.Failed);
        failed.ResultReason.Should().Be("timeout");
    }

    [Fact]
    public async Task Deadline_sweep_requires_a_recorded_attempt_reason()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET kind='redescribe', source_id={Guid.NewGuid()}, attempts=0, result_reason='relay-unavailable', deadline=now()-interval '1 minute' WHERE id={job.Id}");

        await new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).FailExpiredRedescribeAsync(CancellationToken.None);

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

        await new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).FailExpiredRedescribeAsync(CancellationToken.None);

        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).State.Should().Be(DeviceModelJobStates.Queued);
    }

    [Fact]
    public async Task Retry_is_not_claimed_before_database_due_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE core.device_model_jobs SET next_attempt_at=now()+interval '1 hour' WHERE id={job.Id}");

        (await new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).TryClaimAsync(EveryKind, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task Redescribe_enqueue_sets_deadline_from_the_database_clock()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);

        var job = await store.EnqueueRedescribeAsync(Guid.NewGuid(), Guid.NewGuid(), "{}", Guid.NewGuid(),
            TimeSpan.FromMinutes(3), CancellationToken.None);
        var remaining = await db.Database.SqlQuery<TimeSpan>($"SELECT deadline - now() AS \"Value\" FROM core.device_model_jobs WHERE id={job.Id}")
            .SingleAsync();

        remaining.Should().BeGreaterThan(TimeSpan.FromMinutes(2)).And.BeLessThan(TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task Revalidate_enqueue_coalesces_event_and_passthrough_duplicates()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);

        var queued = await db.DeviceModelJobs.AsNoTracking().SingleAsync();
        queued.ChangedKeys.Should().BeEquivalentTo("alpha", "beta");
    }

    [Fact]
    public async Task Queued_passthrough_enqueue_preserves_null_keys()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        await store.EnqueueRevalidateAsync(Guid.NewGuid(), null, null, CancellationToken.None);

        var queued = await db.DeviceModelJobs.AsNoTracking().SingleAsync();
        queued.ChangedKeys.Should().BeNull();
    }

    [Fact]
    public async Task Queued_passthrough_enqueue_with_null_keys_makes_merged_request_complete()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        var running = await store.TryClaimAsync(EveryKind, CancellationToken.None);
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
            new EfDeviceModelJobStore(firstDb, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).EnqueueRevalidateAsync(deviceId, null,
                new HashSet<string> { "alpha" }, CancellationToken.None),
            new EfDeviceModelJobStore(secondDb, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).EnqueueRevalidateAsync(deviceId, null,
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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        var running = await store.TryClaimAsync(EveryKind, CancellationToken.None);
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
            new EfDeviceModelJobStore(firstDb, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).EnqueueSettleAsync(deviceId, CancellationToken.None),
            new EfDeviceModelJobStore(secondDb, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).EnqueueSettleAsync(deviceId, CancellationToken.None));

        await using var verify = await TestDbContextFactory.CreateAsync(name, ensureFresh: false);
        (await verify.DeviceModelJobs.AsNoTracking().SingleAsync()).Kind.Should().Be(DeviceModelJobKinds.Settle);
    }

    [Fact]
    public async Task A_queued_settle_row_is_never_a_merge_target_for_passthrough_keys()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);

        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2);
        rows.Single(row => row.Kind != DeviceModelJobKinds.Settle).ChangedKeys.Should().BeEquivalentTo("alpha");
    }

    [Fact]
    public async Task Settle_enqueue_asks_for_a_run_and_brings_a_backed_off_row_due()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var signal = Substitute.For<IDeviceModelJobSignal>();
        var store = new EfDeviceModelJobStore(db, signal, TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        var claimed = await store.TryClaimAsync(EveryKind, CancellationToken.None);
        await store.ScheduleRetryAsync(claimed!.Id, claimed.Attempts, TimeSpan.FromHours(1), CancellationToken.None);
        (await store.TryClaimAsync(EveryKind, CancellationToken.None)).Should().BeNull();
        signal.ClearReceivedCalls();

        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);

        signal.Received(1).Pulse();
        (await store.TryClaimAsync(EveryKind, CancellationToken.None)).Should().NotBeNull();
    }

    private static async Task<(Guid RunningId, Guid SiblingId)> RunningWithQueuedSiblingAsync(EfDeviceModelJobStore store,
        ReeveDbContext db, string kind)
    {
        var deviceId = Guid.NewGuid();
        await EnqueueKindAsync(store, kind, deviceId, "alpha");
        var running = await store.TryClaimAsync(EveryKind, CancellationToken.None);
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
    public async Task A_job_left_running_with_a_queued_sibling_is_claimed_again_and_violates_nothing(string kind)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var (runningId, siblingId) = await RunningWithQueuedSiblingAsync(store, db, kind);

        (await store.TryClaimAsync(EveryKind, CancellationToken.None))!.Id.Should().Be(runningId);
        await store.TryCompleteAsync(runningId, 2, DeviceModelJobStates.Done, null, null, CancellationToken.None);
        (await store.TryClaimAsync(EveryKind, CancellationToken.None))!.Id.Should().Be(siblingId);
    }

    [Fact]
    public async Task A_passthrough_retry_with_a_queued_sibling_folds_its_keys_into_it_and_completes()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var (runningId, siblingId) = await RunningWithQueuedSiblingAsync(store, db, DeviceModelJobKinds.Revalidate);

        (await store.ScheduleRetryAsync(runningId, 1, TimeSpan.FromHours(1), CancellationToken.None)).Should().Be(DeviceModelJobRetryOutcome.Merged);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Single(j => j.Id == runningId).State.Should().Be(DeviceModelJobStates.Done);
        var sibling = rows.Single(j => j.Id == siblingId);
        sibling.State.Should().Be(DeviceModelJobStates.Queued);
        sibling.ChangedKeys.Should().BeEquivalentTo("alpha", "beta");
        (await store.TryClaimAsync(EveryKind, CancellationToken.None))!.Id.Should().Be(siblingId);
    }

    [Fact]
    public async Task A_complete_passthrough_retry_makes_the_queued_sibling_complete()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueRevalidateAsync(deviceId, null, null, CancellationToken.None);
        var running = await store.TryClaimAsync(EveryKind, CancellationToken.None);
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);

        await store.ScheduleRetryAsync(running!.Id, running.Attempts, TimeSpan.Zero, CancellationToken.None);

        (await db.DeviceModelJobs.AsNoTracking().SingleAsync(j => j.State == DeviceModelJobStates.Queued)).ChangedKeys.Should().BeNull();
    }

    [Fact]
    public async Task A_settle_retry_with_a_queued_sibling_completes_and_leaves_the_sibling_queued()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var (runningId, siblingId) = await RunningWithQueuedSiblingAsync(store, db, DeviceModelJobKinds.Settle);

        (await store.ScheduleRetryAsync(runningId, 1, TimeSpan.FromHours(1), CancellationToken.None)).Should().Be(DeviceModelJobRetryOutcome.Merged);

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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        var running = await store.TryClaimAsync(EveryKind, CancellationToken.None);
        await using var pending = await producer.Database.BeginTransactionAsync();
        await new EfDeviceModelJobStore(producer, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System)
            .EnqueueRevalidateInTransactionAsync(deviceId, null, new HashSet<string> { "beta" }, CancellationToken.None);

        var retry = store.ScheduleRetryAsync(running!.Id, running.Attempts, TimeSpan.FromHours(1), CancellationToken.None);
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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var deviceId = Guid.NewGuid();
        await store.EnqueueRevalidateAsync(deviceId, null, new HashSet<string> { "alpha" }, CancellationToken.None);
        var running = await store.TryClaimAsync(EveryKind, CancellationToken.None);
        await store.EnqueueSettleAsync(deviceId, CancellationToken.None);
        await store.EnqueueRevalidateAsync(Guid.NewGuid(), null, new HashSet<string> { "gamma" }, CancellationToken.None);

        await store.ScheduleRetryAsync(running!.Id, running.Attempts, TimeSpan.FromHours(1), CancellationToken.None);

        var rows = await db.DeviceModelJobs.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(3).And.OnlyContain(j => j.State == DeviceModelJobStates.Queued);
        rows.Single(j => j.Kind == DeviceModelJobKinds.Settle).ChangedKeys.Should().BeNull();
    }

    [Fact]
    public async Task Scheduled_retry_is_claimable_after_its_due_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        await store.TryClaimAsync(EveryKind, CancellationToken.None);
        (await store.ScheduleRetryAsync(job.Id, 1, TimeSpan.Zero, CancellationToken.None)).Should().Be(DeviceModelJobRetryOutcome.Requeued);

        (await store.TryClaimAsync(EveryKind, CancellationToken.None))!.Id.Should().Be(job.Id);
    }

    [Fact]
    public async Task Scheduled_retry_is_not_claimable_before_its_due_time()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = Job();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        await store.TryClaimAsync(EveryKind, CancellationToken.None);
        await store.ScheduleRetryAsync(job.Id, 1, TimeSpan.FromHours(1), CancellationToken.None);

        (await store.TryClaimAsync(EveryKind, CancellationToken.None)).Should().BeNull();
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

        await new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System).DeleteExpiredAsync(TimeSpan.FromDays(30), CancellationToken.None);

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
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        await store.TryClaimAsync(EveryKind, CancellationToken.None);
        var first = await store.TryCompleteAsync(job.Id, 1, DeviceModelJobStates.Done, null, null, CancellationToken.None);
        var second = await store.TryCompleteAsync(job.Id, 1, DeviceModelJobStates.Failed, "late", null, CancellationToken.None);
        first.Should().BeTrue();
        second.Should().BeFalse();
        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).State.Should().Be(DeviceModelJobStates.Done);
    }

    [Fact]
    public async Task Superseded_run_cannot_complete_a_reclaimed_job()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var (stale, current) = await ClaimTwiceAsync(store, db, Job());

        (await store.TryCompleteAsync(stale.Id, stale.Attempts, DeviceModelJobStates.Done, null, null, CancellationToken.None)).Should().BeFalse();
        (await store.TryCompleteAsync(stale.Id, stale.Attempts, DeviceModelJobStates.Done, null, Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).State.Should().Be(DeviceModelJobStates.Running);

        (await store.TryCompleteAsync(current.Id, current.Attempts, DeviceModelJobStates.Done, null, null, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task Superseded_run_cannot_schedule_a_retry_of_a_reclaimed_job()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var (stale, current) = await ClaimTwiceAsync(store, db, Job());

        (await store.ScheduleRetryAsync(stale.Id, stale.Attempts, TimeSpan.Zero, CancellationToken.None)).Should().Be(DeviceModelJobRetryOutcome.NotRunning);
        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).State.Should().Be(DeviceModelJobStates.Running);

        (await store.ScheduleRetryAsync(current.Id, current.Attempts, TimeSpan.Zero, CancellationToken.None)).Should().Be(DeviceModelJobRetryOutcome.Requeued);
    }

    [Fact]
    public async Task Superseded_run_cannot_set_the_retry_reason_of_a_reclaimed_redescribe()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        var (stale, current) = await ClaimTwiceAsync(store, db, new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe,
            Guid.NewGuid(), Guid.NewGuid(), "{}", Guid.NewGuid(), null, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)));

        (await store.SetRedescribeRetryReasonAsync(stale.Id, stale.Attempts, "late", CancellationToken.None)).Should().BeFalse();
        (await db.DeviceModelJobs.AsNoTracking().SingleAsync()).ResultReason.Should().BeNull();

        (await store.SetRedescribeRetryReasonAsync(current.Id, current.Attempts, "plugin-not-running", CancellationToken.None)).Should().BeTrue();
    }

    private static async Task<(DeviceModelJob Stale, DeviceModelJob Current)> ClaimTwiceAsync(
        EfDeviceModelJobStore store, ReeveDbContext db, DeviceModelJob job)
    {
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        var stale = await store.TryClaimAsync(EveryKind, CancellationToken.None);
        var current = await store.TryClaimAsync(EveryKind, CancellationToken.None);
        return (stale!, current!);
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
