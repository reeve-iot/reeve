using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using Reeve.Tests.Shared;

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
            var seam = new ReeveWorkflowEditorTransaction(host, workflow, new RecordingWorkflowWriteLog());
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
        var seam = new ReeveWorkflowEditorTransaction(host, host.WorkflowStore(), new RecordingWorkflowWriteLog());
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
                .UseNpgsql(host.Database.GetDbConnection())
                .Options);

        await using var transaction = await host.Database.BeginTransactionAsync();
        var seam = new ReeveWorkflowEditorTransaction(host, overTheSameConnection, new RecordingWorkflowWriteLog());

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
            var seam = new ReeveWorkflowEditorTransaction(host, workflow, new RecordingWorkflowWriteLog());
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

    [Fact]
    public async Task An_owned_scopes_commit_tells_the_log_once_with_its_own_transaction_before_it_commits()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var workflow = host.WorkflowStore();
        var log = new RecordingWorkflowWriteLog();
        var seam = new ReeveWorkflowEditorTransaction(host, workflow, log);

        await using (var scope = await seam.BeginAsync())
        {
            var own = workflow.Database.CurrentTransaction;
            log.Calls.Should().BeEmpty("nothing is committing yet");

            await scope.CommitAsync();

            var call = log.Calls.Should().ContainSingle().Subject;
            call.Transaction.Should().BeSameAs(own, "the entry must be in the transaction that commits");
            call.StillOpen.Should().BeTrue("an entry appended after the commit would not be atomic with it");
        }
    }

    [Fact]
    public async Task An_owned_scope_disposed_without_committing_tells_the_log_nothing()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var log = new RecordingWorkflowWriteLog();
        var seam = new ReeveWorkflowEditorTransaction(host, host.WorkflowStore(), log);

        await (await seam.BeginAsync()).DisposeAsync();

        log.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_borrowed_scope_hands_its_entry_to_the_host_committer()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var log = new RecordingWorkflowWriteLog();
        var seam = new ReeveWorkflowEditorTransaction(host, host.WorkflowStore(), log);

        await using var transaction = await host.Database.BeginTransactionAsync();
        await using (var scope = await seam.BeginAsync())
        {
            await scope.CommitAsync();
        }

        log.Calls.Should().BeEmpty();
        log.Deferred.Should().ContainSingle().Which.Should().BeNull();
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task An_enlisted_scope_hands_its_entry_to_the_host_committer()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        await using var overTheSameConnection = new WorkflowDbContext(
            new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(host.Database.GetDbConnection()).Options);
        var log = new RecordingWorkflowWriteLog();
        var seam = new ReeveWorkflowEditorTransaction(host, overTheSameConnection, log);

        await using var transaction = await host.Database.BeginTransactionAsync();
        await using (var scope = await seam.BeginAsync())
        {
            await scope.CommitAsync();
        }

        log.Calls.Should().BeEmpty();
        log.Deferred.Should().ContainSingle().Which.Should().BeNull();
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task A_joined_scope_tells_the_log_nothing_because_whoever_began_the_transaction_commits()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var workflow = host.WorkflowStore();
        var log = new RecordingWorkflowWriteLog();
        var seam = new ReeveWorkflowEditorTransaction(host, workflow, log);

        await using var transaction = await workflow.Database.BeginTransactionAsync();
        await using (var scope = await seam.BeginAsync())
        {
            await scope.CommitAsync();
        }

        log.Calls.Should().BeEmpty();
        await transaction.RollbackAsync();
    }
}
