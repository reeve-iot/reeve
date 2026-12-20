using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Infrastructure.Cluster.HostWindow;
using Reeve.Infrastructure.OrleansStore;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.OrleansStore;

[Collection("InfrastructureIntegration")]
public sealed class OrleansStoreKeepsApplicationTablesTests
{
    private static readonly StoreVersion First = new("10.4.2+store.1");
    private static readonly StoreVersion Second = new("10.4.2+store.2");

    [Fact]
    public async Task No_table_of_the_application_model_is_in_the_store_schema_and_all_survive_a_reinstall()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var connectionString = db.Database.GetConnectionString()!;
        var defaultSchema = db.Model.GetDefaultSchema();
        var tables = db.Model.GetEntityTypes()
            .Where(entity => entity.GetTableName() is not null)
            .Select(entity => (Schema: entity.GetSchema() ?? defaultSchema ?? "public", Table: entity.GetTableName()!))
            .Distinct()
            .ToList();
        var installer = new OrleansStoreInstaller(
            Options.Create(new OrleansDatabaseOptions { ConnectionString = OrleansDatabaseOptions.InSchema(connectionString) }),
            new NoOtherMembers(),
            NullLogger<OrleansStoreInstaller>.Instance);

        await installer.EnsureAsync(First);
        var recreated = await installer.EnsureAsync(Second);

        recreated.Should().Be(new OrleansStoreAction.Recreate());
        tables.Should().NotBeEmpty().And.NotContain(table => table.Schema == OrleansDatabaseOptions.SchemaName);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var missing = new List<string>();
        foreach (var (schema, table) in tables)
        {
            await using var command = new NpgsqlCommand("SELECT to_regclass(format('%I.%I', @schema::text, @table::text)) IS NOT NULL", connection);
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("table", table);
            if (await command.ExecuteScalarAsync() is not true)
            {
                missing.Add($"{schema}.{table}");
            }
        }

        missing.Should().BeEmpty();
    }

    private sealed class NoOtherMembers : IHostWindowCheck
    {
        public Task DecideAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RaiseFloorAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> OtherMembersLiveAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    }
}
