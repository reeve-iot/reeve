#pragma warning disable RWMACHINE001

using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Grains;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowGrainTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private WorkflowGrainWorld world = null!;

    public async ValueTask InitializeAsync() => world = await WorkflowGrainWorld.StartAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_parallel_start_is_granted_told_to_run_and_covered_by_the_backstop()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Parallel, maxConcurrentRuns: 2);
        (await world.Workflow(workflowId).Open(null)).Should().Be(WorkflowStartOpening.Opened);
        var run = await world.AdmitAsync(workflowId);

        var answer = await world.Workflow(workflowId).Admit(run);

        answer.Should().BeOfType<WorkflowStartAnswer.Started>();
        await world.Signals.NextRunAsync(run);
        (await world.HistoryOpenedAsync(run)).Should().BeTrue();
        (await world.ReminderCountAsync()).Should().Be(1);
        AssertCountedOnce();

        await world.Workflow(workflowId).Reconcile();

        AssertCountedOnce();

        void AssertCountedOnce()
        {
            world.Metrics.Received(1).RecordExecutionStarted();
            world.Metrics.Received(1).RecordSupersession(workflowId, "Parallel", "started");
            world.Audit.Events.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task A_second_single_start_is_skipped_and_its_row_is_gone()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Single);
        await StartAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);

        var answer = await world.Workflow(workflowId).Admit(second);

        answer.Should().Be(new WorkflowStartAnswer.Refused("skipped", "single_mode_already_running"));
        (await world.RowAsync(second)).Should().BeNull();
        (await world.Workflow(workflowId).Admit(second)).Should().Be(answer);
        AuditOf(WorkflowAuditEventKinds.RunSkipped).Should().ContainSingle()
            .Which.Should().Be(("Single", 1, "Drop", "skipped", "single_mode_already_running"));
        world.Metrics.Received(1).RecordSupersession(workflowId, "Single", "skipped");
    }

    [Fact]
    public async Task A_refusal_whose_audit_fails_is_still_answered()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Single);
        await StartAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);
        world.Audit.Fails = true;

        var answer = await world.Workflow(workflowId).Admit(second);

        answer.Should().Be(new WorkflowStartAnswer.Refused("skipped", "single_mode_already_running"));
        AuditOf(WorkflowAuditEventKinds.RunSkipped).Should().ContainSingle();
        world.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Information
            && entry.Message.Contains($"{second} not started: mode=Single outcome=skipped reason=single_mode_already_running", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_single_start_beside_a_sleeping_run_is_skipped_for_the_sleep()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Single);
        var first = await StartAsync(workflowId);
        await world.ParkOnSleepAsync(first);
        var second = await world.AdmitAsync(workflowId);

        var answer = await world.Workflow(workflowId).Admit(second);

        answer.Should().Be(new WorkflowStartAnswer.Refused("skipped", "single_mode_parked_sleep"));
    }

    [Fact]
    public async Task Queued_starts_are_promoted_in_admission_order_as_places_are_released()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        var grain = world.Workflow(workflowId);
        var first = await StartAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);
        var third = await world.AdmitAsync(workflowId);
        (await grain.Admit(second)).Should().BeOfType<WorkflowStartAnswer.Queued>();
        (await grain.Admit(third)).Should().BeOfType<WorkflowStartAnswer.Queued>();
        (await grain.Admit(second)).Should().BeOfType<WorkflowStartAnswer.Queued>();

        await world.FinishAsync(first);
        await grain.PlaceReleased();
        await world.Signals.NextRunAsync(second);
        (await world.RowAsync(third))!.State.Should().Be(MachineRunState.Queued);

        await world.FinishAsync(second);
        await grain.PlaceReleased();
        await world.Signals.NextRunAsync(third);
        (await world.RowAsync(third))!.State.Should().Be(MachineRunState.Running);
        world.Metrics.Received(2).RecordSupersession(workflowId, "Queued", "queued");
        world.Metrics.Received(3).RecordExecutionStarted();
        world.Metrics.Received(1).RecordSupersession(workflowId, "Queued", "started");
        var promoted = ("Queued", 1, "Drop", "queued", "queued_then_started");
        AuditOf(WorkflowAuditEventKinds.RunQueued).Should().Equal(promoted, promoted);
    }

    [Theory]
    [InlineData(WorkflowOverflowBehavior.Drop, "dropped")]
    [InlineData(WorkflowOverflowBehavior.Log, "dropped")]
    [InlineData(WorkflowOverflowBehavior.Error, "errored")]
    public async Task A_start_that_finds_the_queue_full_is_refused_as_the_overflow_behavior_says(
        WorkflowOverflowBehavior overflow, string outcome)
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued, maxQueuedRuns: 1, overflow: overflow);
        await StartAsync(workflowId);
        var queued = await world.AdmitAsync(workflowId);
        await world.Workflow(workflowId).Admit(queued);
        var third = await world.AdmitAsync(workflowId);

        var answer = await world.Workflow(workflowId).Admit(third);

        answer.Should().Be(new WorkflowStartAnswer.Refused(outcome, "queue_full"));
        world.Metrics.Received(1).RecordSupersession(workflowId, "Queued", outcome);
        var reason = overflow == WorkflowOverflowBehavior.Error
            ? $"Workflow '{workflowId}' rejected trigger in Queued mode: queue_full. "
              + "Increase MaxConcurrentRuns/MaxQueuedRuns or change OverflowBehavior to Drop or Log."
            : "queue_full";
        AuditOf(WorkflowAuditEventKinds.RunDropped).Should().ContainSingle()
            .Which.Should().Be(("Queued", 1, overflow.ToString(), outcome, reason));
        world.Logs.Entries
            .Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("overflow=Log", StringComparison.Ordinal))
            .Should().Be(overflow == WorkflowOverflowBehavior.Log ? 1 : 0);
    }

    [Fact]
    public async Task A_restart_start_waits_until_the_run_it_cancels_has_finished()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Restart);
        var grain = world.Workflow(workflowId);
        var first = await StartAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);

        (await grain.Admit(second)).Should().BeOfType<WorkflowStartAnswer.RestartPending>();
        await world.Signals.NextCancelAsync(first);
        AuditOf(WorkflowAuditEventKinds.RunRestarted).Should().BeEmpty();
        await world.FinishAsync(first);
        await grain.PlaceReleased();

        await world.Signals.NextRunAsync(second);
        world.Metrics.Received(1).RecordSupersession(workflowId, "Restart", "restarted");
        world.Metrics.Received(2).RecordSupersession(workflowId, "Restart", "started");
        AuditOf(WorkflowAuditEventKinds.RunRestarted).Should().ContainSingle()
            .Which.Should().Be(("Restart", 1, "Drop", "restarted", "restart_mode_supersession"));
    }

    [Fact]
    public async Task A_newer_restart_start_takes_the_place_of_the_one_that_waits()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Restart);
        var grain = world.Workflow(workflowId);
        var first = await StartAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);
        await grain.Admit(second);
        var third = await world.AdmitAsync(workflowId);

        (await grain.Admit(third)).Should().BeOfType<WorkflowStartAnswer.RestartPending>();

        (await world.RowAsync(second)).Should().BeNull();
        var refused = (await grain.Admit(second)).Should().BeOfType<WorkflowStartAnswer.Refused>().Subject;
        refused.Outcome.Should().Be("skipped");
        refused.Reason.Should().NotBeNullOrEmpty();
        world.Metrics.Received(1).RecordSupersession(workflowId, "Restart", "skipped");
        AuditOf(WorkflowAuditEventKinds.RunSkipped).Should().ContainSingle()
            .Which.Reason.Should().Be(refused.Reason);
        world.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Information
            && entry.Message.Contains($"{second} not started: mode=Restart outcome=skipped reason={refused.Reason}", StringComparison.Ordinal));
        await world.FinishAsync(first);
        await grain.PlaceReleased();
        await world.Signals.NextRunAsync(third);
    }

    [Fact]
    public async Task A_row_whose_front_door_died_is_decided_at_the_tick()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Parallel);
        await world.Workflow(workflowId).Open(null);
        var run = await world.AdmitAsync(workflowId);

        await world.TickAsync(workflowId);

        await world.Signals.NextRunAsync(run);
        (await world.RowAsync(run))!.State.Should().Be(MachineRunState.Running);
    }

    [Fact]
    public async Task A_queued_run_is_promoted_by_a_new_activation_of_the_workflow()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        var first = await StartAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);
        await world.Workflow(workflowId).Admit(second);
        var grain = world.Workflow(workflowId).GetGrainId();
        var address = await world.Grains.GetGrain<IManagementGrain>(0).GetActivationAddress(world.Workflow(workflowId));
        var holder = world.Cluster.Silos.Single(silo =>
            silo.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress.Equals(address));

        await world.Cluster.StopGracefullyAsync(holder);
        await world.FinishAsync(first);
        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    await world.Grains.GetGrain<IWorkflowGrain>(grain.GetGuidKey()).Reconcile();
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            },
            Generous,
            "the workflow grain was not activated again on the remaining silo");

        await world.Signals.NextRunAsync(second);
    }

    [Fact]
    public async Task A_tick_with_nothing_to_do_disarms_the_backstop_except_right_after_an_open()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Parallel);
        await world.Workflow(workflowId).Open(null);

        await world.TickAsync(workflowId);
        (await world.ReminderCountAsync()).Should().Be(1);
        await world.TickAsync(workflowId);
        (await world.ReminderCountAsync()).Should().Be(0);

        await world.Workflow(workflowId).Reconcile();
        (await world.ReminderCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task The_backstop_stays_while_a_run_is_running_or_queued()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        var first = await StartAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);
        await world.Workflow(workflowId).Admit(second);

        await world.TickAsync(workflowId);
        await world.TickAsync(workflowId);

        (await world.ReminderCountAsync()).Should().Be(1);
        await world.FinishAsync(first);
        await world.TickAsync(workflowId);
        (await world.ReminderCountAsync()).Should().Be(1);
        await world.FinishAsync(second);
        await world.TickAsync(workflowId);
        (await world.ReminderCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_tick_repeats_run_for_a_running_row_and_cancel_for_a_superseded_one()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Restart);
        var first = await StartAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);
        await world.Workflow(workflowId).Admit(second);
        await world.Signals.NextCancelAsync(first);
        await world.Signals.NextRunAsync(first);
        await world.Signals.NextRunAsync(first);

        await world.TickAsync(workflowId);

        await world.Signals.NextCancelAsync(first);
        await world.Signals.NextRunAsync(first);
    }

    [Fact]
    public async Task A_cancel_ends_a_waiting_run_and_is_forwarded_to_a_running_one()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Queued);
        var grain = world.Workflow(workflowId);
        var running = await StartAsync(workflowId);
        var queued = await world.AdmitAsync(workflowId);
        await grain.Admit(queued);

        (await grain.Cancel(queued)).Should().Be(WorkflowCancelAnswer.Cancelled);
        (await grain.Cancel(running)).Should().Be(WorkflowCancelAnswer.ForwardedToRun);
        await world.Signals.NextCancelAsync(running);
        (await grain.Cancel(queued)).Should().Be(WorkflowCancelAnswer.AlreadyFinished);
        (await grain.Cancel(Guid.NewGuid())).Should().Be(WorkflowCancelAnswer.Missing);
    }

    [Fact]
    public async Task A_start_cancelled_before_it_got_a_place_is_answered_as_cancelled()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Parallel);
        var run = await world.AdmitAsync(workflowId);
        await world.Workflow(workflowId).Cancel(run);

        var answer = await world.Workflow(workflowId).Admit(run);

        answer.Should().BeOfType<WorkflowStartAnswer.Cancelled>();
    }

    [Fact]
    public async Task A_second_fire_with_the_same_key_is_a_duplicate_from_any_silo()
    {
        var workflowId = Guid.NewGuid();
        var fire = new WorkflowFire("key", TimeSpan.FromHours(1), null);

        (await world.Cluster.Silos[0].Grains.GetGrain<IWorkflowGrain>(workflowId).Open(fire)).Should().Be(WorkflowStartOpening.Opened);
        (await world.Cluster.Silos[1].Grains.GetGrain<IWorkflowGrain>(workflowId).Open(fire)).Should().Be(WorkflowStartOpening.DuplicateFire);

        (await world.ReminderCountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Of_two_concurrent_single_starts_from_two_silos_exactly_one_is_started()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Single);
        var first = await world.AdmitAsync(workflowId);
        var second = await world.AdmitAsync(workflowId);

        var answers = await Task.WhenAll(
            world.Cluster.Silos[0].Grains.GetGrain<IWorkflowGrain>(workflowId).Admit(first),
            world.Cluster.Silos[1].Grains.GetGrain<IWorkflowGrain>(workflowId).Admit(second));

        answers.OfType<WorkflowStartAnswer.Started>().Should().ContainSingle();
        answers.OfType<WorkflowStartAnswer.Refused>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_run_that_does_not_exist_is_missing()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Parallel);

        var answer = await world.Workflow(workflowId).Admit(Guid.NewGuid());

        answer.Should().BeOfType<WorkflowStartAnswer.Missing>();
    }

    [Fact]
    public async Task A_boot_sweep_decides_the_rows_of_every_workflow_and_goes_on_past_one_that_fails()
    {
        var failing = await world.CreateWorkflowAsync((WorkflowMode)99);
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Parallel);
        var other = await world.CreateWorkflowAsync(WorkflowMode.Parallel);
        var stuck = await world.AdmitAsync(failing);
        var run = await world.AdmitAsync(workflowId);
        var otherRun = await world.AdmitAsync(other);

        await world.Cluster.AddSiloAsync(world.Setup(silo => silo.AddWorkflowBootSweep()));

        await world.Signals.NextRunAsync(run);
        await world.Signals.NextRunAsync(otherRun);
        (await world.RowAsync(stuck))!.State.Should().Be(MachineRunState.Admitted);
        (await world.ReminderCountAsync()).Should().Be(3, "the backstop is armed before the kernel is asked, also for the workflow it fails on");
    }

    [Fact]
    public async Task A_cancel_that_the_run_grain_throws_on_does_not_fail_the_start()
    {
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Restart);
        var first = await StartAsync(workflowId);
        world.Signals.FailCancelOf(first);
        var second = await world.AdmitAsync(workflowId);

        var answer = await world.Workflow(workflowId).Admit(second);

        answer.Should().BeOfType<WorkflowStartAnswer.RestartPending>();
        await world.Signals.NextCancelAsync(first);
        await world.TickAsync(workflowId);
        await world.Signals.NextCancelAsync(first);
    }

    private async Task<Guid> StartAsync(Guid workflowId)
    {
        await world.Workflow(workflowId).Open(null);
        var run = await world.AdmitAsync(workflowId);
        (await world.Workflow(workflowId).Admit(run)).Should().BeOfType<WorkflowStartAnswer.Started>();
        return run;
    }

    private IEnumerable<(string Mode, int MaxConcurrentRuns, string Overflow, string Outcome, string Reason)> AuditOf(string kind) =>
        world.Audit.Events.Where(audit => audit.Kind == kind).Select(audit =>
        {
            var data = JsonSerializer.SerializeToElement(audit.Data);
            return (
                ((WorkflowMode)data.GetProperty("Mode").GetInt32()).ToString(),
                data.GetProperty("MaxConcurrentRuns").GetInt32(),
                data.GetProperty("OverflowBehavior").GetString()!,
                data.GetProperty("Outcome").GetString()!,
                data.GetProperty("Reason").GetString()!);
        });
}

[Collection("InfrastructureIntegration")]
public sealed class WorkflowGrainBackstopTests
{
    [Fact]
    public async Task The_stored_reminder_decides_a_row_that_nobody_asked_about()
    {
        await using var world = await WorkflowGrainWorld.StartAsync(TimeSpan.FromSeconds(1));
        var workflowId = await world.CreateWorkflowAsync(WorkflowMode.Parallel);
        var run = await world.AdmitAsync(workflowId);

        await world.Workflow(workflowId).Open(null);

        await world.Signals.NextRunAsync(run);
    }
}
