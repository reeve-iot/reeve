using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class ReeveSuspensionParkIdentityTests
{
    private const string Node = "wait";
    private static readonly DateTimeOffset FirstPark = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);

    private sealed record Wired(
        ReeveDbContext Db, ReeveWorkflowSuspensionStore Store, EfWorkflowSuspensionResumeStore Resume, Guid UserId);

    private sealed record Row(Guid Id, string BlockId, WorkflowSuspensionStatus Status);

    private static Wired Wire(string dbName)
    {
        var db = TestDbContextFactory.Create(dbName);
        var services = new ServiceCollection();
        services.AddScoped<ReeveDbContext>(_ => TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
        services.AddWorkflowContextOver(db.Database.GetConnectionString()!);
        services.AddScoped<IAuditWriter>(_ => Substitute.For<IAuditWriter>());
        services.AddLogging();
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);

        var store = new ReeveWorkflowSuspensionStore(
            new WorkflowSuspensionService(
                scopeFactory, TestDomainMetrics.Create(), NullLogger<WorkflowSuspensionService>.Instance),
            new EfWorkflowSuspensionStore(
                scopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All));
        return new Wired(db, store, new EfWorkflowSuspensionResumeStore(scopeFactory, Reeve.Infrastructure.Automations.ReeveExpressionNamespaces.All), userId);
    }

    public static TheoryData<WorkflowSuspensionKind, int> KindsAndPasses()
    {
        var data = new TheoryData<WorkflowSuspensionKind, int>();
        foreach (var kind in Enum.GetValues<WorkflowSuspensionKind>())
            foreach (var passes in new[] { 1, 2, 3 })
                data.Add(kind, passes);
        return data;
    }

    public static TheoryData<WorkflowSuspensionKind> Kinds()
    {
        var data = new TheoryData<WorkflowSuspensionKind>();
        foreach (var kind in Enum.GetValues<WorkflowSuspensionKind>())
            data.Add(kind);
        return data;
    }

    [Theory]
    [MemberData(nameof(KindsAndPasses))]
    public async Task A_run_parked_at_one_node_once_per_pass_has_a_row_per_pass_each_taken_by_its_own_id(
        WorkflowSuspensionKind kind, int passes)
    {
        var wired = Wire($"rspi_passes_{kind}_{passes}");
        var run = await RunningRunAsync(wired);
        var parks = new List<WorkflowSuspension>();

        for (var pass = 0; pass < passes; pass++)
        {
            var park = await ParkAsync(wired, run, kind, pass);
            parks.Add(park);
            var taken = await wired.Resume.TryResolveAsync(
                park.Id, WorkflowSuspensionStatus.Resumed, "{}", FirstPark.AddSeconds(pass), default);
            taken.Should().NotBeNull($"pass {pass + 1} parked a wait of its own");
            (taken!.SuspensionId, taken.BlockId).Should().Be((park.Id, Node));
        }

        parks.Select(park => park.Id).Should().OnlyHaveUniqueItems();
        var rows = await RowsAsync(wired, run.ExecutionLogId);
        rows.Select(row => row.Id).Should().Equal(parks.Select(park => park.Id));
        rows.Should().NotBeEmpty().And.OnlyContain(row => row.BlockId == Node && row.Status == WorkflowSuspensionStatus.Resumed);
    }

    [Fact]
    public async Task Taking_or_cancelling_a_runs_newest_park_at_a_node_leaves_its_older_park_as_it_was()
    {
        var wired = Wire($"rspi_older_park");
        var run = await RunningRunAsync(wired);
        var first = await ParkAsync(wired, run, WorkflowSuspensionKind.WaitTemplate, 0);
        (await wired.Resume.TryResolveAsync(first.Id, WorkflowSuspensionStatus.TimedOut, "{}", FirstPark, default))
            .Should().NotBeNull();
        var second = await ParkAsync(wired, run, WorkflowSuspensionKind.WaitTemplate, 1);

        (await wired.Resume.TryResolveAsync(first.Id, WorkflowSuspensionStatus.Resumed, "{}", FirstPark, default))
            .Should().BeNull("the older park was taken once already, and the newer one is not named by its id");
        await wired.Store.CancelByExecutionAsync(run.ExecutionLogId, default);

        (await RowsAsync(wired, run.ExecutionLogId)).Should().Equal(
            new Row(first.Id, Node, WorkflowSuspensionStatus.TimedOut),
            new Row(second.Id, Node, WorkflowSuspensionStatus.Cancelled));
    }

    [Fact]
    public async Task A_sleep_parked_at_one_node_again_is_listed_and_cancelled_through_its_newest_park_only()
    {
        var wired = Wire($"rspi_sleep_again");
        var run = await RunningRunAsync(wired);
        var first = await ParkAsync(wired, run, WorkflowSuspensionKind.Sleep, 0);
        await wired.Resume.TryResolveAsync(first.Id, WorkflowSuspensionStatus.Resumed, "{}", FirstPark, default);
        var second = await ParkAsync(wired, run, WorkflowSuspensionKind.Sleep, 1);

        (await wired.Store.ListParkedSleepsAsync(run.WorkflowId, default))
            .Should().ContainSingle().Which.SuspensionId.Should().Be(second.Id);
        (await wired.Store.CancelParkedSleepAsync(second.Id, default)).Should().BeTrue();

        (await RowsAsync(wired, run.ExecutionLogId)).Should().Equal(
            new Row(first.Id, Node, WorkflowSuspensionStatus.Resumed),
            new Row(second.Id, Node, WorkflowSuspensionStatus.Cancelled));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_lost_park_superseded_at_re_entry_leaves_the_runs_next_park_at_the_node_its_one_parked_wait(
        WorkflowSuspensionKind kind)
    {
        var wired = Wire($"rspi_lost_{kind}");
        var run = await RunningRunAsync(wired);
        var lost = await ParkAsync(wired, run, kind, 0);

        await wired.Store.CancelByExecutionAsync(run.ExecutionLogId, default);
        var next = await ParkAsync(wired, run, kind, 1);

        (await RowsAsync(wired, run.ExecutionLogId)).Should().Equal(
            new Row(lost.Id, Node, WorkflowSuspensionStatus.Cancelled),
            new Row(next.Id, Node, WorkflowSuspensionStatus.Suspended));
        var byRun = await wired.Resume.GetParkedAsync(null, run.ExecutionLogId, default);
        byRun.Should().NotBeNull("the library's resume store answers a wake by run");
        byRun!.Row.Should().NotBeNull().And.Match<WorkflowSuspensionCandidate>(row => row.SuspensionId == next.Id);
    }

    private static readonly Guid Device = Guid.Parse("6F1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F");

    private static string PredicateConfig(Guid device) => JsonSerializer.Serialize(new WorkflowPredicateWaitConfig(
        "Predicate", [device.ToString("D"), $"{device:D}/light.isOn"], null));

    public static TheoryData<WorkflowSuspensionKind, string, string[]> ConfigsAndKeys() => new()
    {
        {
            WorkflowSuspensionKind.Predicate, PredicateConfig(Device),
            [$"predicate-key:{Device:D}", $"predicate-key:{Device:D}/light.isOn"]
        },
        {
            WorkflowSuspensionKind.WaitForTrigger, JsonSerializer.Serialize(new WorkflowWaitForTriggerConfig(["front-door"])),
            ["trigger-id:front-door"]
        },
        { WorkflowSuspensionKind.Sleep, "{}", [] },
    };

    [Theory]
    [MemberData(nameof(ConfigsAndKeys))]
    public async Task A_park_writes_the_rows_dependency_keys_with_the_row(
        WorkflowSuspensionKind kind, string configJson, string[] expected)
    {
        var wired = Wire($"rspi_keys_{kind}");
        var run = await RunningRunAsync(wired);

        var park = await ParkAsync(wired, run, kind, 0, configJson);

        (await KeysAsync(wired, park.Id)).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task A_parked_predicate_row_is_found_by_the_keyed_scan_on_its_device_key()
    {
        var wired = Wire("rspi_keyed_scan");
        var run = await RunningRunAsync(wired);
        var park = await ParkAsync(wired, run, WorkflowSuspensionKind.Predicate, 0, PredicateConfig(Device));
        await ParkAsync(wired, await RunningRunAsync(wired), WorkflowSuspensionKind.Predicate, 0, PredicateConfig(Guid.NewGuid()));

        var page = await wired.Resume.ScanParkedWaitsByDependencyKeyAsync(
            WorkflowDependencyKeys.PredicatePrefix + Device.ToString("D"), WorkflowSuspensionScanCursor.Start, 10, default);

        page.Waits.Should().ContainSingle().Which.SuspensionId.Should().Be(park.Id);
        page.Waits[0].DependencyKeys.Should().Contain($"predicate-key:{Device:D}/light.isOn");
        page.NextCursor.Should().Be(WorkflowSuspensionScanCursor.Start);
    }

    [Fact]
    public async Task Cancelling_a_run_deletes_its_parked_rows_keys_and_leaves_another_runs()
    {
        var wired = Wire("rspi_cancel_keys");
        var run = await RunningRunAsync(wired);
        var other = await RunningRunAsync(wired);
        var cancelled = await ParkAsync(wired, run, WorkflowSuspensionKind.Predicate, 0, PredicateConfig(Device));
        var kept = await ParkAsync(wired, other, WorkflowSuspensionKind.Predicate, 0, PredicateConfig(Device));

        await wired.Store.CancelByExecutionAsync(run.ExecutionLogId, default);

        (await KeysAsync(wired, cancelled.Id)).Should().BeEmpty();
        (await KeysAsync(wired, kept.Id)).Should().HaveCount(2);
        (await RowsAsync(wired, run.ExecutionLogId)).Should().ContainSingle()
            .Which.Status.Should().Be(WorkflowSuspensionStatus.Cancelled);
        var page = await wired.Resume.ScanParkedWaitsByDependencyKeyAsync(
            WorkflowDependencyKeys.PredicatePrefix + Device.ToString("D"), WorkflowSuspensionScanCursor.Start, 10, default);
        page.Waits.Select(wait => wait.SuspensionId).Should().Equal(kept.Id);
    }

    private static async Task<List<string>> KeysAsync(Wired wired, Guid suspensionId)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowSuspensionDependencyKeys.AsNoTracking()
            .Where(key => key.SuspensionId == suspensionId)
            .Select(key => key.DependencyKey)
            .ToListAsync();
    }

    private static async Task<(Guid WorkflowId, Guid ExecutionLogId)> RunningRunAsync(Wired wired)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Parks", null, "{}", null, null, true, wired.UserId, DateTimeOffset.UtcNow);
        await wired.Db.SeedWorkflowAsync(workflow);
        var log = new WorkflowExecutionLog(Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value, null,
            WorkflowExecutionStatus.Running, DateTimeOffset.UtcNow);
        wired.Db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await wired.Db.SaveBothAsync();
        return (workflow.Id, log.Id);
    }

    private static async Task<List<Row>> RowsAsync(Wired wired, Guid executionLogId)
    {
        wired.Db.ClearBoth();
        return await wired.Db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .Where(row => row.ExecutionLogId == executionLogId)
            .OrderBy(row => row.SuspendedAtUtc)
            .Select(row => new Row(row.Id, row.BlockId, row.Status))
            .ToListAsync();
    }

    private static Task<WorkflowSuspension> ParkAsync(
        Wired wired, (Guid WorkflowId, Guid ExecutionLogId) run, WorkflowSuspensionKind kind, int pass,
        string configJson = "{}")
    {
        var at = FirstPark.AddMinutes(pass);
        return wired.Store.SuspendAsync(new SuspendRequest
        {
            ExecutionLogId = run.ExecutionLogId,
            WorkflowId = run.WorkflowId,
            BlockId = Node,
            Kind = kind,
            ConfigJson = configJson,
            StatePayloadJson = "{}",
            SuspendedAtUtc = at,
            TimeoutAtUtc = at.AddHours(1)
        }, default);
    }
}
