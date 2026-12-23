using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Npgsql;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed class StartOrExitTests : IAsyncLifetime
{
    private const int StartFailed = 75;

    private const string FutureMigration = "99990101000000_FromTheFuture";

    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(4);

    private readonly MultiReplicaTotpTestFixture fixture = new();

    public async ValueTask InitializeAsync() => await fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Fact]
    public async Task An_unreachable_database_ends_the_start_and_the_same_command_serves_once_it_answers()
    {
        await using var link = new DatabaseLink(fixture.PostgresConnectionString);
        link.Cut();
        var environment = ServingEnvironment("start-unreachable", out var port);
        environment["ConnectionStrings__PrimaryDatabase"] = link.ConnectionString;
        environment["Database__StartupWaitSeconds"] = "3";

        using (var refused = ChildHost.Start(environment, []))
        {
            await AssertStartFailedAsync(refused, "[start] PostgresStartupWaitExpiredException: Postgres still could not be reached");
            refused.Errors.Should().Contain(line => line.Contains("Retrying"));
            refused.Log.Should().NotContain($"Password={new NpgsqlConnectionStringBuilder(link.ConnectionString).Password}");
        }

        link.Restore();
        using var serving = ChildHost.Start(environment, []);
        (await serving.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(serving.Log);
    }

    [Fact]
    public async Task A_database_a_later_build_migrated_ends_the_start()
    {
        await ChildHostEnvironment.MigrateAsync(fixture, ProcessTimeout);
        await ExecuteAsync(
            $"""INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('{FutureMigration}', '99.0.0')""");

        using var refused = ChildHost.Start(ServingEnvironment("start-older-build", out _), []);

        await AssertStartFailedAsync(refused, "[start] StartRefusedException: The database is newer than this build", FutureMigration);
    }

    [Fact]
    public async Task A_pending_migration_beside_a_replica_that_stays_ends_the_start_and_names_the_replica()
    {
        await ChildHostEnvironment.MigrateAsync(fixture, ProcessTimeout);
        await ExecuteAsync(
            """
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = (SELECT max("MigrationId") FROM "__EFMigrationsHistory");
            INSERT INTO reeve_cluster.member (replica_id, epoch, state, lease_expires_at, version, protocol, process_id)
            VALUES ('still-running', 1, 'active', clock_timestamp() + interval '1 day', '1.5.9', 1, gen_random_uuid());
            """);

        using var refused = ChildHost.Start(ServingEnvironment("start-beside-another", out _), []);

        await AssertStartFailedAsync(refused, "[start] StartRefusedException: This build has to migrate the database", "'still-running' (1.5.9)");
    }

    [Fact]
    public async Task A_serving_replica_stays_ready_while_the_database_is_gone()
    {
        await using var link = new DatabaseLink(fixture.PostgresConnectionString);
        var environment = ServingEnvironment("ready-without-database", out var port);
        environment["ConnectionStrings__PrimaryDatabase"] = link.ConnectionString;
        environment["Cluster__LeaseTtl"] = "01:00:00";
        environment["Cluster__CommandPendingTtl"] = "03:00:00";
        environment["Cluster__ProxyReadTimeout"] = "03:00:00";
        using var serving = ChildHost.Start(environment, []);
        (await serving.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(serving.Log);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        link.Cut();

        (await CheckAsync(client, "postgresql")).Should().Be("Degraded", serving.Log);
        using var ready = await client.GetAsync("/health/ready");
        ready.StatusCode.Should().Be(HttpStatusCode.OK, serving.Log);
    }

    [Fact]
    public async Task Variables_of_settings_no_longer_read_do_not_stop_the_start()
    {
        var environment = ServingEnvironment("start-removed-secret", out var port);
        environment["Cluster__Redis__AskAuthenticationKey_FILE"] = "/run/secrets/removed";
        environment["Cluster__Redis__AskAuthenticationPreviousKey"] = "short";
        environment["Cluster__Redis__AcceptUnauthenticatedAsks"] = "true";
        environment["Redis__ConnectionString"] = "127.0.0.1:1";
        environment["Redis__Password_FILE"] = "/run/secrets/removed";
        environment["Redis__StartupWaitSeconds"] = "not-a-number";

        using var serving = ChildHost.Start(environment, []);

        (await serving.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(serving.Log);
    }

    private static async Task<string?> CheckAsync(HttpClient client, string name)
    {
        using var details = JsonDocument.Parse(await client.GetStringAsync("/health/details"));
        return details.RootElement.GetProperty("checks").EnumerateArray()
            .Single(check => check.GetProperty("name").GetString() == name)
            .GetProperty("status").GetString();
    }

    private static async Task AssertStartFailedAsync(ChildHost host, params string[] expected)
    {
        (await host.WaitForExitAsync(ProcessTimeout)).Should().Be(StartFailed, host.Log);
        host.Errors.Should().ContainSingle(line => line.StartsWith("[start] ", StringComparison.Ordinal), host.Log)
            .Which.Should().ContainAll(expected);
        host.Errors.Should().NotContain(line => line.Contains("Unhandled exception") || line.StartsWith("   at "), host.Log);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private Dictionary<string, string> ServingEnvironment(string replicaId, out int port) =>
        ChildHostEnvironment.Serving(fixture, $"{replicaId}-{Guid.NewGuid():N}", "00:00:30", out port);
}
