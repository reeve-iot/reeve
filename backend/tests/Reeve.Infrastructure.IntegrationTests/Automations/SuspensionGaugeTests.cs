using Microsoft.Extensions.DependencyInjection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;
using ReeveWorkflow.EntityFrameworkCore;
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

    private static Dictionary<string, int> Counts(int trigger, int template, int sleep) => new()
    {
        [DomainMetrics.SuspensionKindLabel.Trigger] = trigger,
        [DomainMetrics.SuspensionKindLabel.Template] = template,
        [DomainMetrics.SuspensionKindLabel.Sleep] = sleep,
    };

    [Fact]
    public async Task The_gauge_counts_the_parked_runs_under_what_they_wait_for_and_reports_every_kind()
    {
        var wired = Wire(nameof(The_gauge_counts_the_parked_runs_under_what_they_wait_for_and_reports_every_kind));
        var workflowId = await SeedWorkflowAsync(wired.SeedDb);

        wired.Probe.ScrapeActive().Should().BeEquivalentTo(Counts(0, 0, 0),
            "a kind with no rows reports 0 rather than going stale at its last value");

        foreach (var kind in new[] { "Sleep", "Trigger", "Recheck", "Recheck" })
        {
            await ParkMachineRunAsync(wired.SeedDb, workflowId, kind);
        }

        wired.Probe.ScrapeActive().Should().BeEquivalentTo(Counts(1, 2, 1));
    }

    [Fact]
    public async Task A_run_that_is_no_longer_parked_leaves_the_gauge()
    {
        var wired = Wire(nameof(A_run_that_is_no_longer_parked_leaves_the_gauge));
        var workflowId = await SeedWorkflowAsync(wired.SeedDb);
        var sleeper = await ParkMachineRunAsync(wired.SeedDb, workflowId, "Sleep");
        wired.Probe.ScrapeActive().Should().BeEquivalentTo(Counts(0, 0, 1));

        await wired.SeedDb.WorkflowStore().Database.ExecuteSqlAsync(
            $"UPDATE automation.machine_runs SET state = 'Finished', parked_kind = NULL, outcome = 'Cancelled' WHERE execution_id = {sleeper}");

        wired.Probe.ScrapeActive().Should().BeEquivalentTo(Counts(0, 0, 0));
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

        probe.ScrapeActive().Should().BeEquivalentTo(Counts(0, 0, 0), "a wired provider over an empty store reports every kind as 0");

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

    private (TestDomainMetrics.SuspensionProbe Probe, ReeveDbContext SeedDb) Wire(string dbName)
    {
        var seedDb = TestDbContextFactory.Create(dbName);
        seeded.Add(seedDb);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ => EmptyScope(dbName));

        var (metrics, probe) = TestDomainMetrics.CreateProbed();
        probes.Add(probe);
        probe.ScrapeActive().Should().BeEmpty("before StartAsync there is no provider, and /metrics is already up");

        new SuspensionGaugeInitializer(metrics, scopeFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SuspensionGaugeInitializer>.Instance)
            .StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return (probe, seedDb);
    }

    private static async Task<Guid> ParkMachineRunAsync(ReeveDbContext db, Guid workflowId, string parkedKind)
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
        return executionId;
    }

    private static async Task<Guid> SeedWorkflowAsync(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "GaugeRun", null, "{}", null, null, true, userId, DateTimeOffset.UtcNow);
        await db.SeedWorkflowAsync(workflow);
        await db.SaveBothAsync();
        return workflow.Id;
    }
}
