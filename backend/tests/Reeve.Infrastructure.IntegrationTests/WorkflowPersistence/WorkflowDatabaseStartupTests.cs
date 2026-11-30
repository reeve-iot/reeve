using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.IntegrationTests.WorkflowPersistence;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowDatabaseStartupTests
{
    private const string HistoryTableCount =
        """SELECT count(*) FROM automation."__WorkflowMigrationsHistory";""";

    private static ServiceProvider Provider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflows(workflows => workflows.ConfigureDbContext(options => options.UseNpgsql(connectionString)))
            .AddPostgreSqlSchema();

        return services.BuildServiceProvider();
    }

    private static Task<long?> HistoryRowsAsync(string connectionString) =>
        ScalarAsync(connectionString, HistoryTableCount);

    private static async Task<long?> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        try
        {
            return (long?)await command.ExecuteScalarAsync();
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return null;
        }
    }

    [Fact]
    public async Task Verify_only_refuses_a_database_nothing_has_migrated_yet_and_accepts_it_afterwards()
    {
        await using var host = await TestDbContextFactory.CreateAsync(ensureCreated: false);
        var connectionString = host.Database.GetConnectionString()!;

        await using var provider = Provider(connectionString);

        var verifyFirst = async () => await provider.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.VerifyOnly);
        (await verifyFirst.Should().ThrowAsync<WorkflowDatabaseNotReadyException>())
            .Which.Message.Should().Contain("unapplied migration");

        await provider.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.MigrateThenVerify);
        var afterMigrate = await HistoryRowsAsync(connectionString);
        afterMigrate.Should().BeGreaterThan(0, "the migrate pass has to record what it applied");

        await provider.EnsureWorkflowsDatabaseAsync(WorkflowDatabaseMode.VerifyOnly);

        (await HistoryRowsAsync(connectionString)).Should().Be(
            afterMigrate,
            "VerifyOnly reads the history, so it must leave the row count exactly as the migrate pass left it");
    }
}
