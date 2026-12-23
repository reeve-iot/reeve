using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Infrastructure.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowWrittenByAnotherHandTests
{
    private const string Definition = """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"node1","blockTypeId":"recording","position":{"x":0,"y":0},"configuration":{}}],"edges":[{"id":"c_start","sourceNodeId":"start","targetNodeId":"node1","mappings":{}}]}""";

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

        var block = new RecordingBlock(new RecordingLedger(), idempotent: true);
        var run = await StoredWorkflowRuns.RunAsync(
            db, new WorkflowBlockRegistry([block], [], true), workflowId, new ReeveMachineWorldOptions());

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>(
            "a definition row written by something other than the Editor is legitimate input to the Executor");
        run.Events.OfType<NodeFinished>().Should().ContainSingle(finished => finished.Node.NodeId == "node1");
    }
}
