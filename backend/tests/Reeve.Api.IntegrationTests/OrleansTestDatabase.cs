using Npgsql;

namespace Reeve.Api.IntegrationTests;

internal static class OrleansTestDatabase
{
    public static string NameOf(string primaryDatabase) => $"{primaryDatabase}_orleans";

    public static string ConnectionStringFor(string primaryConnectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(primaryConnectionString);
        builder.Database = NameOf(builder.Database!);
        return builder.ConnectionString;
    }

    public static async Task RecreateAsync(NpgsqlConnection admin, string primaryDatabase)
    {
        await DropAsync(admin, primaryDatabase);
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{NameOf(primaryDatabase)}\" TEMPLATE template0;", admin);
        await create.ExecuteNonQueryAsync();
    }

    public static async Task DropAsync(NpgsqlConnection admin, string primaryDatabase)
    {
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{NameOf(primaryDatabase)}\" WITH (FORCE);", admin);
        await drop.ExecuteNonQueryAsync();
    }
}
