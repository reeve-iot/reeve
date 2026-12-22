using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Tests.Shared;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowStateLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Loads_workflow_ids_for_the_deletion_diff()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_workflow_ids_for_the_deletion_diff)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var firstWorkflow = await SeedWorkflowAsync(db, userId, "First");
        var secondWorkflow = await SeedWorkflowAsync(db, userId, "Second");

        await using var pass = await SnapshotPass.BeginAsync(db);
        var workflows = pass.Workflows;
        var rows = await WorkflowStateLoader.LoadAsync(workflows, CancellationToken.None);
        var state = WorkflowState.Build(rows);

        state.Workflows.Should().BeEquivalentTo([firstWorkflow.Id, secondWorkflow.Id]);
    }

    [Fact]
    public async Task Does_not_see_a_workflow_committed_after_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Does_not_see_a_workflow_committed_after_the_snapshot)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var before = await SeedWorkflowAsync(db, userId, "Before");
        await using var pass = await SnapshotPass.BeginAsync(db);
        var workflows = pass.Workflows;
        var first = await WorkflowStateLoader.LoadAsync(workflows, CancellationToken.None);
        first.Should().Contain(before.Id);

        var after = await SeedWorkflowAsync(db, userId, "After");
        var second = await WorkflowStateLoader.LoadAsync(workflows, CancellationToken.None);

        second.Should().Contain(before.Id).And.NotContain(after.Id);
    }

    private static async Task<ReeveWorkflow.Core.Model.Workflow> SeedWorkflowAsync(ReeveDbContext db, Guid userId, string name)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        return workflow;
    }
}
