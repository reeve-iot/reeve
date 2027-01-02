using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using Reeve.Tests.Shared;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowEditorTransactionSeamTests
{
    private static readonly Reeve.Infrastructure.Automations.WorkflowBlockRegistry NoBlocks = new([], [], true);

    private static CreateWorkflowRequest Definition(string name) =>
        new(name, null, SeededWorkflow.StartOnly, null, null, null, null, null, null, null, null, null);

    private static async Task<int> RowsNamedAsync(string connectionString, string name)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM automation.workflows WHERE name = @name;", connection);
        command.Parameters.AddWithValue("name", name);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task A_host_rollback_takes_the_editors_write_with_it()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var connectionString = host.Database.GetConnectionString()!;
        var userId = Guid.NewGuid();
        host.SeedUser(userId);
        await host.SaveChangesAsync();

        await using (var transaction = await host.Database.BeginTransactionAsync())
        {
            await WorkflowContextForTests.EditorFor(host, NoBlocks).CreateAsync(userId, Definition("rolled back"));
            await transaction.RollbackAsync();
        }

        host.ClearBoth();
        (await RowsNamedAsync(connectionString, "rolled back")).Should().Be(
            0, "the write joined the host's transaction, so the host's rollback discarded it");
    }

    [Fact]
    public async Task A_host_commit_is_what_makes_the_editors_write_durable()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var connectionString = host.Database.GetConnectionString()!;
        var userId = Guid.NewGuid();
        host.SeedUser(userId);
        await host.SaveChangesAsync();

        await using var transaction = await host.Database.BeginTransactionAsync();
        await WorkflowContextForTests.EditorFor(host, NoBlocks).CreateAsync(userId, Definition("committed"));

        (await RowsNamedAsync(connectionString, "committed")).Should().Be(0);

        await transaction.CommitAsync();
        (await RowsNamedAsync(connectionString, "committed")).Should().Be(1);
    }

    [Fact]
    public async Task The_workflow_context_gets_a_live_connection_back()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var workflow = host.WorkflowStore();

        await using (var transaction = await host.Database.BeginTransactionAsync())
        {
            var seam = new ReeveWorkflowEditorTransaction(host, workflow, WorkflowContextForTests.CompanionsFor(host));
            await using (await seam.BeginAsync())
            {
                workflow.Database.GetDbConnection().Should().BeSameAs(
                    host.Database.GetDbConnection(), "inside the scope the two contexts are one connection");
            }

            await transaction.RollbackAsync();
        }

        workflow.Database.GetDbConnection().Should().NotBeSameAs(host.Database.GetDbConnection());
        var read = async () => await workflow.Workflows.CountAsync();
        await read.Should().NotThrowAsync("a context whose connection came back dead is unusable for ever");
    }

    [Fact]
    public async Task The_host_keeps_the_connection_it_lent()
    {
        await using var host = await TestDbContextFactory.CreateAsync();

        await using var transaction = await host.Database.BeginTransactionAsync();
        var seam = new ReeveWorkflowEditorTransaction(host, host.WorkflowStore(), WorkflowContextForTests.CompanionsFor(host));
        await (await seam.BeginAsync()).DisposeAsync();

        var read = async () => await host.Users.CountAsync();
        await read.Should().NotThrowAsync();
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task With_no_host_transaction_the_seam_opens_and_commits_its_own()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var connectionString = host.Database.GetConnectionString()!;
        var userId = Guid.NewGuid();
        host.SeedUser(userId);
        await host.SaveChangesAsync();

        host.Database.CurrentTransaction.Should().BeNull();
        await WorkflowContextForTests.EditorFor(host, NoBlocks).CreateAsync(userId, Definition("on its own"));

        (await RowsNamedAsync(connectionString, "on its own")).Should().Be(1);
    }

    [Fact]
    public async Task Two_editor_writes_in_one_host_transaction_both_land_and_both_roll_back()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var connectionString = host.Database.GetConnectionString()!;
        var userId = Guid.NewGuid();
        host.SeedUser(userId);
        await host.SaveChangesAsync();

        await using (var transaction = await host.Database.BeginTransactionAsync())
        {
            var editor = WorkflowContextForTests.EditorFor(host, NoBlocks);
            await editor.CreateAsync(userId, Definition("first of two"));
            await editor.CreateAsync(userId, Definition("second of two"));
            await transaction.RollbackAsync();
        }

        host.ClearBoth();
        (await RowsNamedAsync(connectionString, "first of two")).Should().Be(0);
        (await RowsNamedAsync(connectionString, "second of two")).Should().Be(0);

        await using var kept = await host.Database.BeginTransactionAsync();
        var second = WorkflowContextForTests.EditorFor(host, NoBlocks);
        await second.CreateAsync(userId, Definition("kept"));
        await kept.CommitAsync();
        (await RowsNamedAsync(connectionString, "kept")).Should().Be(1);
    }

    [Fact]
    public async Task Sharing_a_connection_is_not_the_same_as_being_enlisted()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        await using var overTheSameConnection = new WorkflowDbContext(
            new DbContextOptionsBuilder<WorkflowDbContext>()
                .WithApplicationServices()
                .UseNpgsql(host.Database.GetDbConnection())
                .UseWorkflowPostgreSqlSchema()
                .Options);

        await using var transaction = await host.Database.BeginTransactionAsync();
        var seam = new ReeveWorkflowEditorTransaction(host, overTheSameConnection, WorkflowContextForTests.CompanionsFor(host));

        await using (await seam.BeginAsync())
        {
            overTheSameConnection.Database.CurrentTransaction.Should().NotBeNull(
                "the scope has to enlist what it was handed, not assume it already was");
        }

        overTheSameConnection.Database.CurrentTransaction.Should().BeNull("the scope undoes its own enlistment");
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task A_scope_left_open_by_a_throw_still_gives_the_connection_back()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var workflow = host.WorkflowStore();

        await using (var transaction = await host.Database.BeginTransactionAsync())
        {
            var seam = new ReeveWorkflowEditorTransaction(host, workflow, WorkflowContextForTests.CompanionsFor(host));
            var thrown = async () =>
            {
                await using (await seam.BeginAsync())
                {
                    throw new InvalidOperationException("the write failed");
                }
            };

            await thrown.Should().ThrowAsync<InvalidOperationException>();
            await transaction.RollbackAsync();
        }

        var read = async () => await workflow.Workflows.CountAsync();
        await read.Should().NotThrowAsync();
    }

    public enum CompanionFailure
    {
        Joining,
        Writing,
    }

    [Theory]
    [InlineData(CompanionFailure.Joining)]
    [InlineData(CompanionFailure.Writing)]
    public async Task A_companion_that_fails_leaves_no_row_no_transaction_and_both_contexts_usable(CompanionFailure failure)
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var workflow = host.WorkflowStore();
        var ownerId = Guid.NewGuid();
        host.SeedUser(ownerId);
        await host.SaveChangesAsync();
        var workflowId = Guid.NewGuid();
        await host.SeedWorkflowAsync(SeededWorkflow.New(workflowId, "Written", null, "{}", null, null, true, ownerId, DateTimeOffset.UtcNow));
        host.ClearBoth();
        var slot = new WorkflowWriteCompanionSlot();
        var seam = new ReeveWorkflowEditorTransaction(host, workflow, slot);

        using (slot.Accompany(new FailingCompanion(host, workflowId, failure)))
        {
            var write = async () =>
            {
                await using var scope = await seam.BeginAsync();
                await scope.CommitAsync();
            };

            await write.Should().ThrowAsync<InvalidOperationException>();
        }

        slot.For(null).Should().BeNull();
        host.Database.CurrentTransaction.Should().BeNull();
        workflow.Database.CurrentTransaction.Should().BeNull();
        workflow.Database.GetDbConnection().Should().NotBeSameAs(host.Database.GetDbConnection());
        host.ChangeTracker.Entries().Should().BeEmpty();
        (await host.WorkflowEnabledStates.AsNoTracking().AnyAsync(state => state.WorkflowId == workflowId)).Should().BeFalse();
        var read = async () => await workflow.Workflows.CountAsync();
        await read.Should().NotThrowAsync();
    }

    private sealed class FailingCompanion(ReeveDbContext host, Guid workflowId, CompanionFailure failure) : IWorkflowWriteCompanion
    {
        public bool TakesPartIn(WorkflowWriteIntent? intent) => true;

        public Task<Func<CancellationToken, Task>> JoinAsync(CancellationToken cancellationToken) =>
            failure == CompanionFailure.Joining
                ? throw new InvalidOperationException("joining failed")
                : Task.FromResult<Func<CancellationToken, Task>>(async token =>
                {
                    host.WorkflowEnabledStates.Add(new Reeve.Domain.Entities.WorkflowEnabledState(workflowId, true));
                    await host.SaveChangesAsync(token);
                    throw new InvalidOperationException("writing failed");
                });
    }
}
