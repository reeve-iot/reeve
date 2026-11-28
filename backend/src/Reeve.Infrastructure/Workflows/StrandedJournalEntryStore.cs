using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows;

public sealed class StrandedJournalEntryStore(
    IServiceScopeFactory scopeFactory, IOptions<PostgresOptions> postgres) : IStrandedJournalEntryStore
{
    private const string CheckpointFormat = ReeveWorkflow.Core.Execution.WorkflowRunCheckpoint.Format;

    private static readonly string Ended = string.Join(
        ", ",
        ReeveWorkflow.History.WorkflowExecutionHistoryRetentionService.TerminalStateStatuses.Select(s => $"'{s}'"));

    private static readonly string Sql = $"""
        WITH open_entries AS (
            SELECT l.id, l.started_at_utc
            FROM automation.workflow_execution_logs l
            WHERE l.status = 0
              AND l.started_at_utc < @openedBefore
              AND EXISTS (
                  SELECT 1
                  FROM automation.workflow_executions_state probe
                  WHERE probe.variables_json ->> 'JournalExecutionId' = l.id::text
                    AND probe.status IN ({Ended})
              )
            ORDER BY l.started_at_utc
            LIMIT @maxBatch
        )
        SELECT entry_id, execution_id, state_status, failure_reason, opened_at_utc
        FROM (
            SELECT DISTINCT ON (l.id)
                   l.id              AS entry_id,
                   s.execution_id    AS execution_id,
                   s.status          AS state_status,
                   s.failure_reason  AS failure_reason,
                   l.started_at_utc  AS opened_at_utc
            FROM open_entries l
            JOIN automation.workflow_executions_state s
              ON s.variables_json ->> 'JournalExecutionId' = l.id::text
            WHERE s.status IN ({Ended})
              AND s.variables_json ->> 'CheckpointFormat' = @format
              AND s.variables_json ->> 'NodeInFlight' IS NOT NULL
              AND s.variables_json ->> 'PreviousOutputsJson' IS NOT NULL
              AND s.variables_json ->> 'ExecutionStateId' = s.execution_id::text
              AND NOT EXISTS (
                  SELECT 1
                  FROM automation.workflow_executions_state busy
                  WHERE busy.variables_json ->> 'JournalExecutionId' = l.id::text
                    AND (busy.status NOT IN ({Ended})
                         OR COALESCE(busy.completed_at_utc, busy.last_transition_utc) >= @openedBefore)
              )
            ORDER BY l.id, COALESCE(s.completed_at_utc, s.last_transition_utc) DESC
        ) AS stranded
        ORDER BY opened_at_utc;
        """;

    public async Task<IReadOnlyList<StrandedJournalEntry>> FindStrandedAsync(
        DateTimeOffset openedBefore, int maxBatch, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();

        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = Sql;

            command.CommandTimeout = postgres.Value.CommandTimeoutSeconds;
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("openedBefore", openedBefore));
            command.Parameters.Add(new NpgsqlParameter<string>("format", CheckpointFormat));
            command.Parameters.Add(new NpgsqlParameter<int>("maxBatch", maxBatch));

            var found = new List<StrandedJournalEntry>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                found.Add(new StrandedJournalEntry
                {
                    EntryId = reader.GetGuid(0),
                    ExecutionId = reader.GetGuid(1),
                    StateStatus = Enum.Parse<WorkflowExecutionStateStatus>(reader.GetString(2)),
                    FailureReason = reader.IsDBNull(3) ? null : reader.GetString(3),
                    OpenedAtUtc = reader.GetFieldValue<DateTimeOffset>(4),
                });
            }

            return found;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
