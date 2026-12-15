using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowWrittenByAnotherHandTests
{
    private readonly ILoggerFactory _loggerFactory = Substitute.For<ILoggerFactory>();
    private readonly IServiceScopeFactory _scopeFactory = Substitute.For<IServiceScopeFactory>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IServiceScope _scope = Substitute.For<IServiceScope>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    public WorkflowWrittenByAnotherHandTests()
    {
        _scopeFactory.CreateScope().Returns(_scope);
        _scope.ServiceProvider.Returns(_serviceProvider);
    }

    private const string Definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"node1","blockTypeId":"test-block","position":{"x":0,"y":0},"configuration":{}}],"edges":[{"id":"c_start","sourceNodeId":"start","targetNodeId":"node1","mappings":{}}]}""";

    [Fact]
    public async Task A_workflow_written_by_raw_sql_is_run_by_the_executor()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var connectionString = db.Database.GetConnectionString()!;

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await db.SaveChangesAsync();

        var workflowId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();

            await using (var insertWorkflow = new NpgsqlCommand(
                """
                INSERT INTO automation.workflows
                    (id, name, description, host_metadata, current_version_id, draft_version_id,
                     has_import_warnings, import_warnings_json, execution_timeout_seconds, retry_policy_json,
                     mode, max_concurrent_runs, max_queued_runs, overflow_behavior, wait_poll_interval_seconds,
                     created_by_user_id, created_at_utc, updated_at_utc)
                VALUES
                    (@id, 'written by hand', NULL, NULL, NULL, NULL,
                     FALSE, NULL, NULL, NULL,
                     0, 1, 10, 0, NULL,
                     @user, @now, @now);
                """, connection))
            {
                insertWorkflow.Parameters.AddWithValue("id", workflowId);
                insertWorkflow.Parameters.AddWithValue("user", userId);
                insertWorkflow.Parameters.AddWithValue("now", now);
                await insertWorkflow.ExecuteNonQueryAsync();
            }

            await using (var insertVersion = new NpgsqlCommand(
                """
                INSERT INTO automation.workflow_versions
                    (id, workflow_id, version_number, definition_json, input_parameters_json,
                     output_parameters_json, created_by_user_id, created_at_utc, change_message,
                     is_published, published_at_utc)
                VALUES
                    (@id, @workflow, 1, @definition::jsonb, NULL,
                     NULL, @user, @now, NULL,
                     TRUE, @now);
                UPDATE automation.workflows SET current_version_id = @id WHERE id = @workflow;
                """, connection))
            {
                insertVersion.Parameters.AddWithValue("id", versionId);
                insertVersion.Parameters.AddWithValue("workflow", workflowId);
                insertVersion.Parameters.AddWithValue("definition", Definition);
                insertVersion.Parameters.AddWithValue("user", userId);
                insertVersion.Parameters.AddWithValue("now", now);
                await insertVersion.ExecuteNonQueryAsync();
            }
        }

        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var blockPlugin = Substitute.For<IWorkflowBlockPlugin>();
        blockPlugin.ExecuteAsync(
                Arg.Any<IReadOnlyDictionary<string, object?>>(),
                Arg.Any<WorkflowBlockContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, object?> { ["output1"] = "val1" });

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("test-block");
        blockFactory.DisplayName.Returns("Test Block");
        blockFactory.Create().Returns(blockPlugin);

        var engine = TestWorkflowEngine.Create(
            _scopeFactory, new WorkflowBlockRegistry([blockFactory], [], true), _loggerFactory,
            TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        await engine.ExecuteAsync(workflowId, null, null);

        await blockPlugin.Received(1).ExecuteAsync(
            Arg.Any<IReadOnlyDictionary<string, object?>>(),
            Arg.Any<WorkflowBlockContext>(),
            Arg.Any<CancellationToken>());

        await using var read = new NpgsqlConnection(connectionString);
        await read.OpenAsync();
        await using var status = new NpgsqlCommand(
            "SELECT status FROM automation.workflow_execution_logs WHERE workflow_id = @id;", read);
        status.Parameters.AddWithValue("id", workflowId);
        var stored = await status.ExecuteScalarAsync();
        Convert.ToInt32(stored).Should().Be(
            (int)WorkflowExecutionStatus.Succeeded,
            "a definition row written by something other than the Editor is legitimate input to the Executor");
    }

    [Fact]
    public async Task A_workflow_row_with_no_version_row_is_refused_by_the_library_not_by_reeve()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var connectionString = db.Database.GetConnectionString()!;

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await db.SaveChangesAsync();

        var workflowId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO automation.workflows
                    (id, name, description, host_metadata, current_version_id, draft_version_id,
                     has_import_warnings, import_warnings_json, execution_timeout_seconds, retry_policy_json,
                     mode, max_concurrent_runs, max_queued_runs, overflow_behavior, wait_poll_interval_seconds,
                     created_by_user_id, created_at_utc, updated_at_utc)
                VALUES
                    (@id, 'no version row', NULL, NULL, NULL, NULL,
                     FALSE, NULL, NULL, NULL,
                     0, 1, 10, 0, NULL,
                     @user, @now, @now);
                """, connection);
            insert.Parameters.AddWithValue("id", workflowId);
            insert.Parameters.AddWithValue("user", userId);
            insert.Parameters.AddWithValue("now", now);
            await insert.ExecuteNonQueryAsync();
        }

        WorkflowContextForTests.ServedBy(_serviceProvider, db);

        var engine = TestWorkflowEngine.Create(
            _scopeFactory, new WorkflowBlockRegistry([], [], true), _loggerFactory,
            TestDomainMetrics.Create(), _notifier,
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        var run = async () => await engine.ExecuteAsync(workflowId, null, null);

        (await run.Should().ThrowAsync<Exception>()).Which.Should().Match<Exception>(
            thrown => thrown.GetType().Namespace!.StartsWith("ReeveWorkflow", StringComparison.Ordinal),
            "the version requirement is the library's admission rule, the same for every host");
    }
}
