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
    public void Two_of_the_library_s_tables_are_deliberately_not_snake_case()
    {
        var actual = DescribeMapping();
        actual.Should().Contain("column BlockTypeId").And.Contain("column DurationMs");
        actual.Should().Contain("automation.execution_node_log <- WorkflowExecutionStep");
    }

    private const string ExpectedMapping =
        """
        automation.machine_run_budgets <- MachineRunBudgetEntity
            column workflow_id
        automation.machine_runs <- MachineRunEntity
            column admission_order
            column admitted_at
            column automation_id
            column execution_id
            column finished_at
            column granted_at
            column history_cursor
            column image
            column outcome
            column owner_user_id
            column parked_kind
            column record_log_entries
            column revision
            column root_version_id
            column start_kind
            column state
            column trace_mode
            column updated_at
            column wait_sequence
            column workflow_id
            check ck_machine_runs_outcome = outcome IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')
            check ck_machine_runs_outcome_matches_state = (state = 'Finished') = (outcome IS NOT NULL)
            check ck_machine_runs_parked_kind = parked_kind IN ('Sleep', 'Trigger', 'Recheck')
            check ck_machine_runs_parked_kind_matches_state = (state = 'Parked') = (parked_kind IS NOT NULL)
            check ck_machine_runs_state = state IN ('Admitted', 'Queued', 'RestartPending', 'Running', 'Parked', 'Finished')
        automation.machine_run_pins <- MachineRunPinEntity
            column execution_id
            column version_id
            column workflow_id
        automation.machine_run_waits <- MachineRunWaitEntity
            column execution_id
            column key
            column wait_sequence
        automation.workflows <- Workflow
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
        automation.workflow_compilations <- WorkflowCompilation
            column block_sources_json
            column compiled_at_utc
            column compiler_version
            column definition_digest
            column dependency_hash
            column diagnostics_json
            column is_valid
            column workflow_version_id
        automation.workflow_execution_logs <- WorkflowExecutionLog
            column attempt_number
            column automation_id
            column completed_at_utc
            column error_message
            column failure_reason
            column id
            column outputs_json
            column owner_user_id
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
