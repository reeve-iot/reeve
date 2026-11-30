using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class ParkedSleepRowTests : IDisposable
{
    private readonly List<TestDomainMetrics.SuspensionProbe> probes = [];
    private readonly List<ReeveDbContext> seeded = [];

    public void Dispose()
    {
        foreach (var probe in probes) probe.Dispose();
        foreach (var db in seeded) db.Dispose();
    }

    private (WorkflowSuspensionService Service, TestDomainMetrics.SuspensionProbe Metrics,
        IServiceScopeFactory ScopeFactory, ReeveDbContext SeedDb) Wire(
        string dbName, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
    {
        var seedDb = TestDbContextFactory.Create(dbName);
        seeded.Add(seedDb);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var scopedDb = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
            var provider = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(provider, scopedDb);
            provider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());
            if (interceptor is not null)
            {
                var intercepted = WorkflowContextForTests.Over(scopedDb.Database.GetConnectionString()!, interceptor);
                provider.GetService(typeof(ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext)).Returns(intercepted);
            }

            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            scope.When(s => s.Dispose()).Do(_ => scopedDb.Dispose());
            return scope;
        });

        var (metrics, probe) = TestDomainMetrics.CreateProbed();
        probes.Add(probe);
        return (new WorkflowSuspensionService(
            scopeFactory, metrics, new NullLogger<WorkflowSuspensionService>()), probe, scopeFactory, seedDb);
    }

    private static async Task TakeAsync(IServiceScopeFactory scopeFactory, Guid suspensionId)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
        await db.WorkflowSuspensions
            .Where(row => row.Id == suspensionId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(s => s.Status, WorkflowSuspensionStatus.Resumed)
                .SetProperty(s => s.ResolvedAtUtc, DateTimeOffset.UtcNow));
    }

    private static async Task<(Guid WorkflowId, Guid ExecutionLogId)> SeedRunAsync(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var now = DateTimeOffset.UtcNow;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "SleepPark", null, "{}", null, null, true, userId, now);
        await db.SeedWorkflowAsync(workflow);

        var executionLogId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(
            executionLogId, null, workflow.Id, workflow.CurrentVersionId!.Value, null,
            WorkflowExecutionStatus.Running, now, 1));
        await db.SaveBothAsync();

        return (workflow.Id, executionLogId);
    }

    private static SuspendRequest ARow(
        Guid workflowId, Guid executionLogId, WorkflowSuspensionKind kind,
        Guid? stateRow = null, DateTimeOffset? timeoutAt = null, string blockId = "sleeper",
        DateTimeOffset? suspendedAt = null, string configJson = """{"durationMs":600000}""") => new()
        {
            ExecutionLogId = executionLogId,
            WorkflowId = workflowId,
            BlockId = blockId,
            Kind = kind,
            ConfigJson = configJson,
            StatePayloadJson = JsonSerializer.Serialize(new WorkflowSuspensionStatePayload
            {
                VariablesJson = "{}",
                PreviousOutputsJson = "{}",
                TriggerEnvelopeJson = "{}",
                ExecutionStateId = stateRow
            }, WorkflowGraphHelpers.JsonOptions),
            SuspendedAtUtc = suspendedAt ?? DateTimeOffset.UtcNow,
            TimeoutAtUtc = timeoutAt ?? DateTimeOffset.UtcNow.AddMinutes(10)
        };

    private static List<(string Kind, string Outcome)> ResolvedKinds(TestDomainMetrics.SuspensionProbe metrics) =>
        [.. metrics.Resolved];

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_cancel_counts_the_sleep_only_when_the_caller_found_the_state_row_parked(
        bool stateRowWasSuspended, int resolved)
    {
        var wired = Wire(nameof(A_cancel_counts_the_sleep_only_when_the_caller_found_the_state_row_parked) + stateRowWasSuspended);
        var run = await SeedRunAsync(wired.SeedDb);
        var stateRow = Guid.NewGuid();
        await wired.Service.SuspendAsync(
            ARow(run.WorkflowId, run.ExecutionLogId, WorkflowSuspensionKind.Sleep, stateRow));

        var cancelled = await wired.Service.CancelParksOfStateRowAsync(
            run.WorkflowId, stateRow, stateRowWasSuspended, ParkedRunJournalEnding.CancelledByUser);

        cancelled.Should().ContainSingle("the row is parked, so it is a candidate either way");
        ResolvedKinds(wired.Metrics).Should().Equal(Enumerable.Repeat(
            (DomainMetrics.SuspensionKindLabel.Sleep, DomainMetrics.SuspensionOutcomeLabel.Cancelled), resolved));
    }

    [Fact]
    public async Task A_sleep_a_wake_takes_while_it_is_being_cancelled_is_still_cancelled()
    {
        var wake = new TakeBeforeTheCancelLands();
        var wired = Wire(nameof(A_sleep_a_wake_takes_while_it_is_being_cancelled_is_still_cancelled), wake);
        var run = await SeedRunAsync(wired.SeedDb);
        var stateRow = Guid.NewGuid();
        var parked = await wired.Service.SuspendAsync(
            ARow(run.WorkflowId, run.ExecutionLogId, WorkflowSuspensionKind.Sleep, stateRow));

        var ended = await wired.Service.CancelParksOfStateRowAsync(
            run.WorkflowId, stateRow, stateRowWasSuspended: true, ParkedRunJournalEnding.CancelledByUser);

        wake.Took.Should().BeTrue("the race this test is about has to have happened");
        ended.Select(row => row.Id).Should().Equal(parked.Id);
        (await wired.Service.GetByIdAsync(parked.Id))!.Status.Should().Be(WorkflowSuspensionStatus.Cancelled);

        ResolvedKinds(wired.Metrics).Should().Equal(
            (DomainMetrics.SuspensionKindLabel.Sleep, DomainMetrics.SuspensionOutcomeLabel.Cancelled));
    }

    private sealed class TakeBeforeTheCancelLands : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Took { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Took && command.CommandText.Contains("UPDATE automation.workflow_suspensions")
                && command.Parameters.Cast<System.Data.Common.DbParameter>().Any(p => Equals(p.Value, "Cancelled")))
            {
                Took = true;
                await using var take = command.Connection!.CreateCommand();
                take.Transaction = command.Transaction;
                take.CommandText = "UPDATE automation.workflow_suspensions SET status = 'Resumed' WHERE status = 'Suspended'";
                await take.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task The_suspension_seam_answers_what_a_run_asleep_is()
    {
        var wired = Wire(nameof(The_suspension_seam_answers_what_a_run_asleep_is));
        var run = await SeedRunAsync(wired.SeedDb);
        var seam = new ReeveWorkflowSuspensionStore(
            wired.Service,
            new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionStore(
                wired.ScopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All));
        var sleep = await wired.Service.SuspendAsync(
            ARow(run.WorkflowId, run.ExecutionLogId, WorkflowSuspensionKind.Sleep));

        (await seam.HasParkedSleepAsync(run.WorkflowId, CancellationToken.None))
            .Should().BeTrue("a Single fire is skipped while one of its runs is parked on a sleep");
        (await seam.ListParkedSleepsAsync(run.WorkflowId, CancellationToken.None))
            .Select(parked => parked.SuspensionId).Should().Contain(sleep.Id);

        (await seam.CancelParkedSleepAsync(sleep.Id, CancellationToken.None)).Should().BeTrue();

        (await seam.HasParkedSleepAsync(run.WorkflowId, CancellationToken.None))
            .Should().BeFalse("a Restart cancels the sleeper it supersedes, one run at a time");
    }

    [Fact]
    public async Task A_sleep_still_parked_is_ended_and_another_runs_is_not()
    {
        var wired = Wire(nameof(A_sleep_still_parked_is_ended_and_another_runs_is_not));
        var run = await SeedRunAsync(wired.SeedDb);
        var other = await SeedRunAsync(wired.SeedDb);
        var stateRow = Guid.NewGuid();
        var parked = await wired.Service.SuspendAsync(
            ARow(run.WorkflowId, run.ExecutionLogId, WorkflowSuspensionKind.Sleep, stateRow));
        var anotherRun = await wired.Service.SuspendAsync(
            ARow(other.WorkflowId, other.ExecutionLogId, WorkflowSuspensionKind.Sleep, Guid.NewGuid()));

        var ended = await wired.Service.CancelParksOfStateRowAsync(
            run.WorkflowId, stateRow, stateRowWasSuspended: true, ParkedRunJournalEnding.CancelledByUser);

        ended.Select(row => row.Id).Should().Equal(parked.Id);
        (await wired.Service.GetByIdAsync(parked.Id))!.Status.Should().Be(WorkflowSuspensionStatus.Cancelled);
        (await wired.Service.GetByIdAsync(anotherRun.Id))!.Status.Should().Be(WorkflowSuspensionStatus.Suspended,
            "another run is not this cancel's to end");
    }

    [Fact]
    public async Task A_sleep_the_run_already_woke_from_keeps_its_outcome()
    {
        var wired = Wire(nameof(A_sleep_the_run_already_woke_from_keeps_its_outcome));
        var run = await SeedRunAsync(wired.SeedDb);
        var stateRow = Guid.NewGuid();
        var earlier = DateTimeOffset.UtcNow.AddMinutes(-20);
        var wokenFrom = await wired.Service.SuspendAsync(ARow(
            run.WorkflowId, run.ExecutionLogId, WorkflowSuspensionKind.Sleep, stateRow, blockId: "first-sleep",
            suspendedAt: earlier));
        await TakeAsync(wired.ScopeFactory, wokenFrom.Id);
        var parkedNow = await wired.Service.SuspendAsync(ARow(
            run.WorkflowId, run.ExecutionLogId, WorkflowSuspensionKind.Sleep, stateRow, blockId: "second-sleep"));

        var ended = await wired.Service.CancelParksOfStateRowAsync(
            run.WorkflowId, stateRow, stateRowWasSuspended: true, ParkedRunJournalEnding.CancelledByUser);

        ended.Select(row => row.Id).Should().Equal(parkedNow.Id);
        (await wired.Service.GetByIdAsync(wokenFrom.Id))!.Status.Should().Be(WorkflowSuspensionStatus.Resumed);
    }

    [Theory]
    [InlineData(true, WorkflowSuspensionStatus.Cancelled)]
    [InlineData(false, WorkflowSuspensionStatus.Resumed)]
    public async Task A_taken_sleep_is_ended_only_while_its_run_is_still_parked_on_it(
        bool stateRowWasSuspended, WorkflowSuspensionStatus expected)
    {
        var wired = Wire(nameof(A_taken_sleep_is_ended_only_while_its_run_is_still_parked_on_it) + stateRowWasSuspended);
        var run = await SeedRunAsync(wired.SeedDb);
        var stateRow = Guid.NewGuid();
        var taken = await wired.Service.SuspendAsync(
            ARow(run.WorkflowId, run.ExecutionLogId, WorkflowSuspensionKind.Sleep, stateRow));
        await TakeAsync(wired.ScopeFactory, taken.Id);

        await wired.Service.CancelParksOfStateRowAsync(
            run.WorkflowId, stateRow, stateRowWasSuspended, ParkedRunJournalEnding.CancelledByUser);

        (await wired.Service.GetByIdAsync(taken.Id))!.Status.Should().Be(expected);
    }

    public static TheoryData<WorkflowSuspensionKind, string, int, string> ParkKinds => new()
    {
        { WorkflowSuspensionKind.Sleep, """{"durationMs":600000}""", 0, DomainMetrics.SuspensionKindLabel.Sleep },
        { WorkflowSuspensionKind.Predicate, """{"input":"Predicate","keys":["lamp","lamp/brightness"]}""", 2, DomainMetrics.SuspensionKindLabel.Property },
        { WorkflowSuspensionKind.WaitForTrigger, """{"triggerIds":["door-opened"]}""", 1, DomainMetrics.SuspensionKindLabel.Trigger },
        { WorkflowSuspensionKind.WaitTemplate, """{"input":"Condition","expression":"true"}""", 0, DomainMetrics.SuspensionKindLabel.Template },
        { WorkflowSuspensionKind.SubWorkflow, """{"childExecutionLogId":"6d1c7f1e-0000-4000-8000-000000000001"}""", 0, DomainMetrics.SuspensionKindLabel.SubWorkflow },
    };

    [Theory]
    [MemberData(nameof(ParkKinds))]
    public async Task A_cancel_ends_the_park_and_its_history_entry_at_once_whatever_the_run_waits_on(
        WorkflowSuspensionKind kind, string configJson, int dependencyKeys, string metricLabel)
    {
        var wired = Wire(nameof(A_cancel_ends_the_park_and_its_history_entry_at_once_whatever_the_run_waits_on) + kind);
        var run = await SeedRunAsync(wired.SeedDb);
        var stateRow = Guid.NewGuid();
        var parked = await wired.Service.SuspendAsync(ARow(
            run.WorkflowId, run.ExecutionLogId, kind, stateRow, timeoutAt: DateTimeOffset.UtcNow.AddHours(6),
            blockId: "waiter", configJson: configJson));
        using (var seeded = wired.ScopeFactory.CreateScope())
        {
            var keyDb = seeded.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
            (await keyDb.WorkflowSuspensionDependencyKeys.CountAsync(key => key.SuspensionId == parked.Id))
                .Should().Be(dependencyKeys, "the waker indexes the wait by these keys while it is parked");
        }
        var before = DateTimeOffset.UtcNow;

        var ended = await wired.Service.CancelParksOfStateRowAsync(
            run.WorkflowId, stateRow, stateRowWasSuspended: true, ParkedRunJournalEnding.CancelledByUser);

        ended.Select(row => row.Id).Should().Equal(parked.Id);
        (await wired.Service.GetByIdAsync(parked.Id))!.Status.Should().Be(WorkflowSuspensionStatus.Cancelled);

        using var scope = wired.ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
        var entry = await db.WorkflowExecutionLogs.AsNoTracking().SingleAsync(log => log.Id == run.ExecutionLogId);
        entry.Status.Should().Be(WorkflowExecutionStatus.Cancelled);
        entry.CompletedAtUtc.Should().NotBeNull().And.BeOnOrAfter(before)
            .And.BeBefore(parked.TimeoutAtUtc, "the entry ends when the user cancels, not when the wait would have timed out");
        entry.ErrorMessage.Should().Be(ParkedRunJournalEnding.CancelledByUser.Reason);
        (await db.WorkflowSuspensionDependencyKeys.AnyAsync(key => key.SuspensionId == parked.Id))
            .Should().BeFalse("a cancelled wait is no longer something an event can wake");
        ResolvedKinds(wired.Metrics).Should().Equal((metricLabel, DomainMetrics.SuspensionOutcomeLabel.Cancelled));
    }

    [Theory]
    [InlineData(WorkflowSuspensionStatus.Resumed)]
    [InlineData(WorkflowSuspensionStatus.TimedOut)]
    public async Task A_property_wait_a_waker_took_but_has_not_re_entered_is_ended_while_its_run_is_parked(
        WorkflowSuspensionStatus takenAs)
    {
        var wired = Wire(nameof(A_property_wait_a_waker_took_but_has_not_re_entered_is_ended_while_its_run_is_parked) + takenAs);
        var run = await SeedRunAsync(wired.SeedDb);
        var stateRow = Guid.NewGuid();
        var taken = await wired.Service.SuspendAsync(ARow(
            run.WorkflowId, run.ExecutionLogId, WorkflowSuspensionKind.Predicate, stateRow, blockId: "waiter",
            configJson: """{"input":"Predicate","keys":["lamp"]}"""));
        using (var scope = wired.ScopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowDbContext>();
            await db.WorkflowSuspensions.Where(row => row.Id == taken.Id)
                .ExecuteUpdateAsync(row => row
                    .SetProperty(s => s.Status, takenAs)
                    .SetProperty(s => s.ResolvedAtUtc, DateTimeOffset.UtcNow));
        }

        var ended = await wired.Service.CancelParksOfStateRowAsync(
            run.WorkflowId, stateRow, stateRowWasSuspended: true, ParkedRunJournalEnding.CancelledByUser);

        ended.Select(row => row.Id).Should().Equal(taken.Id);
        (await wired.Service.GetByIdAsync(taken.Id))!.Status.Should().Be(WorkflowSuspensionStatus.Cancelled);
    }
}
