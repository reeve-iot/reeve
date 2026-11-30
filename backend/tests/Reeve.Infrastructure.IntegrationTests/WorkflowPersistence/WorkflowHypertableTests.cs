using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowHypertableTests
{
    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private static async Task<Guid> SeedRunAsync(ReeveDbContext host, DateTimeOffset stepStart)
    {
        var ownerId = Guid.NewGuid();
        host.Users.Add(new User(ownerId, "hyper", "hyper", "hyper@example.com", UserStatus.Active, false));

        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "hypertable", null, "{}", null, null, true, ownerId, DateTimeOffset.UtcNow);
        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, "{}", null, null, ownerId, DateTimeOffset.UtcNow);
        var log = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, version.Id, null,
            WorkflowExecutionStatus.Succeeded, stepStart);
        var step = new WorkflowExecutionStep(
            Guid.NewGuid(), log.Id, "node-1", "Delay", stepStart, stepStart.AddSeconds(1), 1000,
            WorkflowExecutionStepStatus.Succeeded, 0, null, null, null, null);

        await using var library = WorkflowContextForTests.SharingStoreWith(host);
        library.Workflows.Add(workflow);
        library.WorkflowVersions.Add(version);
        library.WorkflowExecutionLogs.Add(log);
        library.WorkflowExecutionSteps.Add(step);
        await host.SaveChangesAsync();
        await library.SaveChangesAsync();

        return log.Id;
    }

    [Fact]
    public async Task The_step_table_is_a_hypertable_partitioned_on_the_column_the_add_on_names()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var connectionString = host.Database.GetConnectionString()!;

        var dimension = await ScalarAsync(connectionString,
            """
            SELECT d.column_name
            FROM timescaledb_information.hypertables h
            JOIN timescaledb_information.dimensions d
              ON d.hypertable_schema = h.hypertable_schema AND d.hypertable_name = h.hypertable_name
            WHERE h.hypertable_schema = 'automation' AND h.hypertable_name = 'execution_node_log';
            """);

        dimension.Should().Be("StartedAt");
    }

    [Fact]
    public async Task An_execution_log_whose_steps_are_compressed_can_still_be_deleted()
    {
        await using var host = await TestDbContextFactory.CreateAsync();
        var connectionString = host.Database.GetConnectionString()!;

        var logId = await SeedRunAsync(host, DateTimeOffset.UtcNow.AddDays(-30));

        await ScalarAsync(connectionString,
            """
            ALTER TABLE automation.execution_node_log
            SET (timescaledb.compress, timescaledb.compress_segmentby = '"ExecutionLogId"');
            """);

        await ScalarAsync(connectionString,
            """
            SELECT count(compress_chunk(chunk, if_not_compressed => true))
            FROM show_chunks('automation.execution_node_log') AS chunk;
            """);

        (await ScalarAsync(connectionString,
            """
            SELECT count(*) FROM timescaledb_information.chunks
            WHERE hypertable_schema = 'automation' AND hypertable_name = 'execution_node_log'
              AND is_compressed;
            """)).Should().Be(1L, "the delete below proves nothing against an uncompressed chunk");

        await using var library = WorkflowContextForTests.SharingStoreWith(host);
        var log = await library.WorkflowExecutionLogs.SingleAsync(entity => entity.Id == logId);
        library.WorkflowExecutionLogs.Remove(log);

        var delete = async () => await library.SaveChangesAsync();
        await delete.Should().NotThrowAsync();

        (await ScalarAsync(connectionString,
            """SELECT count(*) FROM automation.execution_node_log;"""))
            .Should().Be(0L, "the steps cascade with their log, compressed or not");
    }
}
