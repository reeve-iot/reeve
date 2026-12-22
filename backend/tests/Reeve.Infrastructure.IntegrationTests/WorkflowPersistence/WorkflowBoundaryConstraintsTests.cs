using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowBoundaryConstraintsTests
{
    private static async Task<List<string>> QueryAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();

        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private const string InboundKeys =
        """
        SELECT c.conname || ' ' || rel.relname || '.' || att.attname
               || ' -> ' || ref.relname || ' delete=' || c.confdeltype::text
        FROM pg_constraint c
        JOIN pg_class rel ON rel.oid = c.conrelid
        JOIN pg_class ref ON ref.oid = c.confrelid
        JOIN pg_namespace refns ON refns.oid = ref.relnamespace
        JOIN unnest(c.conkey) AS k(attnum) ON TRUE
        JOIN pg_attribute att ON att.attrelid = rel.oid AND att.attnum = k.attnum
        WHERE c.contype = 'f'
          AND refns.nspname = 'automation'
          AND ref.relname IN (
            'workflows', 'workflow_versions', 'workflow_execution_logs', 'workflow_execution_log_entries',
            'execution_node_log', 'workflow_executions_state', 'workflow_suspensions',
            'workflow_debug_sessions', 'workflow_debug_snapshots', 'workflow_suspension_dependency_keys',
            'machine_runs', 'machine_run_budgets', 'machine_run_waits', 'machine_run_pins')
          AND rel.relname NOT IN (
            'workflows', 'workflow_versions', 'workflow_execution_logs', 'workflow_execution_log_entries',
            'execution_node_log', 'workflow_executions_state', 'workflow_suspensions',
            'workflow_debug_sessions', 'workflow_debug_snapshots', 'workflow_suspension_dependency_keys',
            'machine_runs', 'machine_run_budgets', 'machine_run_waits', 'machine_run_pins')
        ORDER BY 1;
        """;

    [Fact]
    public async Task The_boundary_is_crossed_by_exactly_the_two_inbound_keys_and_both_still_restrict()
    {
        await using var host = await TestDbContextFactory.CreateAsync();

        (await QueryAsync(host.Database.GetConnectionString()!, InboundKeys)).Should().Equal(
            "FK_automations_workflows_WorkflowId automations.WorkflowId -> workflows delete=r",
            "FK_blueprint_installations_workflows_WorkflowId blueprint_installations.WorkflowId "
                + "-> workflows delete=r");
    }

    [Fact]
    public async Task A_workflow_an_automation_binds_cannot_be_deleted_behind_the_guard_s_back()
    {
        await using var host = await TestDbContextFactory.CreateAsync();

        var ownerId = Guid.NewGuid();
        host.SeedUser(ownerId);

        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "bound", null, "{}", null, null, true, ownerId, DateTimeOffset.UtcNow);
        host.WorkflowStore().Workflows.Add(workflow);
        await host.WorkflowStore().SaveChangesAsync();

        host.Automations.Add(new Automation(
            Guid.NewGuid(), "binds it", null, workflow.Id, null, true, false, ownerId, DateTimeOffset.UtcNow));
        await host.SaveChangesAsync();

        var delete = async () => await host.WorkflowStore().Workflows
            .Where(w => w.Id == workflow.Id).ExecuteDeleteAsync();

        (await delete.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23001");
    }
}
