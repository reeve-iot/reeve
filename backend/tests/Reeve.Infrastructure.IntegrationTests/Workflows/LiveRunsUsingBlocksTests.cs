using System.Text.Json;
#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Reeve.Tests.Shared;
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
        var live = new Dictionary<Guid, string>();
        foreach (var status in new[] { "Pending", "Running", "Sleeping", "Waiting", "Suspended" })
            live[await AddRunAsync(db, holder.WorkflowId, status, Pins((holder.WorkflowId, holder.VersionId)))] = status;
        foreach (var status in new[] { "Completed", "Failed", "Cancelled" })
            await AddRunAsync(db, holder.WorkflowId, status, Pins((holder.WorkflowId, holder.VersionId)));

        var runs = await QueryOver(db).ListAsync([Block.ToUpperInvariant()], CancellationToken.None);

        runs.Select(run => run.ExecutionId).Should().BeEquivalentTo(live.Keys,
            "a suspended or pending run resumes on its pinned version later, so it still needs the block");
        runs.Should().NotBeEmpty().And.OnlyContain(run => run.WorkflowName == "Notify" && run.WorkflowId == holder.WorkflowId);
        runs.Select(run => run.Status.ToString()).Should().BeEquivalentTo(live.Values);
    }

    [Fact]
    public async Task A_run_whose_pinned_callee_holds_the_block_is_listed()
    {
        await using var db = TestDbContextFactory.Create($"live-runs-callee-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var child = await SeedAsync(db, userId, "Child", Holding(Block));
        var parent = await SeedAsync(db, userId, "Parent", Calling(child.WorkflowId));
        var execution = await AddRunAsync(db, parent.WorkflowId, "Running",
            Pins((parent.WorkflowId, parent.VersionId), (child.WorkflowId, child.VersionId)));

        var runs = await QueryOver(db).ListAsync([Block], CancellationToken.None);

        runs.Should().ContainSingle().Which.Should().Be(
            new LiveBlockRun(execution, parent.WorkflowId, "Parent", WorkflowExecutionStateStatus.Running));
    }

    [Fact]
    public async Task A_run_without_pins_is_judged_by_its_own_version_and_runs_of_other_blocks_are_left_out()
    {
        await using var db = TestDbContextFactory.Create($"live-runs-unpinned-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var holder = await SeedAsync(db, userId, "Notify", Holding(Block));
        var other = await SeedAsync(db, userId, "Other", Holding("other.plugin.block"));
        var unpinned = await AddRunAsync(db, holder.WorkflowId, "Waiting", pinned: null);
        await AddRunAsync(db, other.WorkflowId, "Running", Pins((other.WorkflowId, other.VersionId)));

        var runs = await QueryOver(db).ListAsync([Block], CancellationToken.None);

        runs.Select(run => run.ExecutionId).Should().Equal([unpinned]);
    }

    [Fact]
    public async Task A_run_whose_pins_cannot_be_read_counts_as_using_the_blocks()
    {
        await using var db = TestDbContextFactory.Create($"live-runs-unreadable-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var other = await SeedAsync(db, userId, "Other", Holding("other.plugin.block"));
        var unreadable = await AddRunAsync(db, other.WorkflowId, "Suspended", """{"not-a-workflow-id": 1}""");

        var runs = await QueryOver(db).ListAsync([Block], CancellationToken.None);

        runs.Select(run => run.ExecutionId).Should().Equal([unreadable],
            "a callee its pins name may hold the block, and removing the block under it would abandon the run on resume");
    }

    [Fact]
    public async Task An_unfinished_machine_run_whose_pinned_callee_holds_the_block_is_listed_until_it_ends()
    {
        await using var db = TestDbContextFactory.Create($"live-runs-machine-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var child = await SeedAsync(db, userId, "Child", Holding(Block));
        var parent = await SeedAsync(db, userId, "Parent", Calling(child.WorkflowId));
        var plain = await SeedAsync(db, userId, "Plain", Holding("other.plugin.block"));
        var calling = await AdmitMachineRunAsync(
            db, new MachineRunPin(parent.WorkflowId, parent.VersionId), new MachineRunPin(child.WorkflowId, child.VersionId));
        await AdmitMachineRunAsync(db, new MachineRunPin(plain.WorkflowId, plain.VersionId));
        var engineRun = await AddRunAsync(db, child.WorkflowId, "Running", Pins((child.WorkflowId, child.VersionId)));

        var runs = await QueryOver(db).ListAsync([Block], CancellationToken.None);
        await MachineRuns(db).CancelPendingAsync(calling, Now);
        var after = await QueryOver(db).ListAsync([Block], CancellationToken.None);

        runs.Should().BeEquivalentTo(
        [
            new LiveBlockRun(calling, parent.WorkflowId, "Parent", WorkflowExecutionStateStatus.Pending),
            new LiveBlockRun(engineRun, child.WorkflowId, "Child", WorkflowExecutionStateStatus.Running),
        ]);
        after.Select(run => run.ExecutionId).Should().Equal([engineRun]);
    }

    [Fact]
    public async Task The_active_runs_of_a_workflow_are_the_newest_of_both_stores_with_their_pinned_version_numbers()
    {
        await using var db = TestDbContextFactory.Create($"active-runs-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var workflow = await SeedAsync(db, userId, "Notify", Holding(Block));
        var caller = await SeedAsync(db, userId, "Parent", Calling(workflow.WorkflowId));
        var machine = await AdmitMachineRunAsync(db, new MachineRunPin(workflow.WorkflowId, workflow.VersionId));
        await AdmitMachineRunAsync(
            db, new MachineRunPin(caller.WorkflowId, caller.VersionId), new MachineRunPin(workflow.WorkflowId, workflow.VersionId));
        var engine = await AddRunAsync(db, workflow.WorkflowId, "Waiting", pinned: null);
        var stateStore = Substitute.For<IWorkflowExecutionStateStore>();
        stateStore.ListAsync(default, default, default, default, default, default, default, default).ReturnsForAnyArgs(
        [
            new WorkflowExecutionStateRow
            {
                ExecutionId = engine, WorkflowId = workflow.WorkflowId, WorkflowVersion = 1,
                Status = WorkflowExecutionStateStatus.Waiting, StartedAtUtc = Now.AddMinutes(-1),
            },
        ]);
        var active = new WorkflowActiveRuns(new WorkflowExecutionRuns(stateStore, MachineRuns(db), ScopesOver(db)));

        var both = await active.ListNewestAsync(workflow.WorkflowId, 100, CancellationToken.None);
        var newest = await active.ListNewestAsync(workflow.WorkflowId, 1, CancellationToken.None);

        both.Select(run => (run.ExecutionId, run.Status, run.WorkflowVersion)).Should().Equal(
            (machine, WorkflowExecutionStateStatus.Pending, 1), (engine, WorkflowExecutionStateStatus.Waiting, 1));
        newest.Select(run => run.ExecutionId).Should().Equal([machine]);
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

    private static string Pins(params (Guid WorkflowId, Guid VersionId)[] pins) =>
        JsonSerializer.Serialize(pins.ToDictionary(pin => pin.WorkflowId, pin => pin.VersionId));

    private static async Task<(Guid WorkflowId, Guid VersionId)> SeedAsync(ReeveDbContext db, Guid userId, string name, string definition)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, definition, null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var versionId = await db.WorkflowStore().WorkflowVersions.Where(v => v.WorkflowId == workflow.Id).Select(v => v.Id).SingleAsync();
        return (workflow.Id, versionId);
    }

    private static async Task<Guid> AddRunAsync(ReeveDbContext db, Guid workflowId, string status, string? pinned)
    {
        var executionId = Guid.NewGuid();
        db.WorkflowStore().WorkflowExecutionStates.Add(new WorkflowExecutionState(
            executionId, workflowId, 1, status, "{}", null, "replica", Now, pinned));
        await db.WorkflowStore().SaveChangesAsync();
        return executionId;
    }

    private static IServiceScopeFactory ScopesOver(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => WorkflowContextForTests.SharingStoreWith(db));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static LiveRunsUsingBlocks QueryOver(ReeveDbContext db) => new(ScopesOver(db), MachineRuns(db));

    private static EfMachineRunStore MachineRuns(ReeveDbContext db) => new(ScopesOver(db));

    private static async Task<Guid> AdmitMachineRunAsync(ReeveDbContext db, params MachineRunPin[] pinned)
    {
        var executionId = Guid.NewGuid();
        await MachineRuns(db).AdmitAsync(new MachineRunAdmission(
            executionId, pinned[0].WorkflowId, "{}"u8.ToArray(), "{}", Guid.NewGuid(), null, WorkflowStartKind.Manual,
            WorkflowTraceMode.Full, true, Now, pinned));
        return executionId;
    }
}
