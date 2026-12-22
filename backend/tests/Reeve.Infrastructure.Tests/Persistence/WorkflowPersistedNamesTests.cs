using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class WorkflowPersistedNamesTests
{
    private static WorkflowDbContext NewContext() =>
        new(new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql("Host=localhost;Database=model-only")
            .UseWorkflowPostgreSqlSchema()
            .Options);

    private static string DescribeMapping()
    {
        using var context = NewContext();
        var model = context.GetService<IDesignTimeModel>().Model;
        return string.Join("\n", WorkflowMappingDescription.Describe(model));
    }

    [Fact]
    public void Every_table_column_schema_and_check_constraint_keeps_its_persisted_name()
    {
        var actual = DescribeMapping().Split('\n');
        var expected = ExpectedMapping.Split('\n');

        actual.Except(expected).Should().BeEmpty("these persisted names are new or renamed");
        expected.Except(actual).Should().BeEmpty("these persisted names disappeared");
        actual.Should().Equal(expected, "the mapping must also keep its order");
    }

    [Fact]
    public void Two_of_the_eleven_tables_are_deliberately_not_snake_case()
    {
        var actual = DescribeMapping();
        actual.Should().Contain("column BlockTypeId").And.Contain("column DurationMs");
        actual.Should().Contain("automation.execution_node_log <- WorkflowExecutionStep");
    }

    private const string ExpectedMapping =
        """
        automation.workflows <- Workflow
            column checkpoint_policy_json
            column created_at_utc
            column created_by_user_id
            column current_version_id
            column description
            column draft_version_id
            column execution_timeout_seconds
            column has_import_warnings
            column host_metadata
            column id
            column import_warnings_json
            column max_concurrent_runs
            column max_queued_runs
            column mode
            column name
            column overflow_behavior
            column retry_policy_json
            column revision
            column updated_at_utc
            column wait_poll_interval_seconds
        automation.workflow_debug_sessions <- WorkflowDebugSession
            column created_at_utc
            column id
            column last_activity_utc
            column owner_user_id
            column status
            column workflow_execution_log_id
            column workflow_id
        automation.workflow_debug_snapshots <- WorkflowDebugSnapshot
            column captured_at_utc
            column debug_session_id
            column id
            column node_id
        automation.workflow_execution_logs <- WorkflowExecutionLog
            column attempt_number
            column automation_id
            column completed_at_utc
            column error_message
            column failure_reason
            column id
            column outputs_json
            column owner_user_id
            column result_outputs_json
            column start_chain
            column start_kind
            column started_at_utc
            column status
            column trigger_id
            column workflow_id
            column workflow_version_id
        automation.workflow_execution_log_entries <- WorkflowExecutionLogEntry
            column AttemptNumber
            column BlockTypeId
            column CallStackJson
            column DataJson
            column ExecutionLogId
            column Id
            column IterationIndex
            column Level
            column Message
            column NodeId
            column Timestamp
        automation.workflow_executions_state <- WorkflowExecutionState
            column completed_at_utc
            column current_block_path
            column execution_id
            column failure_reason
            column last_transition_utc
            column owned_by_replica_id
            column parent_execution_id
            column pinned_versions_json
            column started_at_utc
            column status
            column trigger_source
            column variables_json
            column version
            column wait_for_event_key
            column wait_until_utc
            column workflow_id
            column workflow_version
            check CK_workflow_executions_state_status = status IN ('Pending','Running','Sleeping','Waiting','Completed','Failed','Cancelled','Suspended')
        automation.execution_node_log <- WorkflowExecutionStep
            column AttemptNumber
            column CallStackJson
            column DurationMs
            column EndedAt
            column ErrorJson
            column ErrorMessage
            column ErrorStackTrace
            column ExecutionLogId
            column Id
            column InputsJson
            column NodeId
            column NodeType
            column OutputsJson
            column SortOrder
            column StartedAt
            column Status
        automation.workflow_restart_generations <- WorkflowRestartGeneration
            column issued
            column started
            column workflow_id
        automation.workflow_restart_waiters <- WorkflowRestartWaiter
            column generation
            column live_until_unix_ms
            column workflow_id
        automation.workflow_suspensions <- WorkflowSuspension
            column block_id
            column config_json
            column execution_log_id
            column id
            column kind
            column outcome_json
            column resolved_at_utc
            column state_payload_json
            column status
            column suspended_at_utc
            column take_count
            column timeout_at_utc
            column workflow_id
        automation.workflow_versions <- WorkflowVersion
            column change_message
            column created_at_utc
            column created_by_user_id
            column definition_json
            column id
            column input_parameters_json
            column is_published
            column output_parameters_json
            column published_at_utc
            column version_number
            column workflow_id
        """;
}
