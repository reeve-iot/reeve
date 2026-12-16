using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunPlacementTests
{
    private const string PooledBlock = "acme.echo";

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_run_whose_called_workflow_holds_a_block_of_a_pool_hosted_elsewhere_goes_to_that_host()
    {
        await using var db = TestDbContextFactory.Create($"run-placement-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var child = await SeedAsync(db, userId, "Child", Holding(PooledBlock));
        var parent = await SeedAsync(db, userId, "Parent", Calling(child));
        var plain = await SeedAsync(db, userId, "Plain", Holding("Math"));
        var placement = new WorkflowRunPlacementService(
            ScopesOver(db),
            new Clustered(),
            blockTypeId => blockTypeId == PooledBlock ? "acme" : null,
            FixedPoolHostRule.Never().Placing("acme", "pool-b").HostedElsewhere("pool-b"),
            _ => false);

        var placed = await placement.ForWorkflowAsync(parent, CancellationToken.None);

        placed.Should().BeOfType<WorkflowRunPlacement.PoolHost>().Which.Pools.Should().Equal(["pool-b"],
            "the block of the called workflow runs in the parent's run, so it decides where the run starts");
        (await placement.ForWorkflowAsync(plain, CancellationToken.None)).Should().Be(WorkflowRunPlacement.Here);
    }

    [Fact]
    public async Task Blocks_are_collected_through_every_called_workflow_at_its_current_version()
    {
        await using var db = TestDbContextFactory.Create($"run-placement-current-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var grandchild = await SeedAsync(db, userId, "Grandchild", Holding("Math"));
        var child = await SeedAsync(db, userId, "Child", Calling(grandchild));
        var parent = await SeedAsync(db, userId, "Parent", Calling(child));
        var placement = Placement(db);
        (await placement.ForWorkflowAsync(parent, CancellationToken.None)).Should().Be(WorkflowRunPlacement.Here);

        await PublishAsync(db, grandchild, Holding(PooledBlock));

        (await placement.ForWorkflowAsync(parent, CancellationToken.None))
            .Should().BeOfType<WorkflowRunPlacement.PoolHost>().Which.Pools.Should().Equal(["pool-b"],
                "the grandchild's current version holds the pooled block, and a sub-workflow runs the current version of its callee");
    }

    [Fact]
    public async Task Workflows_that_call_each_other_are_walked_once_and_the_walk_ends()
    {
        await using var db = TestDbContextFactory.Create($"run-placement-cycle-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        var first = Guid.NewGuid();
        var second = await SeedAsync(db, userId, "Second", CallingAndHolding(first, PooledBlock));
        await SeedAsync(db, userId, "First", Calling(second), first);

        (await Placement(db).ForWorkflowAsync(first, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)))
            .Should().BeOfType<WorkflowRunPlacement.PoolHost>().Which.Pools.Should().Equal(["pool-b"]);
    }

    [Fact]
    public async Task A_child_whose_id_is_wired_at_run_time_does_not_count_in_the_placement()
    {
        await using var db = TestDbContextFactory.Create($"run-placement-dynamic-{Guid.NewGuid():N}");
        var userId = SeedUser(db);
        await SeedAsync(db, userId, "Pooled child", Holding(PooledBlock));
        var parent = await SeedAsync(db, userId, "Parent", CallingWired());

        (await Placement(db).ForWorkflowAsync(parent, CancellationToken.None)).Should().Be(WorkflowRunPlacement.Here,
            "only a child named in the definition can run in the run, so only its blocks can decide where the run starts");
    }

    [Fact]
    public async Task A_workflow_that_no_longer_exists_starts_here()
    {
        await using var db = TestDbContextFactory.Create($"run-placement-missing-{Guid.NewGuid():N}");

        (await Placement(db).ForWorkflowAsync(Guid.NewGuid(), CancellationToken.None)).Should().Be(WorkflowRunPlacement.Here);
    }

    private static Guid SeedUser(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        return userId;
    }

    private static WorkflowRunPlacementService Placement(ReeveDbContext db) => new(
        ScopesOver(db),
        new Clustered(),
        blockTypeId => blockTypeId == PooledBlock ? "acme" : null,
        FixedPoolHostRule.Never().Placing("acme", "pool-b").HostedElsewhere("pool-b"),
        _ => false);

    private static async Task PublishAsync(ReeveDbContext db, Guid workflowId, string definition)
    {
        var store = db.WorkflowStore();
        var workflow = await store.Workflows.SingleAsync(w => w.Id == workflowId);
        var version = new WorkflowVersion(
            Guid.NewGuid(), workflowId, 2, definition, null, null, workflow.CreatedByUserId, Now, isPublished: true, publishedAtUtc: Now);
        store.WorkflowVersions.Add(version);
        await store.SaveChangesAsync();
        workflow.SetCurrentVersion(version, Now);
        await store.SaveChangesAsync();
    }

    private static string CallingAndHolding(Guid callee, string blockTypeId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "work", blockTypeId, position = new { x = 100, y = 0 }, configuration = new { } },
            new { id = "call", blockTypeId = "SubWorkflow", position = new { x = 200, y = 0 }, configuration = new { WorkflowId = callee.ToString() } },
        },
        edges = Array.Empty<object>(),
    });

    private static string CallingWired() => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "call", blockTypeId = "SubWorkflow", position = new { x = 100, y = 0 }, configuration = new { } },
        },
        edges = new object[]
        {
            new { id = "c1", sourceNodeId = "start", targetNodeId = "call", mappings = new { WorkflowId = new { type = "input", inputName = "child" } } },
        },
    });

    private static string Holding(string blockTypeId) => JsonSerializer.Serialize(new
    {
        nodes = new object[]
        {
            new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
            new { id = "work", blockTypeId, position = new { x = 100, y = 0 }, configuration = new { } },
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

    private static async Task<Guid> SeedAsync(ReeveDbContext db, Guid userId, string name, string definition, Guid? id = null)
    {
        var workflow = SeededWorkflow.New(id ?? Guid.NewGuid(), name, null, definition, null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        (await db.WorkflowStore().Workflows.AsNoTracking().Where(w => w.Id == workflow.Id).Select(w => w.CurrentVersionId).SingleAsync())
            .Should().NotBeNull("the seeded workflow is published");
        return workflow.Id;
    }

    private static IServiceScopeFactory ScopesOver(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => WorkflowContextForTests.SharingStoreWith(db));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private sealed class Clustered : IOwnershipCoordinationMode
    {
        public bool IsClustered => true;
    }
}
