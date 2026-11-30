using Reeve.Cluster;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelJobWorkerTests
{
    [Fact]
    public async Task Failed_scan_is_retried_without_completing_the_row()
    {
        var job = Job();
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(job);
        var revalidator = Substitute.For<IDeviceModelRevalidator>();
        revalidator.RevalidateDeviceAsync(Arg.Any<Guid>(), Arg.Any<RevalidationMode>(), Arg.Any<Guid?>(),
            Arg.Any<IReadOnlySet<string>?>(), Arg.Any<ModelScanKind>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new InvalidOperationException("scan failed"));
        var worker = Create(store, revalidator);

        await worker.RunOneAsync(CancellationToken.None);

        await store.Received(1).ScheduleRetryAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Ineligible_replica_does_not_claim_a_model_job()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        var eligibility = new ReplicaEligibility();
        eligibility.Fence();

        var worked = await Create(store, Substitute.For<IDeviceModelRevalidator>(), eligibility: eligibility)
            .RunOneAsync(CancellationToken.None);

        worked.Should().BeFalse();
        await store.DidNotReceive().TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_draining_replica_does_not_claim_a_model_job()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        var phase = new Reeve.Tests.Shared.TestTriggerSync.SettablePhase { Current = ReplicaPhase.Draining };

        var worked = await Create(store, Substitute.For<IDeviceModelRevalidator>(), phase: phase).RunOneAsync(CancellationToken.None);

        worked.Should().BeFalse();
        await store.DidNotReceive().TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Lost_lease_cancels_active_revalidation_and_does_not_complete()
    {
        var job = Job();
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        store.RenewLeaseAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revalidator = Substitute.For<IDeviceModelRevalidator>();
        revalidator.RevalidateDeviceAsync(Arg.Any<Guid>(), Arg.Any<RevalidationMode>(), Arg.Any<Guid?>(),
            Arg.Any<IReadOnlySet<string>?>(), Arg.Any<ModelScanKind>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
        });
        var worker = Create(store, revalidator, options: new DeviceModelOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(1),
            LeaseRenewalInterval = TimeSpan.FromMilliseconds(5)
        });

        await worker.RunOneAsync(CancellationToken.None);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Signal_wakes_the_worker_for_another_claim()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        var firstClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1) firstClaim.TrySetResult();
                else secondClaim.TrySetResult();
                return Task.FromResult<DeviceModelJob?>(null);
            });
        var signal = new DeviceModelJobSignal();
        var worker = Create(store, Substitute.For<IDeviceModelRevalidator>(), signal);
        using var stopping = new CancellationTokenSource();
        await worker.StartAsync(stopping.Token);
        await firstClaim.Task.WaitAsync(TimeSpan.FromSeconds(2));
        signal.Pulse();
        await secondClaim.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await store.Received(2).TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        stopping.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Startup_recovery_prefix_is_a_literal_prefix_of_the_id_the_worker_claims_with()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        string? prefix = null, claimant = null;
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.RecoverOnStartupAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => { prefix = ci.ArgAt<string>(0); return Task.FromResult(0); });
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ci => { claimant ??= ci.ArgAt<string>(0); claimed.TrySetResult(); return Task.FromResult<DeviceModelJob?>(null); });
        var worker = Create(store, Substitute.For<IDeviceModelRevalidator>());
        using var stopping = new CancellationTokenSource();

        await worker.StartAsync(stopping.Token);
        await claimed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stopping.Cancel();
        await worker.StopAsync(CancellationToken.None);

        prefix.Should().NotBeNullOrEmpty();
        prefix.Should().NotContain("%");
        claimant.Should().StartWith(prefix!);
    }

    [Fact]
    public async Task Startup_recovery_runs_before_first_claim()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        var recoveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.RecoverOnStartupAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                recoveryStarted.TrySetResult();
                return Task.FromResult(0);
            });
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeviceModelJob?>(null));
        var worker = Create(store, Substitute.For<IDeviceModelRevalidator>());
        using var stopping = new CancellationTokenSource();

        await worker.StartAsync(stopping.Token);
        await recoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await store.Received(1).RecoverOnStartupAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        stopping.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Claim_error_is_logged_and_worker_retries_loop()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        var secondClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("database unavailable");
            secondClaim.TrySetResult();
            return Task.FromResult<DeviceModelJob?>(null);
        });
        store.GetNextWakeDelayAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<TimeSpan?>(null));
        var worker = Create(store, Substitute.For<IDeviceModelRevalidator>(), options: new DeviceModelOptions
        {
            ErrorBackoff = TimeSpan.FromMilliseconds(5)
        });
        using var stopping = new CancellationTokenSource();

        await worker.StartAsync(stopping.Token);
        await secondClaim.Task.WaitAsync(TimeSpan.FromSeconds(2));
        stopping.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Consecutive_loop_failures_keep_the_worker_running_until_the_store_answers()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref calls) <= 4) throw new InvalidOperationException("database unavailable");
            answered.TrySetResult();
            return Task.FromResult<DeviceModelJob?>(null);
        });
        store.GetNextWakeDelayAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<TimeSpan?>(null));
        var worker = Create(store, Substitute.For<IDeviceModelRevalidator>(), options: new DeviceModelOptions
        {
            ErrorBackoff = TimeSpan.FromMilliseconds(1)
        });
        using var stopping = new CancellationTokenSource();

        await worker.StartAsync(stopping.Token);
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        worker.ExecuteTask!.IsCompleted.Should().BeFalse();
        stopping.Cancel();
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_fenced_replica_waits_without_reading_the_next_wake_from_the_store()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        var eligibility = new ReplicaEligibility();
        eligibility.Fence();
        var signal = new CountingSignal(2);
        var worker = Create(store, Substitute.For<IDeviceModelRevalidator>(), signal, eligibility: eligibility);
        using var stopping = new CancellationTokenSource();

        await worker.StartAsync(stopping.Token);
        await signal.Reached.WaitAsync(TimeSpan.FromSeconds(5));
        stopping.Cancel();
        await worker.StopAsync(CancellationToken.None);

        await store.DidNotReceive().GetNextWakeDelayAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_settle_row_scans_the_whole_device_with_structural_severity_and_completes()
    {
        var job = DeviceModelJob.NewSettle(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        var revalidator = Substitute.For<IDeviceModelRevalidator>();

        await Create(store, revalidator).RunOneAsync(CancellationToken.None);

        await revalidator.Received(1).RevalidateDeviceAsync(job.DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, Arg.Any<CancellationToken>());
        await store.Received(1).TryCompleteAsync(job.Id, Arg.Any<string>(), DeviceModelJobStates.Done, Arg.Is<string?>(reason => reason == null),
            Arg.Is<Guid?>(eventId => eventId == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_passthrough_row_keeps_passthrough_severity_and_its_changed_keys()
    {
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null, null,
            ["light.isOn"], DateTimeOffset.UtcNow);
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        var revalidator = Substitute.For<IDeviceModelRevalidator>();

        await Create(store, revalidator).RunOneAsync(CancellationToken.None);

        await revalidator.Received(1).RevalidateDeviceAsync(job.DeviceId, RevalidationMode.Passthrough, null,
            Arg.Is<IReadOnlySet<string>?>(keys => keys != null && keys.SetEquals(new[] { "light.isOn" })), ModelScanKind.JobTableRow, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_settle_scan_is_retried_like_any_revalidation()
    {
        var job = DeviceModelJob.NewSettle(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        var revalidator = Substitute.For<IDeviceModelRevalidator>();
        revalidator.RevalidateDeviceAsync(Arg.Any<Guid>(), Arg.Any<RevalidationMode>(), Arg.Any<Guid?>(),
            Arg.Any<IReadOnlySet<string>?>(), Arg.Any<ModelScanKind>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new InvalidOperationException("scan failed"));

        await Create(store, revalidator).RunOneAsync(CancellationToken.None);

        await store.Received(1).ScheduleRetryAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Revalidation_retry_delay_is_capped()
    {
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null,
            Guid.NewGuid(), [], DateTimeOffset.UtcNow);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Attempts))!.SetValue(job, 100);
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        var revalidator = Substitute.For<IDeviceModelRevalidator>();
        revalidator.RevalidateDeviceAsync(Arg.Any<Guid>(), Arg.Any<RevalidationMode>(), Arg.Any<Guid?>(),
            Arg.Any<IReadOnlySet<string>?>(), Arg.Any<ModelScanKind>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new InvalidOperationException());

        await Create(store, revalidator).RunOneAsync(CancellationToken.None);

        await store.Received(1).ScheduleRetryAsync(job.Id, Arg.Any<string>(), TimeSpan.FromSeconds(3600), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Expired_redescribe_sweep_runs_before_the_next_claim()
    {
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeviceModelJob?>(null));

        await Create(store, Substitute.For<IDeviceModelRevalidator>()).RunOneAsync(CancellationToken.None);

        Received.InOrder(() =>
        {
            store.FailExpiredRedescribeAsync(Arg.Any<CancellationToken>());
            store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task A_collapse_job_runs_its_handler_and_completes_with_the_event_it_recorded()
    {
        var job = CollapseJob();
        var eventId = Guid.NewGuid();
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        var handler = Substitute.For<IDeviceModelCollapseHandler>();
        handler.HandleAsync(job, Arg.Any<CancellationToken>()).Returns(eventId);

        await Create(store, Substitute.For<IDeviceModelRevalidator>(), collapse: handler).RunOneAsync(CancellationToken.None);

        await store.Received(1).TryCompleteAsync(job.Id, Arg.Any<string>(), DeviceModelJobStates.Done, Arg.Any<string?>(), eventId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_collapse_job_is_retried_with_a_capped_delay_and_never_failed()
    {
        var job = CollapseJob();
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Attempts))!.SetValue(job, 100);
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        var handler = Substitute.For<IDeviceModelCollapseHandler>();
        handler.HandleAsync(job, Arg.Any<CancellationToken>()).Returns<Guid?>(_ => throw new InvalidOperationException("sources changed"));

        await Create(store, Substitute.For<IDeviceModelRevalidator>(), collapse: handler).RunOneAsync(CancellationToken.None);

        await store.Received(1).ScheduleRetryAsync(job.Id, Arg.Any<string>(), TimeSpan.FromSeconds(3600), Arg.Any<CancellationToken>());
        await store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_collapse_attempt_reports_its_error_to_the_stuck_alert_after_the_retry_is_scheduled()
    {
        var job = CollapseJob();
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        store.ScheduleRetryAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(DeviceModelJobRetryOutcome.Requeued);
        var handler = Substitute.For<IDeviceModelCollapseHandler>();
        handler.HandleAsync(job, Arg.Any<CancellationToken>()).Returns<Guid?>(_ => throw new InvalidOperationException("sources changed"));
        var stuck = Substitute.For<ICollapseStuckAlerts>();

        await Create(store, Substitute.For<IDeviceModelRevalidator>(), collapse: handler, stuck: stuck).RunOneAsync(CancellationToken.None);

        Received.InOrder(() =>
        {
            store.ScheduleRetryAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
            stuck.RaiseAsync(job, "sources changed", Arg.Any<CancellationToken>());
        });
        await stuck.DidNotReceiveWithAnyArgs().ClearAsync(default!, default);
    }

    [Theory]
    [InlineData(DeviceModelJobRetryOutcome.NotOwned)]
    [InlineData(DeviceModelJobRetryOutcome.Merged)]
    public async Task A_failed_collapse_attempt_that_did_not_requeue_its_row_raises_no_stuck_alert(DeviceModelJobRetryOutcome outcome)
    {
        var job = CollapseJob();
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        store.ScheduleRetryAsync(job.Id, Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(outcome);
        var handler = Substitute.For<IDeviceModelCollapseHandler>();
        handler.HandleAsync(job, Arg.Any<CancellationToken>()).Returns<Guid?>(_ => throw new InvalidOperationException("sources changed"));
        var stuck = Substitute.For<ICollapseStuckAlerts>();

        await Create(store, Substitute.For<IDeviceModelRevalidator>(), collapse: handler, stuck: stuck).RunOneAsync(CancellationToken.None);

        await stuck.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default!, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_completed_collapse_clears_the_stuck_alert_whether_or_not_it_had_anything_to_apply(bool applied)
    {
        var job = CollapseJob();
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);
        var handler = Substitute.For<IDeviceModelCollapseHandler>();
        handler.HandleAsync(job, Arg.Any<CancellationToken>()).Returns(applied ? Guid.NewGuid() : (Guid?)null);
        var stuck = Substitute.For<ICollapseStuckAlerts>();

        await Create(store, Substitute.For<IDeviceModelRevalidator>(), collapse: handler, stuck: stuck).RunOneAsync(CancellationToken.None);

        await stuck.Received(1).ClearAsync(job, Arg.Any<CancellationToken>());
        await stuck.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_job_of_a_kind_this_build_does_not_know_stays_queued_for_a_newer_build()
    {
        var job = new DeviceModelJob(Guid.NewGuid(), "from-a-newer-build", null, Guid.NewGuid(), "{}", null, null, null, DateTimeOffset.UtcNow);
        var store = Substitute.For<IDeviceModelJobStore>();
        store.TryClaimAsync(Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(job);

        await Create(store, Substitute.For<IDeviceModelRevalidator>()).RunOneAsync(CancellationToken.None);

        await store.Received(1).ScheduleRetryAsync(job.Id, Arg.Any<string>(), Arg.Is<TimeSpan>(delay => delay > TimeSpan.Zero), Arg.Any<CancellationToken>());
        await store.DidNotReceive().TryCompleteAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    private static DeviceModelJobWorker Create(IDeviceModelJobStore store, IDeviceModelRevalidator revalidator,
        IDeviceModelJobSignal? signal = null, DeviceModelOptions? options = null, IDeviceModelCollapseHandler? collapse = null, ICollapseStuckAlerts? stuck = null,
        ReplicaEligibility? eligibility = null, IReplicaPhase? phase = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(store);
        services.AddSingleton(revalidator);
        services.AddSingleton(Substitute.For<IDeviceModelRedescribeHandler>());
        services.AddSingleton(collapse ?? Substitute.For<IDeviceModelCollapseHandler>());
        services.AddSingleton(stuck ?? Substitute.For<ICollapseStuckAlerts>());
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        return new DeviceModelJobWorker(scopeFactory, signal ?? new DeviceModelJobSignal(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Cluster.CoordinationOptions()),
            Microsoft.Extensions.Options.Options.Create(options ?? new DeviceModelOptions()), NullLogger<DeviceModelJobWorker>.Instance, eligibility ?? new ReplicaEligibility(), phase ?? new Reeve.Tests.Shared.TestTriggerSync.SettablePhase());
    }

    private sealed class CountingSignal(int waitsToReach) : IDeviceModelJobSignal
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int waits;
        public Task Reached => reached.Task;
        public void Pulse() { }

        public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref waits) < waitsToReach) return;
            reached.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private static DeviceModelJob CollapseJob()
        => new(Guid.NewGuid(), DeviceModelJobKinds.Collapse, Guid.NewGuid(), Guid.NewGuid(), "{}", null, null, null, DateTimeOffset.UtcNow);

    private static DeviceModelJob Job()
        => new(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null, Guid.NewGuid(), [], DateTimeOffset.UtcNow);
}
