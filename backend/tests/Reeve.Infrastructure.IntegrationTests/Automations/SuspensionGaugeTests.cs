#pragma warning disable RWMACHINE001
using Microsoft.Extensions.DependencyInjection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class SuspensionGaugeTests : IDisposable
{
    private readonly List<TestDomainMetrics.SuspensionProbe> probes = [];
    private readonly List<ReeveDbContext> seeded = [];

    public void Dispose()
    {
        foreach (var probe in probes) probe.Dispose();
        foreach (var db in seeded) db.Dispose();
    }

    private static async Task TakeAsync(
        (WorkflowSuspensionService Service, TestDomainMetrics.SuspensionProbe Probe, ReeveDbContext SeedDb) wired,
        Guid suspensionId)
    {
        await using var db = WorkflowContextForTests.Over(
            wired.SeedDb.Database.GetConnectionString()!);
        await db.WorkflowSuspensions
            .Where(row => row.Id == suspensionId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(s => s.Status, WorkflowSuspensionStatus.Resumed)
                .SetProperty(s => s.ResolvedAtUtc, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task The_gauge_reports_what_the_store_holds_and_reports_every_kind()
    {
        var wired = Wire(nameof(The_gauge_reports_what_the_store_holds_and_reports_every_kind));
        var run = await SeedRunAsync(wired.SeedDb);

        wired.Probe.ScrapeActive().Should().BeEquivalentTo(new Dictionary<string, int>
        {
            [DomainMetrics.SuspensionKindLabel.Trigger] = 0,
            [DomainMetrics.SuspensionKindLabel.Template] = 0,
            [DomainMetrics.SuspensionKindLabel.Sleep] = 0,
            [DomainMetrics.SuspensionKindLabel.SubWorkflow] = 0,
            [DomainMetrics.SuspensionKindLabel.Property] = 0,
        }, "a kind with no rows reports 0 rather than going stale at its last value");

        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.Sleep, "sleeper"));
        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.WaitForTrigger, "waiter"));
        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.WaitForTrigger, "waiter-two"));
        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.WaitTemplate, "template"));
        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.WaitTemplate, "template-two"));
        var resumable = await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.WaitTemplate, "template-three"));

        wired.Probe.ScrapeActive().Should().BeEquivalentTo(new Dictionary<string, int>
        {
            [DomainMetrics.SuspensionKindLabel.Trigger] = 2,
            [DomainMetrics.SuspensionKindLabel.Template] = 3,
            [DomainMetrics.SuspensionKindLabel.Sleep] = 1,
            [DomainMetrics.SuspensionKindLabel.SubWorkflow] = 0,
            [DomainMetrics.SuspensionKindLabel.Property] = 0,
        });

        await TakeAsync(wired, resumable.Id);

        wired.Probe.ScrapeActive()[DomainMetrics.SuspensionKindLabel.Template].Should().Be(2);
    }

    [Fact]
    public async Task Parked_machine_runs_are_counted_under_the_label_of_what_they_wait_for()
    {
        var wired = Wire(nameof(Parked_machine_runs_are_counted_under_the_label_of_what_they_wait_for));
        var run = await SeedRunAsync(wired.SeedDb);
        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.Sleep, "sleeper"));
        foreach (var kind in new[] { "Sleep", "Trigger", "Recheck", "Recheck" })
        {
            await ParkMachineRunAsync(wired.SeedDb, run.WorkflowId, kind);
        }

        wired.Probe.ScrapeActive().Should().BeEquivalentTo(new Dictionary<string, int>
        {
            [DomainMetrics.SuspensionKindLabel.Trigger] = 1,
            [DomainMetrics.SuspensionKindLabel.Template] = 2,
            [DomainMetrics.SuspensionKindLabel.Sleep] = 2,
            [DomainMetrics.SuspensionKindLabel.SubWorkflow] = 0,
            [DomainMetrics.SuspensionKindLabel.Property] = 0,
        });
    }

    [Fact]
    public async Task A_run_parked_on_a_run_it_started_is_its_own_kind_on_the_gauge()
    {
        var wired = Wire(nameof(A_run_parked_on_a_run_it_started_is_its_own_kind_on_the_gauge));
        var run = await SeedRunAsync(wired.SeedDb);

        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.WaitTemplate, "template"));
        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.SubWorkflow, "sub"));
        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.SubWorkflow, "sub-two"));

        wired.Probe.ScrapeActive().Should().BeEquivalentTo(new Dictionary<string, int>
        {
            [DomainMetrics.SuspensionKindLabel.Trigger] = 0,
            [DomainMetrics.SuspensionKindLabel.Template] = 1,
            [DomainMetrics.SuspensionKindLabel.Sleep] = 0,
            [DomainMetrics.SuspensionKindLabel.SubWorkflow] = 2,
            [DomainMetrics.SuspensionKindLabel.Property] = 0,
        }, "two runs parked on runs they started are not two more template waits");
    }

    [Fact]
    public async Task A_sleep_cancelled_for_a_dead_replica_is_counted_resolved_and_leaves_the_gauge()
    {
        var wired = Wire(nameof(A_sleep_cancelled_for_a_dead_replica_is_counted_resolved_and_leaves_the_gauge));
        var run = await SeedRunAsync(wired.SeedDb);
        var stateRow = Guid.NewGuid();
        await wired.Service.SuspendAsync(ARow(run, WorkflowSuspensionKind.Sleep, "sleeper", stateRow));

        await wired.Service.CancelParksOfStateRowAsync(
            run.WorkflowId, stateRow, stateRowWasSuspended: false, ParkedRunJournalEnding.AbandonedByDeadReplica);

        wired.Probe.Resolved.Should().BeEmpty();
        wired.Probe.ScrapeActive()[DomainMetrics.SuspensionKindLabel.Sleep].Should().Be(0,
            "the row is no longer Suspended, and that is the only thing the gauge reads");
    }

    [Fact]
    public async Task A_store_that_will_not_answer_publishes_no_measurement_rather_than_zeroes()
    {
        var (metrics, probe) = TestDomainMetrics.CreateProbed();
        probes.Add(probe);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var dbName = nameof(A_store_that_will_not_answer_publishes_no_measurement_rather_than_zeroes);
        seeded.Add(TestDbContextFactory.Create(dbName));
        var answers = true;
        scopeFactory.CreateScope().Returns(_ => answers
            ? EmptyScope(dbName)
            : throw new InvalidOperationException("no database"));

        await new SuspensionGaugeInitializer(metrics, scopeFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SuspensionGaugeInitializer>.Instance)
            .StartAsync(CancellationToken.None);

        probe.ScrapeActive().Should().BeEquivalentTo(new Dictionary<string, int>
        {
            [DomainMetrics.SuspensionKindLabel.Trigger] = 0,
            [DomainMetrics.SuspensionKindLabel.Template] = 0,
            [DomainMetrics.SuspensionKindLabel.Sleep] = 0,
            [DomainMetrics.SuspensionKindLabel.SubWorkflow] = 0,
            [DomainMetrics.SuspensionKindLabel.Property] = 0,
        }, "a wired provider over an empty store reports every kind as 0");

        answers = false;
        probe.ScrapeActive().Should().BeEmpty();
    }

    private static IServiceScope EmptyScope(string dbName)
    {
        var scopedDb = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
        var provider = Substitute.For<IServiceProvider>();
        WorkflowContextForTests.ServedBy(provider, scopedDb);
        provider.GetService(typeof(IAuditWriter)).Returns(Substitute.For<IAuditWriter>());
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        scope.When(x => x.Dispose()).Do(_ => scopedDb.Dispose());
        return scope;
    }

    private (WorkflowSuspensionService Service, TestDomainMetrics.SuspensionProbe Probe,
        ReeveDbContext SeedDb) Wire(string dbName)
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
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            scope.When(s => s.Dispose()).Do(_ => scopedDb.Dispose());
            return scope;
        });

        var (metrics, probe) = TestDomainMetrics.CreateProbed();
        probes.Add(probe);
        probe.ScrapeActive().Should().BeEmpty("before StartAsync there is no provider, and /metrics is already up");

        var service = new WorkflowSuspensionService(
            scopeFactory, metrics);

        new SuspensionGaugeInitializer(metrics, scopeFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SuspensionGaugeInitializer>.Instance)
            .StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return (service, probe, seedDb);
    }

    private static async Task ParkMachineRunAsync(ReeveDbContext db, Guid workflowId, string parkedKind)
    {
        var services = new ServiceCollection();
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        await using var provider = services.BuildServiceProvider();
        var store = db.WorkflowStore();
        var version = await store.WorkflowVersions.Where(row => row.WorkflowId == workflowId).Select(row => row.Id).SingleAsync();
        var owner = await store.Workflows.Where(row => row.Id == workflowId).Select(row => row.CreatedByUserId).SingleAsync();
        var executionId = Guid.NewGuid();
        await new EfMachineRunStore(provider.GetRequiredService<IServiceScopeFactory>()).AdmitAsync(new MachineRunAdmission(
            executionId, workflowId, "{}"u8.ToArray(), "{}", owner, null, WorkflowStartKind.Manual,
            WorkflowTraceMode.Full, true, DateTimeOffset.UtcNow, [new MachineRunPin(workflowId, version)]));
        await store.Database.ExecuteSqlAsync(
            $"UPDATE automation.machine_runs SET state = 'Parked', parked_kind = {parkedKind} WHERE execution_id = {executionId}");
    }

    private static async Task<SeededRun> SeedRunAsync(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var now = DateTimeOffset.UtcNow;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "GaugeRun", null, "{}", null, null, true, userId, now);
        await db.SeedWorkflowAsync(workflow);

        var executionLogId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionLogs.Add(new WorkflowExecutionLog(
            executionLogId, null, workflow.Id, workflow.CurrentVersionId!.Value, null,
            WorkflowExecutionStatus.Running, now, 1));
        await db.SaveBothAsync();
        return new SeededRun(workflow.Id, executionLogId);
    }

    private static SuspendRequest ARow(SeededRun run, WorkflowSuspensionKind kind, string blockId,
        Guid? stateRow = null) => new()
        {
            ExecutionLogId = run.ExecutionLogId,
            WorkflowId = run.WorkflowId,
            BlockId = blockId,
            Kind = kind,
            ConfigJson = """{"durationMs":600000}""",
            StatePayloadJson = System.Text.Json.JsonSerializer.Serialize(new WorkflowSuspensionStatePayload
            {
                VariablesJson = "{}",
                PreviousOutputsJson = "{}",
                TriggerEnvelopeJson = "{}",
                ExecutionStateId = stateRow
            }, WorkflowGraphHelpers.JsonOptions),
            SuspendedAtUtc = DateTimeOffset.UtcNow,
            TimeoutAtUtc = DateTimeOffset.UtcNow.AddMinutes(10)
        };

    private sealed record SeededRun(Guid WorkflowId, Guid ExecutionLogId);
}
