using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using static Reeve.Tests.Shared.TestBlockRetirements;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

[Collection("InfrastructureIntegration")]
public sealed class LiveRunsUsingBlocksTests
{
    private const string Plugin = "acme.notify";
    private const string Block = "acme.notify.send";
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private static string Holding(string blockTypeId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "send", blockTypeId, position = new { x = 100, y = 0 }, configuration = new { } },
        },
        edges = Array.Empty<object>(),
    });

    private static string Calling(Guid callee) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "call", blockTypeId = "SubWorkflow", position = new { x = 100, y = 0 }, configuration = new { WorkflowId = callee.ToString() } },
        },
        edges = Array.Empty<object>(),
    });

    [Fact]
    public async Task Every_live_status_of_a_run_pinned_to_a_version_holding_the_block_is_listed_and_no_ended_one()
    {
        await using var db = TestDbContextFactory.Create($"live-runs-status-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var holder = await SeedAsync(db, userId, "Notify", Holding(Block));
        var live = new Dictionary<Guid, WorkflowExecutionStateStatus>();
        foreach (var (state, parked, status) in new[]
        {
            ("Admitted", (string?)null, WorkflowExecutionStateStatus.Pending),
            ("Queued", null, WorkflowExecutionStateStatus.Pending),
            ("RestartPending", null, WorkflowExecutionStateStatus.Pending),
            ("Running", null, WorkflowExecutionStateStatus.Running),
            ("Parked", "Sleep", WorkflowExecutionStateStatus.Sleeping),
            ("Parked", "Trigger", WorkflowExecutionStateStatus.Suspended),
            ("Parked", "Recheck", WorkflowExecutionStateStatus.Suspended),
        })
        {
            var id = await AdmitAsync(db, new MachineRunPin(holder.WorkflowId, holder.VersionId));
            await MoveAsync(db, id, state, parked, outcome: null);
            live[id] = status;
        }

        foreach (var outcome in new[] { "Completed", "Failed", "TimedOut", "Cancelled" })
        {
            var id = await AdmitAsync(db, new MachineRunPin(holder.WorkflowId, holder.VersionId));
            await MoveAsync(db, id, "Finished", parkedKind: null, outcome);
        }

        var runs = await QueryOver(db).ListAsync([Block.ToUpperInvariant()], CancellationToken.None);

        runs.Select(run => (run.ExecutionId, run.Status)).Should().BeEquivalentTo(
            live.Select(run => (run.Key, run.Value)),
            "a suspended or pending run resumes on its pinned version later, so it still needs the block");
        runs.Should().OnlyContain(run => run.WorkflowName == "Notify" && run.WorkflowId == holder.WorkflowId);
    }

    [Fact]
    public async Task An_unfinished_run_whose_pinned_callee_holds_the_block_is_listed_until_it_ends()
    {
        await using var db = TestDbContextFactory.Create($"live-runs-callee-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var child = await SeedAsync(db, userId, "Child", Holding(Block));
        var parent = await SeedAsync(db, userId, "Parent", Calling(child.WorkflowId));
        var plain = await SeedAsync(db, userId, "Plain", Holding("other.plugin.block"));
        var calling = await AdmitAsync(
            db, new MachineRunPin(parent.WorkflowId, parent.VersionId), new MachineRunPin(child.WorkflowId, child.VersionId));
        await AdmitAsync(db, new MachineRunPin(plain.WorkflowId, plain.VersionId));

        var runs = await QueryOver(db).ListAsync([Block], CancellationToken.None);
        await MachineRuns(db).CancelPendingAsync(calling, Now);
        var after = await QueryOver(db).ListAsync([Block], CancellationToken.None);

        runs.Should().Equal(new LiveBlockRun(calling, parent.WorkflowId, "Parent", WorkflowExecutionStateStatus.Pending));
        after.Should().BeEmpty();
    }

    [Fact]
    public async Task The_active_runs_of_a_workflow_are_its_newest_live_runs_with_their_pinned_version_numbers()
    {
        await using var db = TestDbContextFactory.Create($"active-runs-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var workflow = await SeedAsync(db, userId, "Notify", Holding(Block));
        var caller = await SeedAsync(db, userId, "Parent", Calling(workflow.WorkflowId));
        var older = await AdmitAsync(db, Now.AddMinutes(-1), new MachineRunPin(workflow.WorkflowId, workflow.VersionId));
        var newer = await AdmitAsync(db, new MachineRunPin(workflow.WorkflowId, workflow.VersionId));
        var ended = await AdmitAsync(db, new MachineRunPin(workflow.WorkflowId, workflow.VersionId));
        await MoveAsync(db, ended, "Finished", parkedKind: null, "Completed");
        await AdmitAsync(
            db, new MachineRunPin(caller.WorkflowId, caller.VersionId), new MachineRunPin(workflow.WorkflowId, workflow.VersionId));
        var active = new WorkflowActiveRuns(new WorkflowExecutionRuns(MachineRuns(db), ScopesOver(db)));

        var both = await active.ListNewestAsync(workflow.WorkflowId, 100, CancellationToken.None);
        var newest = await active.ListNewestAsync(workflow.WorkflowId, 1, CancellationToken.None);

        both.Select(run => (run.ExecutionId, run.Status, run.WorkflowVersion)).Should().Equal(
            (newer, WorkflowExecutionStateStatus.Pending, 1), (older, WorkflowExecutionStateStatus.Pending, 1));
        newest.Select(run => run.ExecutionId).Should().Equal([newer]);
    }

    [Fact]
    public async Task A_new_start_whose_called_workflow_holds_a_retiring_block_is_refused_naming_the_plugin()
    {
        await using var db = TestDbContextFactory.Create($"retiring-gate-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var child = await SeedAsync(db, userId, "Child", Holding(Block));
        var parent = await SeedAsync(db, userId, "Parent", Calling(child.WorkflowId));
        var plain = await SeedAsync(db, userId, "Plain", Holding("other.plugin.block"));
        var retirements = Create(RegistryOwning(Plugin, Block), TestPluginRuntimeRecords.Create(),
            new ScriptedLiveRuns([]) { Gate = new TaskCompletionSource() });
        _ = retirements.Begin(Plugin);
        var gate = new RetiringBlocksStartGate(ScopesOver(db), retirements);

        (await gate.RetiringPluginReachedAsync(parent.VersionId, CancellationToken.None)).Should().Be(Plugin);
        (await gate.RetiringPluginReachedAsync(plain.VersionId, CancellationToken.None)).Should().BeNull();
    }

    private static Guid SeedUser(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        return userId;
    }

    private static async Task<(Guid WorkflowId, Guid VersionId)> SeedAsync(ReeveDbContext db, Guid userId, string name, string definition)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, definition, null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var versionId = await db.WorkflowStore().WorkflowVersions.Where(v => v.WorkflowId == workflow.Id).Select(v => v.Id).SingleAsync();
        return (workflow.Id, versionId);
    }

    private static IServiceScopeFactory ScopesOver(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => WorkflowContextForTests.SharingStoreWith(db));
        services.AddScoped<IWorkflowStore>(provider => new EfWorkflowStore(provider.GetRequiredService<WorkflowDbContext>()));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static LiveRunsUsingBlocks QueryOver(ReeveDbContext db) => new(ScopesOver(db), MachineRuns(db));

    private static EfMachineRunStore MachineRuns(ReeveDbContext db) => new(ScopesOver(db));

    private static Task<Guid> AdmitAsync(ReeveDbContext db, params MachineRunPin[] pinned) => AdmitAsync(db, Now, pinned);

    private static async Task<Guid> AdmitAsync(ReeveDbContext db, DateTimeOffset admittedAt, params MachineRunPin[] pinned)
    {
        var executionId = Guid.NewGuid();
        await MachineRuns(db).AdmitAsync(new MachineRunAdmission(
            executionId, pinned[0].WorkflowId, "{}"u8.ToArray(), "{}", Guid.NewGuid(), null, WorkflowStartKind.Manual,
            WorkflowTraceMode.Full, true, admittedAt, pinned));
        return executionId;
    }

    private static Task MoveAsync(ReeveDbContext db, Guid executionId, string state, string? parkedKind, string? outcome) =>
        db.WorkflowStore().Database.ExecuteSqlAsync(
            $"UPDATE automation.machine_runs SET state = {state}, parked_kind = {parkedKind}, outcome = {outcome} WHERE execution_id = {executionId}");
}
