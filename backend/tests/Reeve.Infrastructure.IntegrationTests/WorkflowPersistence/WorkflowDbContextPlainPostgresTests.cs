using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

public sealed class WorkflowDbContextPlainPostgresTests(PlainPostgresFixture fixture)
    : IClassFixture<PlainPostgresFixture>
{
    private static readonly string[] ExpectedTables =
    [
        "execution_node_log",
        "machine_run_budgets",
        "machine_run_pins",
        "machine_run_waits",
        "machine_runs",
        "workflow_compilations",
        "workflow_debug_blobs",
        "workflow_debug_sessions",
        "workflow_debug_snapshots",
        "workflow_execution_log_entries",
        "workflow_execution_logs",
        "workflow_executions_state",
        "workflow_restart_generations",
        "workflow_restart_waiters",
        "workflow_suspension_dependency_keys",
        "workflow_suspensions",
        "workflow_versions",
        "workflows"
    ];

    private static WorkflowDbContext NewContext(string connectionString) =>
        new(new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(connectionString)
            .Options);

    [Fact]
    public async Task The_database_really_has_no_timescale_in_it()
    {
        var connectionString = await fixture.CreateDatabaseAsync();

        (await ScalarAsync(connectionString, "SELECT count(*) FROM pg_extension WHERE extname = 'timescaledb';"))
            .Should().Be(0);
        (await ScalarAsync(connectionString, "SELECT count(*) FROM pg_available_extensions WHERE name = 'timescaledb';"))
            .Should().Be(0);
    }

    [Fact]
    public async Task The_library_context_creates_its_tables_on_a_plain_postgres()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        await using var context = NewContext(connectionString);
        await context.Database.EnsureCreatedAsync();

        var tables = await ListAsync(
            connectionString,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'automation' ORDER BY table_name;");

        tables.Should().Equal(ExpectedTables);
    }

    [Fact]
    public async Task The_execution_step_table_is_keyed_on_id_alone()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        await using var context = NewContext(connectionString);
        await context.Database.EnsureCreatedAsync();

        var key = await ListAsync(
            connectionString,
            """
            SELECT c.column_name
            FROM information_schema.table_constraints t
            JOIN information_schema.key_column_usage c
              ON c.constraint_name = t.constraint_name AND c.table_schema = t.table_schema
            WHERE t.table_schema = 'automation'
              AND t.table_name = 'execution_node_log'
              AND t.constraint_type = 'PRIMARY KEY'
            ORDER BY c.ordinal_position;
            """);

        key.Should().Equal("Id");
    }

    [Fact]
    public async Task The_hosts_own_context_cannot_migrate_this_database()
    {
        var connectionString = await fixture.CreateDatabaseAsync();
        await using var host = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .Options);

        var act = async () => await host.Database.MigrateAsync();

        await act.Should().ThrowAsync<Exception>();
    }

    private static async Task<long> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string[]> ListAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();

        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return [.. values];
    }
}
