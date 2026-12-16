using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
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

    private static async Task<Guid> SeedAsync(ReeveDbContext db, Guid userId, string name, string definition)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, definition, null, null, true, userId, Now, null);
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
