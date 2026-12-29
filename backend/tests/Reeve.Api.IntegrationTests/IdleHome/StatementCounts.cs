using System.Text.RegularExpressions;
using Npgsql;

namespace Reeve.Api.IntegrationTests.IdleHome;

internal sealed partial class StatementCounts(string connectionString) : IAsyncDisposable
{
    private readonly NpgsqlDataSource database = NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(connectionString) { NoResetOnClose = true });

    public async Task StartAsync()
    {
        await ExecuteAsync("CREATE EXTENSION IF NOT EXISTS pg_stat_statements");
        await ExecuteAsync("SELECT pg_stat_statements_reset(0, (SELECT oid FROM pg_database WHERE datname = current_database()), 0)");
    }

    public async Task<IReadOnlyList<CountedStatement>> ReadAsync()
    {
        await using var command = database.CreateCommand("""
            SELECT query, sum(calls)::bigint
            FROM pg_stat_statements
            WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND query NOT LIKE '%pg_stat_statements%' AND query NOT LIKE '%observed_beat%'
            GROUP BY query
            ORDER BY 2 DESC, 1
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var statements = new List<CountedStatement>();
        while (await reader.ReadAsync())
        {
            statements.Add(new CountedStatement(Spaces().Replace(reader.GetString(0), " ").Trim(), reader.GetInt64(1)));
        }

        return statements;
    }

    public async Task<DateTime> LastBeatAsync(string siloName)
    {
        await using var command = database.CreateCommand(
            "SELECT max(iamalivetime) AS observed_beat FROM cluster.orleansmembershiptable WHERE siloname LIKE $1");
        command.Parameters.AddWithValue($"%{siloName}%");
        return (DateTime)(await command.ExecuteScalarAsync())!;
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private async Task ExecuteAsync(string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

internal sealed record CountedStatement(string Text, long Calls);
