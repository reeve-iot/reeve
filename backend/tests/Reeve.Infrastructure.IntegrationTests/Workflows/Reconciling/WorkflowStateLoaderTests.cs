using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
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
        await using var workflows = pass.CreateWorkflowContext();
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
        await using var workflows = pass.CreateWorkflowContext();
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

    private sealed class SnapshotPass(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        private readonly ServiceProvider services = ReconcileTestServices.Create();
        private readonly ReconcileContext context = new("workflow", 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());

        internal static async Task<SnapshotPass> BeginAsync(ReeveDbContext source)
        {
            var connection = new NpgsqlConnection(source.Database.GetConnectionString());
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await using var command = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction);
            await command.ExecuteNonQueryAsync();
            return new SnapshotPass(connection, transaction);
        }

        internal WorkflowDbContext CreateWorkflowContext() => Factory().CreateWorkflow(context);

        private ReconcileDbContextFactory Factory() => new(
            Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
