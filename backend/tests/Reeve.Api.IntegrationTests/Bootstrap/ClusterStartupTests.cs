using System.Text.RegularExpressions;
using AwesomeAssertions;
using Npgsql;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed partial class ClusterStartupTests : IAsyncLifetime
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(3);

    private readonly MultiReplicaTotpTestFixture fixture = new();

    public async ValueTask InitializeAsync() => await fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Fact]
    public async Task The_migration_job_creates_the_cluster_schema_and_exits_0_with_no_redis()
    {
        using var job = Start(MigrationJobEnvironment("reeve-migrate"), "--migrate-only");

        var exitCode = await job.WaitForExitAsync(ProcessTimeout);

        exitCode.Should().Be(0, job.Log);
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var applied = new NpgsqlCommand(
            "SELECT count(*) FROM reeve_cluster.\"__ClusterMigrationsHistory\" WHERE \"MigrationId\" LIKE '%\\_ClusterInitialBaseline'",
            connection);
        ((long)(await applied.ExecuteScalarAsync())!).Should().Be(1);
        await using var historyTable = new NpgsqlCommand("SELECT to_regclass('reeve_cluster.migration_history') IS NULL", connection);
        ((bool)(await historyTable.ExecuteScalarAsync())!).Should().BeTrue("cluster library 3.1.0 drops the historyTable history table");
        await using var members = new NpgsqlCommand("SELECT count(*) FROM reeve_cluster.member", connection);
        ((long)(await members.ExecuteScalarAsync())!).Should().Be(0, "the job exits before it could join");
    }

    [Fact]
    public async Task The_skip_command_opens_and_closes_a_skip_without_joining_the_cluster()
    {
        using (var migration = Start(MigrationJobEnvironment("reeve-migrate"), "--migrate-only"))
        {
            (await migration.WaitForExitAsync(ProcessTimeout)).Should().Be(0, migration.Log);
        }

        using var open = Start(
            ServingEnvironment("reeve-skip-cli", "00:00:30", out _),
            "--cluster-skip", "open", "--type", "egress", "--from", "1000000", "--reason", "integration test", "--by", "operator");
        (await open.WaitForExitAsync(ProcessTimeout)).Should().Be(0, open.Log);
        var opened = OpenedSkip().Match(open.Log);
        opened.Success.Should().BeTrue(open.Log);
        var id = opened.Groups[1].Value;

        foreach (var attempt in new[] { 1, 2 })
        {
            using var close = Start(
                ServingEnvironment("reeve-skip-cli", "00:00:30", out _),
                "--cluster-skip", "close", "--id", id, "--by", "operator");
            (await close.WaitForExitAsync(ProcessTimeout)).Should().Be(0, $"close attempt {attempt}\n{close.Log}");
        }

        using var unknown = Start(
            ServingEnvironment("reeve-skip-cli", "00:00:30", out _),
            "--cluster-skip", "close", "--id", "999999999", "--by", "operator");
        (await unknown.WaitForExitAsync(ProcessTimeout)).Should().Be(1, unknown.Log);

        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var members = new NpgsqlCommand("SELECT count(*) FROM reeve_cluster.member", connection);
        ((long)(await members.ExecuteScalarAsync())!).Should().Be(0, "the command exits before it could join");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_replica_id_refuses_the_host_before_it_is_built(bool migrateOnly)
    {
        var environment = migrateOnly
            ? MigrationJobEnvironment(replicaId: null)
            : ServingEnvironment(replicaId: null, "00:00:30", out _);
        using var host = migrateOnly ? Start(environment, "--migrate-only") : Start(environment);

        var exitCode = await host.WaitForExitAsync(ProcessTimeout);

        exitCode.Should().NotBe(0, host.Log);
        host.Log.Should().Contain("REPLICA_ID");
    }

    private Dictionary<string, string> MigrationJobEnvironment(string? replicaId) =>
        ChildHostEnvironment.MigrationJob(fixture, replicaId);

    private Dictionary<string, string> ServingEnvironment(string? replicaId, string leaseTtl, out int port) =>
        ChildHostEnvironment.Serving(fixture, replicaId, leaseTtl, out port);

    private static ChildHost Start(Dictionary<string, string> environment, params string[] arguments) =>
        ChildHost.Start(environment, arguments);

    [GeneratedRegex(@"Opened (\d+)")]
    private static partial Regex OpenedSkip();
}
