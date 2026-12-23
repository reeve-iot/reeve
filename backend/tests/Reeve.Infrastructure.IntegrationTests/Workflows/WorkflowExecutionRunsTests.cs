#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowExecutionRunsTests
{
    private static readonly DateTimeOffset Base = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Each_page_of_both_stores_together_is_the_same_slice_of_one_newest_first_list()
    {
        await using var world = await World.CreateAsync();
        var runs = new List<(Guid Id, int Minute)>();
        foreach (var minute in new[] { 0, 2, 2, 5, 7, 8, 9 })
        {
            runs.Add((await world.MachineAsync(Base.AddMinutes(minute)), minute));
        }

        foreach (var minute in new[] { 1, 2, 3, 6 })
        {
            runs.Add((await world.EngineAsync(Base.AddMinutes(minute), "Running"), minute));
        }

        var expected = runs.OrderByDescending(run => run.Minute).ThenByDescending(run => run.Id).Select(run => run.Id).ToList();

        foreach (var size in new[] { 1, 2, 3, 4, 20 })
        {
            var pages = new List<Guid>();
            for (var page = 1; page <= (expected.Count + size - 1) / size; page++)
            {
                var rows = await world.ListAsync(new WorkflowExecutionFilter(), page, size);
                rows.Should().HaveCount(Math.Min(size, expected.Count - ((page - 1) * size)));
                pages.AddRange(rows.Select(row => row.ExecutionId));
            }

            pages.Should().Equal(expected, $"the pages hold {size}");
        }

        (await world.ListAsync(new WorkflowExecutionFilter(), 30, 2)).Should().BeEmpty();
    }

    [Fact]
    public async Task Every_status_filter_lists_the_runs_of_both_stores_that_show_it()
    {
        await using var world = await World.CreateAsync();
        var expected = new Dictionary<WorkflowExecutionStateStatus, List<Guid>>();
        foreach (var status in Enum.GetValues<WorkflowExecutionStateStatus>())
        {
            expected[status] = [await world.EngineAsync(Base, status.ToString())];
        }

        foreach (var (state, kind, outcome, status) in new[]
        {
            ("Admitted", (string?)null, (string?)null, WorkflowExecutionStateStatus.Pending),
            ("Queued", null, null, WorkflowExecutionStateStatus.Pending),
            ("RestartPending", null, null, WorkflowExecutionStateStatus.Pending),
            ("Running", null, null, WorkflowExecutionStateStatus.Running),
            ("Parked", "Sleep", null, WorkflowExecutionStateStatus.Sleeping),
            ("Parked", "Trigger", null, WorkflowExecutionStateStatus.Suspended),
            ("Parked", "Recheck", null, WorkflowExecutionStateStatus.Suspended),
            ("Finished", null, "Completed", WorkflowExecutionStateStatus.Completed),
            ("Finished", null, "Failed", WorkflowExecutionStateStatus.Failed),
            ("Finished", null, "TimedOut", WorkflowExecutionStateStatus.Failed),
            ("Finished", null, "Cancelled", WorkflowExecutionStateStatus.Cancelled),
        })
        {
            var id = await world.MachineAsync(Base);
            await world.MoveAsync(id, state, kind, outcome);
            expected[status].Add(id);
        }

        foreach (var (status, ids) in expected)
        {
            var rows = await world.ListAsync(new WorkflowExecutionFilter(Statuses: [status]));

            rows.Select(row => row.ExecutionId).Should().BeEquivalentTo(ids, $"the filter is {status}");
            rows.Should().OnlyContain(row => row.Status == status);
        }

        var two = await world.ListAsync(new WorkflowExecutionFilter(
            Statuses: [WorkflowExecutionStateStatus.Sleeping, WorkflowExecutionStateStatus.Waiting]));
        two.Select(row => row.ExecutionId).Should().BeEquivalentTo(
            [.. expected[WorkflowExecutionStateStatus.Sleeping], .. expected[WorkflowExecutionStateStatus.Waiting]]);
    }

    [Fact]
    public async Task The_workflow_the_execution_ids_and_the_start_window_narrow_both_stores()
    {
        await using var world = await World.CreateAsync();
        var early = await world.MachineAsync(Base);
        var inside = await world.MachineAsync(Base.AddMinutes(10));
        var engine = await world.EngineAsync(Base.AddMinutes(11), "Running");
        var late = await world.MachineAsync(Base.AddMinutes(30));
        var other = await World.SeedWorkflowAsync(world.Database, world.UserId);
        var elsewhere = await world.MachineAsync(Base.AddMinutes(10), other);

        (await world.IdsAsync(new WorkflowExecutionFilter(world.WorkflowId, FromUtc: Base.AddMinutes(5), ToUtc: Base.AddMinutes(11))))
            .Should().Equal(engine, inside);
        (await world.IdsAsync(new WorkflowExecutionFilter(ExecutionIds: [early, engine, elsewhere])))
            .Should().Equal(engine, elsewhere, early);
        (await world.IdsAsync(new WorkflowExecutionFilter(ExecutionIds: []))).Should().BeEmpty();
        (await world.IdsAsync(new WorkflowExecutionFilter(other.WorkflowId))).Should().Equal(elsewhere);
        (await world.IdsAsync(new WorkflowExecutionFilter(world.WorkflowId))).Should().Equal(late, engine, inside, early);
    }

    [Fact]
    public async Task A_machine_row_starts_when_admitted_ends_when_finished_and_keeps_listing_after_its_version_is_gone()
    {
        await using var world = await World.CreateAsync();
        var id = await world.MachineAsync(Base);
        await world.MoveAsync(id, "Finished", null, "Completed");
        await world.Database.WorkflowStore().Database.ExecuteSqlAsync(
            $"UPDATE automation.machine_runs SET updated_at = {Base.AddMinutes(2)}, finished_at = {Base.AddMinutes(1)} WHERE execution_id = {id}");

        var row = (await world.ListAsync(new WorkflowExecutionFilter())).Should().ContainSingle().Subject;

        row.StartedAtUtc.Should().Be(Base);
        row.CompletedAtUtc.Should().Be(Base.AddMinutes(1));
        row.LastTransitionUtc.Should().Be(Base.AddMinutes(2));
        row.WorkflowVersion.Should().Be(1);

        await world.Database.WorkflowStore().Database.ExecuteSqlAsync(
            $"UPDATE automation.machine_runs SET root_version_id = {Guid.NewGuid()} WHERE execution_id = {id}");

        (await world.ListAsync(new WorkflowExecutionFilter())).Should().ContainSingle().Which.WorkflowVersion.Should().Be(0);
    }

    [Fact]
    public async Task An_unfinished_run_that_names_no_version_is_listed_with_version_zero()
    {
        await using var world = await World.CreateAsync();
        var id = await world.MachineAsync(Base);
        await world.Database.WorkflowStore().Database.ExecuteSqlAsync(
            $"UPDATE automation.machine_runs SET root_version_id = NULL WHERE execution_id = {id}");

        var row = (await world.ListAsync(new WorkflowExecutionFilter())).Should().ContainSingle().Subject;

        row.ExecutionId.Should().Be(id);
        row.WorkflowVersion.Should().Be(0);
    }

    [Fact]
    public async Task Without_machine_runs_the_1x_store_is_asked_once_for_the_asked_page()
    {
        await using var world = await World.CreateAsync();
        var row = EngineRow(Base);
        var engine = Substitute.For<IWorkflowExecutionStateStore>();
        engine.ListAsync(default, default, default, default, default, default, default, default).ReturnsForAnyArgs([row]);

        var listed = await world.RunsOver(engine).ListAsync(new WorkflowExecutionFilter(), 3, 2, CancellationToken.None);

        listed.Should().Equal(row);
        engine.ReceivedCalls().Should().ContainSingle();
        await engine.Received(1).ListAsync(null, null, null, null, 3, 2, null, CancellationToken.None);
    }

    [Fact]
    public async Task A_run_that_shifts_between_two_page_reads_is_listed_once()
    {
        await using var world = await World.CreateAsync();
        var machine = await world.MachineAsync(Base);
        var (first, shifted, last) = (EngineRow(Base.AddMinutes(3)), EngineRow(Base.AddMinutes(2)), EngineRow(Base.AddMinutes(1)));
        var engine = Substitute.For<IWorkflowExecutionStateStore>();
        engine.ListAsync(null, null, null, null, 1, 2, null, CancellationToken.None).Returns([first, shifted]);
        engine.ListAsync(null, null, null, null, 2, 2, null, CancellationToken.None).Returns([shifted, last]);

        var listed = await world.RunsOver(engine).ListAsync(new WorkflowExecutionFilter(), 2, 2, CancellationToken.None);

        listed.Select(run => run.ExecutionId).Should().Equal(last.ExecutionId, machine);
    }

    private static WorkflowExecutionStateRow EngineRow(DateTimeOffset startedAt) => new()
    {
        ExecutionId = Guid.NewGuid(),
        WorkflowId = Guid.NewGuid(),
        Status = WorkflowExecutionStateStatus.Running,
        StartedAtUtc = startedAt,
    };

    private sealed class World(ReeveDbContext database, Guid userId, Guid workflowId, Guid versionId) : IAsyncDisposable
    {
        private readonly IServiceScopeFactory scopes = ScopesOver(database);

        public ReeveDbContext Database => database;

        public Guid UserId => userId;

        public Guid WorkflowId => workflowId;

        public static async Task<World> CreateAsync()
        {
            var database = TestDbContextFactory.Create($"execution-runs-{Guid.NewGuid():N}");
            var userId = Guid.NewGuid();
            database.SeedUser(userId);
            var (workflowId, versionId) = await SeedWorkflowAsync(database, userId);
            return new World(database, userId, workflowId, versionId);
        }

        public static async Task<(Guid WorkflowId, Guid VersionId)> SeedWorkflowAsync(ReeveDbContext database, Guid userId)
        {
            var workflow = SeededWorkflow.New(Guid.NewGuid(), $"wf {Guid.NewGuid():N}", null, "{}", null, null, true, userId, Base, null);
            await database.SeedWorkflowAsync(workflow);
            var versionId = await database.WorkflowStore().WorkflowVersions
                .Where(version => version.WorkflowId == workflow.Id).Select(version => version.Id).SingleAsync();
            return (workflow.Id, versionId);
        }

        public Task<Guid> MachineAsync(DateTimeOffset admittedAt) => MachineAsync(admittedAt, (workflowId, versionId));

        public async Task<Guid> MachineAsync(DateTimeOffset admittedAt, (Guid WorkflowId, Guid VersionId) of)
        {
            var executionId = Guid.NewGuid();
            await new EfMachineRunStore(scopes).AdmitAsync(new MachineRunAdmission(
                executionId, of.WorkflowId, "{}"u8.ToArray(), "{}", userId, null, WorkflowStartKind.Manual,
                WorkflowTraceMode.Full, true, admittedAt, [new MachineRunPin(of.WorkflowId, of.VersionId)]));
            return executionId;
        }

        public async Task<Guid> EngineAsync(DateTimeOffset startedAt, string status)
        {
            var executionId = Guid.NewGuid();
            database.WorkflowStore().WorkflowExecutionStates.Add(new WorkflowExecutionState(
                executionId, workflowId, 1, status, "{}", null, "replica", startedAt, null));
            await database.WorkflowStore().SaveChangesAsync();
            return executionId;
        }

        public Task MoveAsync(Guid executionId, string state, string? parkedKind, string? outcome) =>
            database.WorkflowStore().Database.ExecuteSqlAsync(
                $"UPDATE automation.machine_runs SET state = {state}, parked_kind = {parkedKind}, outcome = {outcome} WHERE execution_id = {executionId}");

        public WorkflowExecutionRuns RunsOver(IWorkflowExecutionStateStore engine) => new(engine, new EfMachineRunStore(scopes), scopes);

        public Task<IReadOnlyList<WorkflowExecutionStateRow>> ListAsync(WorkflowExecutionFilter filter, int page = 1, int pageSize = 50) =>
            RunsOver(new WorkflowExecutionStateStore(scopes, NullLogger<WorkflowExecutionStateStore>.Instance))
                .ListAsync(filter, page, pageSize, CancellationToken.None);

        public async Task<IReadOnlyList<Guid>> IdsAsync(WorkflowExecutionFilter filter) =>
            [.. (await ListAsync(filter)).Select(row => row.ExecutionId)];

        public ValueTask DisposeAsync() => database.DisposeAsync();

        private static IServiceScopeFactory ScopesOver(ReeveDbContext database)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => WorkflowContextForTests.SharingStoreWith(database));
            return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        }
    }
}
