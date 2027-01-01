using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class IdempotentMigrationScriptTests
{
    [Fact]
    public async Task Idempotent_scripts_provision_an_empty_database_library_first_and_re_running_them_is_a_no_op()
    {
        var libraryScript = GenerateLibraryIdempotentScript(out var libraryMigrations);
        var hostScript = GenerateIdempotentScript();

        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Idempotent_scripts_provision_an_empty_database_library_first_and_re_running_them_is_a_no_op),
            ensureCreated: false);
        var connectionString = db.Database.GetConnectionString()!;
        var hostMigrations = db.Database.GetMigrations().ToList();
        hostMigrations.Should().NotBeEmpty("a run with no migrations at all would prove nothing");
        libraryMigrations.Should().NotBeEmpty("a library script with no migrations would prove nothing");

        var firstRun = await ExecuteScriptAsync(connectionString, libraryScript)
            ?? await ExecuteScriptAsync(connectionString, hostScript);
        firstRun.Should().BeNull($"the idempotent scripts must run against an empty database. It failed with: {firstRun}");

        (await AppliedMigrationsAsync(connectionString, HostHistory)).Should().BeEquivalentTo(hostMigrations,
            "the host script died part-way through if it recorded fewer migrations than the assembly holds");
        (await AppliedMigrationsAsync(connectionString, LibraryHistory)).Should().BeEquivalentTo(libraryMigrations,
            "the library script died part-way through if it recorded fewer migrations than its assembly holds");

        var secondRun = await ExecuteScriptAsync(connectionString, libraryScript)
            ?? await ExecuteScriptAsync(connectionString, hostScript);
        secondRun.Should().BeNull($"re-running the idempotent scripts must be a no-op. It failed with: {secondRun}");

        (await AppliedMigrationsAsync(connectionString, HostHistory)).Should().BeEquivalentTo(hostMigrations);
        (await AppliedMigrationsAsync(connectionString, LibraryHistory)).Should().BeEquivalentTo(libraryMigrations);
    }

    private const string HostHistory = "\"public\".\"__EFMigrationsHistory\"";
    private const string LibraryHistory = "\"automation\".\"__WorkflowMigrationsHistory\"";

    private static string GenerateLibraryIdempotentScript(out IReadOnlyList<string> migrations)
    {
        using var context = new WorkflowDbContext(new DbContextOptionsBuilder<WorkflowDbContext>()
            .WithApplicationServices()
            .UseNpgsql("Host=localhost;Database=model-only;Username=none;Password=none")
            .UseWorkflowPostgreSqlSchema()
            .Options);
        migrations = [.. context.Database.GetMigrations()];
        return context.GetInfrastructure().GetRequiredService<IMigrator>()
            .GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
    }

    private static string GenerateIdempotentScript()
    {
        using var designTimeContext = new ReeveDbContextFactory().CreateDbContext([]);
        var migrator = designTimeContext.GetInfrastructure().GetRequiredService<IMigrator>();
        return migrator.GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
    }

    private static async Task<string?> ExecuteScriptAsync(string connectionString, string script)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(script, connection) { CommandTimeout = 300 };
        try
        {
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (PostgresException ex)
        {
            return $"{ex.SqlState} {ex.MessageText}{(ex.Position > 0 ? $" (at position {ex.Position})" : string.Empty)}";
        }
    }

    private static async Task<List<string>> AppliedMigrationsAsync(string connectionString, string historyTable)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand($"""SELECT "MigrationId" FROM {historyTable};""", connection);
        await using var reader = await command.ExecuteReaderAsync();

        var applied = new List<string>();
        while (await reader.ReadAsync())
        {
            applied.Add(reader.GetString(0));
        }
        return applied;
    }
}
