using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelJobRunnerTests
{
    private static readonly string[] Kinds =
        [DeviceModelJobKinds.Revalidate, DeviceModelJobKinds.Settle, DeviceModelJobKinds.Collapse, DeviceModelJobKinds.Redescribe];

    private readonly IDeviceModelJobStore store = Substitute.For<IDeviceModelJobStore>();
    private readonly IDeviceModelRevalidator revalidator = Substitute.For<IDeviceModelRevalidator>();
    private readonly IDeviceModelCollapseHandler collapse = Substitute.For<IDeviceModelCollapseHandler>();
    private readonly IDeviceModelRedescribeHandler redescribe = Substitute.For<IDeviceModelRedescribeHandler>();
    private readonly ICollapseStuckAlerts stuck = Substitute.For<ICollapseStuckAlerts>();
    private readonly RecordingLogger<DeviceModelJobRunner> logger = new();

    [Fact]
    public async Task A_run_takes_jobs_until_none_is_due()
    {
        var first = Job();
        var second = Job();
        Due(first, second);

        await DrainAsync();

        await store.Received(1).TryCompleteAsync(first.Id, first.Attempts, DeviceModelJobStates.Done, null, first.ModelEventId, Arg.Any<CancellationToken>());
        await store.Received(1).TryCompleteAsync(second.Id, second.Attempts, DeviceModelJobStates.Done, null, second.ModelEventId, Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            store.FailExpiredRedescribeAsync(Arg.Any<CancellationToken>());
            store.TryClaimAsync(Kinds, Arg.Any<CancellationToken>());
            store.FailExpiredRedescribeAsync(Arg.Any<CancellationToken>());
            store.TryClaimAsync(Kinds, Arg.Any<CancellationToken>());
            store.FailExpiredRedescribeAsync(Arg.Any<CancellationToken>());
            store.TryClaimAsync(Kinds, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task A_failed_job_does_not_stop_the_next_one()
    {
        var first = Job();
        var second = Job();
        Due(first, second);
        ScanOf(first).ThrowsAsync(new InvalidOperationException("scan failed"));

        await DrainAsync();

        await store.Received(1).ScheduleRetryAsync(first.Id, first.Attempts, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await store.Received(1).TryCompleteAsync(second.Id, second.Attempts, DeviceModelJobStates.Done, null, second.ModelEventId, Arg.Any<CancellationToken>());
        await store.DidNotReceive().TryCompleteAsync(first.Id, first.Attempts, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_end_of_a_job_is_stored_for_the_run_that_claimed_it()
    {
        var done = Claimed(Job(), 3);
        var failed = Claimed(Job(), 4);
        var unended = Claimed(RedescribeJob(), 5);
        var broken = Claimed(RedescribeJob(), 6);
        Due(done, failed, unended, broken);
        ScanOf(failed).ThrowsAsync(new InvalidOperationException("scan failed"));
        redescribe.HandleAsync(broken, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("plugin broke"));

        await DrainAsync();

        await store.Received(1).TryCompleteAsync(done.Id, 3, DeviceModelJobStates.Done, null, done.ModelEventId, Arg.Any<CancellationToken>());
        await store.Received(1).ScheduleRetryAsync(failed.Id, 4, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await store.Received(1).TryCompleteAsync(unended.Id, 5, DeviceModelJobStates.Failed, "handler-failed", null, Arg.Any<CancellationToken>());
        await store.Received(1).TryCompleteAsync(broken.Id, 6, DeviceModelJobStates.Failed, "handler-failed", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_log_of_a_failed_job_says_when_it_is_tried_again()
    {
        var job = Claimed(Job(), 3);
        Due(job);
        ScanOf(job).ThrowsAsync(new InvalidOperationException("scan failed"));

        await DrainAsync();

        logger.Entries.Should().ContainSingle().Which.Message.Should().Contain("attempt 3").And.Contain("00:00:40");
    }

    [Fact]
    public async Task The_log_of_a_failed_redescribe_promises_no_retry()
    {
        var job = Claimed(RedescribeJob(), 1);
        Due(job);
        redescribe.HandleAsync(job, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("plugin broke"));

        await DrainAsync();

        logger.Entries.Should().ContainSingle().Which.Message.Should().Contain("attempt 1").And.NotContain("again");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_outcome_that_cannot_be_stored_fails_the_run(bool handlerFails)
    {
        var job = Job();
        Due(job, Job());
        var down = new InvalidOperationException("database unavailable");
        if (handlerFails) ScanOf(job).ThrowsAsync(new InvalidOperationException("scan failed"));
        store.TryCompleteAsync(default, default, default!, default, default, default).ThrowsAsyncForAnyArgs(down);
        store.ScheduleRetryAsync(default, default, default, default).ThrowsAsyncForAnyArgs(down);

        var run = DrainAsync;

        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(down);
        await store.ReceivedWithAnyArgs(1).TryClaimAsync(default!, default);
    }

    [Fact]
    public async Task A_redescribe_whose_handler_did_not_end_it_is_failed()
    {
        var job = RedescribeJob();
        Due(job);

        await DrainAsync();

        await redescribe.Received(1).HandleAsync(job, Arg.Any<CancellationToken>());
        await store.Received(1).TryCompleteAsync(job.Id, job.Attempts, "failed", "handler-failed", null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, "handler-failed")]
    [InlineData(true, "not-supported")]
    public async Task A_redescribe_whose_handler_threw_is_failed_and_not_retried(bool unsupported, string reason)
    {
        var job = RedescribeJob();
        Due(job);
        redescribe.HandleAsync(job, Arg.Any<CancellationToken>())
            .ThrowsAsync(unsupported ? new NotSupportedException() : new InvalidOperationException("plugin broke"));

        await DrainAsync();

        await store.Received(1).TryCompleteAsync(job.Id, job.Attempts, DeviceModelJobStates.Failed, reason, null, Arg.Any<CancellationToken>());
        await store.DidNotReceiveWithAnyArgs().ScheduleRetryAsync(default, default, default, default);
    }

    [Fact]
    public async Task A_stop_leaves_the_job_as_it_is()
    {
        var job = Job();
        Due(job);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ScanOf(job).Returns(async call =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
        });
        using var stop = new CancellationTokenSource();

        var run = Runner().DrainAsync(Kinds, stop.Token);
        await started.Task;
        await stop.CancelAsync();

        var ended = () => run;
        await ended.Should().ThrowAsync<OperationCanceledException>();
        await store.DidNotReceiveWithAnyArgs().TryCompleteAsync(default, default, default!, default, default, default);
        await store.DidNotReceiveWithAnyArgs().ScheduleRetryAsync(default, default, default, default);
    }

    [Fact]
    public async Task A_settle_row_scans_the_whole_device_with_structural_severity_and_completes()
    {
        var job = DeviceModelJob.NewSettle(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        Due(job);

        await DrainAsync();

        await revalidator.Received(1).RevalidateDeviceAsync(job.DeviceId, RevalidationMode.Structural, null, null, ModelScanKind.JobTableRow, Arg.Any<CancellationToken>());
        await store.Received(1).TryCompleteAsync(job.Id, job.Attempts, DeviceModelJobStates.Done, null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_passthrough_row_keeps_passthrough_severity_and_its_changed_keys()
    {
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null, null,
            ["light.isOn"], DateTimeOffset.UtcNow);
        Due(job);

        await DrainAsync();

        await revalidator.Received(1).RevalidateDeviceAsync(job.DeviceId, RevalidationMode.Passthrough, null,
            Arg.Is<IReadOnlySet<string>?>(keys => keys != null && keys.SetEquals(new[] { "light.isOn" })), ModelScanKind.JobTableRow, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_passthrough_row_without_changed_keys_scans_every_key()
    {
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null, null,
            null, DateTimeOffset.UtcNow);
        Due(job);

        await DrainAsync();

        await revalidator.Received(1).RevalidateDeviceAsync(job.DeviceId, RevalidationMode.Passthrough, null, null,
            ModelScanKind.JobTableRow, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_two_steps_take_every_kind_of_job_between_them_and_a_redescribe_has_its_own()
    {
        var claimed = new List<IReadOnlyCollection<string>>();
        store.TryClaimAsync(Arg.Do<IReadOnlyCollection<string>>(claimed.Add), Arg.Any<CancellationToken>())
            .Returns((DeviceModelJob?)null);

        var jobs = await new DeviceModelJobsStep(Runner()).RunAsync(CancellationToken.None);
        var redescribes = await new DeviceRedescribeStep(Runner()).RunAsync(CancellationToken.None);

        jobs.Should().BeOfType<StepOutcome.Done>();
        redescribes.Should().BeOfType<StepOutcome.Done>();
        claimed.Should().HaveCount(2);
        claimed[0].Should().BeEquivalentTo(DeviceModelJobKinds.Revalidate, DeviceModelJobKinds.Settle, DeviceModelJobKinds.Collapse);
        claimed[1].Should().BeEquivalentTo(DeviceModelJobKinds.Redescribe);
    }

    [Fact]
    public async Task A_failed_settle_scan_is_retried_like_any_revalidation()
    {
        var job = DeviceModelJob.NewSettle(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        Due(job);
        ScanOf(job).ThrowsAsync(new InvalidOperationException("scan failed"));

        await DrainAsync();

        await store.Received(1).ScheduleRetryAsync(job.Id, job.Attempts, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(3, 40)]
    [InlineData(100, 3600)]
    public async Task Revalidation_retry_delay_doubles_and_is_capped(int attempts, int seconds)
    {
        var job = Job();
        Claimed(job, attempts);
        Due(job);
        ScanOf(job).ThrowsAsync(new InvalidOperationException());

        await DrainAsync();

        await store.Received(1).ScheduleRetryAsync(job.Id, job.Attempts, TimeSpan.FromSeconds(seconds), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_collapse_job_runs_its_handler_and_completes_with_the_event_it_recorded()
    {
        var job = CollapseJob();
        var eventId = Guid.NewGuid();
        Due(job);
        collapse.HandleAsync(job, Arg.Any<CancellationToken>()).Returns(eventId);

        await DrainAsync();

        await store.Received(1).TryCompleteAsync(job.Id, job.Attempts, DeviceModelJobStates.Done, null, eventId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_collapse_job_is_retried_with_a_capped_delay_and_never_failed()
    {
        var job = CollapseJob();
        Claimed(job, 100);
        Due(job);
        CollapseFails(job);

        await DrainAsync();

        await store.Received(1).ScheduleRetryAsync(job.Id, job.Attempts, TimeSpan.FromSeconds(3600), Arg.Any<CancellationToken>());
        await store.DidNotReceiveWithAnyArgs().TryCompleteAsync(default, default, default!, default, default, default);
    }

    [Fact]
    public async Task A_failed_collapse_attempt_reports_its_error_to_the_stuck_alert_after_the_retry_is_scheduled()
    {
        var job = CollapseJob();
        Due(job);
        CollapseFails(job);
        store.ScheduleRetryAsync(job.Id, job.Attempts, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(DeviceModelJobRetryOutcome.Requeued);

        await DrainAsync();

        Received.InOrder(() =>
        {
            store.ScheduleRetryAsync(job.Id, job.Attempts, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
            stuck.RaiseAsync(job, "sources changed", Arg.Any<CancellationToken>());
        });
        await stuck.DidNotReceiveWithAnyArgs().ClearAsync(default!, default);
    }

    [Theory]
    [InlineData(DeviceModelJobRetryOutcome.NotRunning)]
    [InlineData(DeviceModelJobRetryOutcome.Merged)]
    public async Task A_failed_collapse_attempt_that_did_not_requeue_its_row_raises_no_stuck_alert(DeviceModelJobRetryOutcome outcome)
    {
        var job = CollapseJob();
        Due(job);
        CollapseFails(job);
        store.ScheduleRetryAsync(job.Id, job.Attempts, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(outcome);

        await DrainAsync();

        await stuck.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default!, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_completed_collapse_clears_the_stuck_alert_whether_or_not_it_had_anything_to_apply(bool applied)
    {
        var job = CollapseJob();
        Due(job);
        collapse.HandleAsync(job, Arg.Any<CancellationToken>()).Returns(applied ? Guid.NewGuid() : (Guid?)null);

        await DrainAsync();

        await stuck.Received(1).ClearAsync(job, Arg.Any<CancellationToken>());
        await stuck.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default!, default);
    }

    private Task DrainAsync() => Runner().DrainAsync(Kinds, CancellationToken.None);

    private DeviceModelJobRunner Runner()
    {
        var services = new ServiceCollection()
            .AddSingleton(store).AddSingleton(revalidator).AddSingleton(redescribe).AddSingleton(collapse).AddSingleton(stuck)
            .BuildServiceProvider();
        return new DeviceModelJobRunner(services.GetRequiredService<IServiceScopeFactory>(), logger);
    }

    private void Due(params DeviceModelJob[] jobs) =>
        store.TryClaimAsync(default!, default).ReturnsForAnyArgs(jobs[0], [.. jobs.Skip(1), null]);

    private Task ScanOf(DeviceModelJob job) =>
        revalidator.RevalidateDeviceAsync(job.DeviceId, Arg.Any<RevalidationMode>(), Arg.Any<Guid?>(),
            Arg.Any<IReadOnlySet<string>?>(), Arg.Any<ModelScanKind>(), Arg.Any<CancellationToken>());

    private void CollapseFails(DeviceModelJob job) =>
        collapse.HandleAsync(job, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("sources changed"));

    private static DeviceModelJob Claimed(DeviceModelJob job, int attempts)
    {
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Attempts))!.SetValue(job, attempts);
        return job;
    }

    private static DeviceModelJob CollapseJob()
        => new(Guid.NewGuid(), DeviceModelJobKinds.Collapse, Guid.NewGuid(), Guid.NewGuid(), "{}", null, null, null, DateTimeOffset.UtcNow);

    private static DeviceModelJob RedescribeJob()
        => new(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, Guid.NewGuid(), Guid.NewGuid(), "{}", Guid.NewGuid(), null, [], DateTimeOffset.UtcNow);

    private static DeviceModelJob Job()
        => new(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, Guid.NewGuid(), "{}", null, Guid.NewGuid(), [], DateTimeOffset.UtcNow);
}
