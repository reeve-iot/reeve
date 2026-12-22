using System.Text.RegularExpressions;
using System.Diagnostics;
using AwesomeAssertions;
using Npgsql;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed partial class ClusterStartupTests(ITestOutputHelper output) : IAsyncLifetime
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
    public async Task A_serving_host_that_migrates_nothing_refuses_a_database_the_workflow_library_has_not_migrated()
    {
        using var serving = Start(ServingEnvironment("reeve-verify-only", "00:00:30", maxStartupSeconds: 60, out _));

        var exitCode = await serving.WaitForExitAsync(ProcessTimeout);

        exitCode.Should().Be(75, serving.Log);
        serving.Log.Should().Contain("WorkflowDatabaseNotReadyException");
    }

    [Fact]
    public async Task The_skip_command_opens_and_closes_a_skip_without_joining_the_cluster()
    {
        using (var migration = Start(MigrationJobEnvironment("reeve-migrate"), "--migrate-only"))
        {
            (await migration.WaitForExitAsync(ProcessTimeout)).Should().Be(0, migration.Log);
        }

        using var open = Start(
            ServingEnvironment("reeve-skip-cli", "00:00:30", maxStartupSeconds: 60, out _),
            "--cluster-skip", "open", "--type", "egress", "--from", "1000000", "--reason", "integration test", "--by", "operator");
        (await open.WaitForExitAsync(ProcessTimeout)).Should().Be(0, open.Log);
        var opened = OpenedSkip().Match(open.Log);
        opened.Success.Should().BeTrue(open.Log);
        var id = opened.Groups[1].Value;

        foreach (var attempt in new[] { 1, 2 })
        {
            using var close = Start(
                ServingEnvironment("reeve-skip-cli", "00:00:30", maxStartupSeconds: 60, out _),
                "--cluster-skip", "close", "--id", id, "--by", "operator");
            (await close.WaitForExitAsync(ProcessTimeout)).Should().Be(0, $"close attempt {attempt}\n{close.Log}");
        }

        using var unknown = Start(
            ServingEnvironment("reeve-skip-cli", "00:00:30", maxStartupSeconds: 60, out _),
            "--cluster-skip", "close", "--id", "999999999", "--by", "operator");
        (await unknown.WaitForExitAsync(ProcessTimeout)).Should().Be(1, unknown.Log);

        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var members = new NpgsqlCommand("SELECT count(*) FROM reeve_cluster.member", connection);
        ((long)(await members.ExecuteScalarAsync())!).Should().Be(0, "the command exits before it could join");
    }

    [Fact]
    public async Task The_floor_command_lowers_a_raised_floor_and_a_replica_refused_by_it_is_admitted_without_a_restart()
    {
        using (var migration = Start(MigrationJobEnvironment("reeve-migrate"), "--migrate-only"))
        {
            (await migration.WaitForExitAsync(ProcessTimeout)).Should().Be(0, migration.Log);
        }

        await using (var connection = new NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await connection.OpenAsync();
            await using var raise = new NpgsqlCommand(
                "UPDATE reeve_cluster.cluster SET version_floor = '999.0.0'", connection);
            (await raise.ExecuteNonQueryAsync()).Should().Be(1);
        }

        const string leaseTtl = "00:00:30";
        const int maxStartupSeconds = 240;
        var replicaId = $"floor-refused-{Guid.NewGuid():N}";
        var environment = ServingEnvironment(replicaId, leaseTtl, maxStartupSeconds, out var port);
        environment["Metrics__PrometheusEnabled"] = "true";
        using var joining = Start(environment);
        try
        {
            await WaitUntilAsync(
                async () => joining.HasExited || await FloorRefusalsAsync(port) > 0,
                "the replica to be refused by the version floor");
            joining.HasExited.Should().BeFalse(joining.Log);
            (await MemberStateAsync(replicaId)).Should().Be("joining", joining.Log);
            (await joining.WaitUntilReadyAsync(port, TimeSpan.FromSeconds(5))).Should().BeFalse(joining.Log);
            var epoch = await MemberEpochAsync(replicaId);
            epoch.Should().NotBeNull();

            using var command = Start(
                ServingEnvironment("reeve-floor-cli", leaseTtl, maxStartupSeconds: 60, out _),
                "--cluster-floor", "lower-version", "--version", "1.0.0", "--by", "operator");
            (await command.WaitForExitAsync(ProcessTimeout)).Should().Be(0, command.Log);
            command.Log.Should().Contain("Lowered version floor to 1.0.0");

            (await joining.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(joining.Log);
            joining.HasExited.Should().BeFalse(joining.Log);
            joining.Log.Should().NotContain("Watchdog");
            (await MemberEpochAsync(replicaId)).Should().Be(epoch);
            (await MemberStateAsync(replicaId)).Should().Be("active");

            using var refused = Start(
                ServingEnvironment("reeve-floor-cli", leaseTtl, maxStartupSeconds: 60, out _),
                "--cluster-floor", "lower-version", "--version", "none", "--by", "operator");
            (await refused.WaitForExitAsync(ProcessTimeout)).Should().Be(3, refused.Log);
            refused.Log.Should().Contain(replicaId);

            await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
            await connection.OpenAsync();
            await using var floor = new NpgsqlCommand(
                "SELECT version_floor, floor_moved_by FROM reeve_cluster.cluster", connection);
            await using var reader = await floor.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetString(0).Should().Be("1.0.0");
            reader.GetString(1).Should().Be("lower:operator");
            await reader.CloseAsync();

            await using var members = new NpgsqlCommand("SELECT count(*) FROM reeve_cluster.member", connection);
            ((long)(await members.ExecuteScalarAsync())!).Should().Be(1, "the management command does not join the cluster");
        }
        finally
        {
            output.WriteLine(joining.Log);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_replica_id_refuses_the_host_before_it_is_built(bool migrateOnly)
    {
        var environment = migrateOnly
            ? MigrationJobEnvironment(replicaId: null)
            : ServingEnvironment(replicaId: null, "00:00:30", maxStartupSeconds: 60, out _);
        using var host = migrateOnly ? Start(environment, "--migrate-only") : Start(environment);

        var exitCode = await host.WaitForExitAsync(ProcessTimeout);

        exitCode.Should().NotBe(0, host.Log);
        host.Log.Should().Contain("REPLICA_ID");
    }

    [Fact]
    public async Task A_join_refused_for_longer_than_the_start_up_budget_does_not_trip_the_watchdog()
    {
        const string leaseTtl = "01:00:00";
        const int maxStartupSeconds = 24;
        var replicaId = $"refused-{Guid.NewGuid():N}";
        using (var migration = Start(MigrationJobEnvironment("reeve-migrate"), "--migrate-only"))
        {
            (await migration.WaitForExitAsync(ProcessTimeout)).Should().Be(0, migration.Log);
        }

        var previousEnvironment = LongLeaseEnvironment(replicaId, leaseTtl, maxStartupSeconds: 60, out var previousPort);
        using (var previous = Start(previousEnvironment))
        {
            (await previous.WaitUntilReadyAsync(previousPort, ProcessTimeout)).Should().BeTrue(previous.Log);
            previous.Kill();
            await previous.WaitForExitAsync(TimeSpan.FromSeconds(30));
        }

        await WaitUntilAsync(async () => await ClusterConnectionsAsync() == 0, "the dead process's connections to end");
        var heldEpoch = await MemberEpochAsync(replicaId);
        heldEpoch.Should().NotBeNull("the dead process left its member row, lease still valid");
        var heldLeaseEnd = await MemberLeaseEndAsync(replicaId);
        heldLeaseEnd.Should().NotBeNull();

        var joiningEnvironment = LongLeaseEnvironment(replicaId, leaseTtl, maxStartupSeconds, out var port);
        joiningEnvironment["BackendCluster__SiloPort"] = previousEnvironment["BackendCluster__SiloPort"];
        using var joining = Start(joiningEnvironment);
        try
        {
            await WaitUntilAsync(async () => joining.HasExited || await ClusterConnectionsAsync() > 0, "the join to begin");
            var observed = Stopwatch.StartNew();
            while (observed.Elapsed < TimeSpan.FromSeconds(maxStartupSeconds + 7) && !joining.HasExited)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }

            var epochAtEnd = await MemberEpochAsync(replicaId);
            (await DatabaseClockIsBeforeAsync(heldLeaseEnd!.Value)).Should().BeTrue(
                $"the lease the dead process held lapsed before the observation ended, so the join was no longer refused and this run proves nothing\n{joining.Log}");
            joining.HasExited.Should().BeFalse(joining.Log);
            joining.Log.Should().NotContain("Watchdog");
            epochAtEnd.Should().Be(heldEpoch, "the join is still refused, so it waited through the budget");

            await using (var connection = new NpgsqlConnection(fixture.PostgresConnectionString))
            {
                await connection.OpenAsync();
                await using var delete = new NpgsqlCommand("DELETE FROM reeve_cluster.member WHERE replica_id = @id", connection);
                delete.Parameters.AddWithValue("id", replicaId);
                await delete.ExecuteNonQueryAsync();
            }

            (await joining.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(joining.Log);
            joining.HasExited.Should().BeFalse(joining.Log);
            joining.Log.Should().NotContain("Watchdog");
            (await MemberEpochAsync(replicaId)).Should().BeGreaterThan(heldEpoch!.Value, "the host joined afresh");
        }
        finally
        {
            output.WriteLine(joining.Log);
        }
    }

    private async Task<int> ClusterConnectionsAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE application_name LIKE 'reeve-cluster%' AND pid <> pg_backend_pid()", connection);
        return (int)(long)(await count.ExecuteScalarAsync())!;
    }

    private async Task<long?> MemberEpochAsync(string replicaId)
    {
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var epoch = new NpgsqlCommand("SELECT epoch FROM reeve_cluster.member WHERE replica_id = @id", connection);
        epoch.Parameters.AddWithValue("id", replicaId);
        return await epoch.ExecuteScalarAsync() as long?;
    }

    private async Task<DateTime?> MemberLeaseEndAsync(string replicaId)
    {
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var leaseEnd = new NpgsqlCommand("SELECT lease_expires_at FROM reeve_cluster.member WHERE replica_id = @id", connection);
        leaseEnd.Parameters.AddWithValue("id", replicaId);
        return await leaseEnd.ExecuteScalarAsync() as DateTime?;
    }

    private async Task<bool> DatabaseClockIsBeforeAsync(DateTime instant)
    {
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var clock = new NpgsqlCommand("SELECT clock_timestamp() < @instant", connection);
        clock.Parameters.Add(new NpgsqlParameter("instant", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = instant });
        return (bool)(await clock.ExecuteScalarAsync())!;
    }

    private async Task<string?> MemberStateAsync(string replicaId)
    {
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var state = new NpgsqlCommand("SELECT state FROM reeve_cluster.member WHERE replica_id = @id", connection);
        state.Parameters.AddWithValue("id", replicaId);
        return await state.ExecuteScalarAsync() as string;
    }

    private static async Task<double> FloorRefusalsAsync(int port)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            var body = await client.GetStringAsync($"http://127.0.0.1:{port}/metrics");
            return body.Split('\n')
                .Where(line => line.StartsWith("reeve_cluster_activation_refusals_total", StringComparison.Ordinal)
                    && line.Contains("activation.version-floor", StringComparison.Ordinal))
                .Select(line => double.Parse(line[(line.LastIndexOf(' ') + 1)..], System.Globalization.CultureInfo.InvariantCulture))
                .Sum();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or FormatException)
        {
            return 0;
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string expecting)
    {
        var deadline = DateTime.UtcNow + ProcessTimeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {expecting}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
    }

    private Dictionary<string, string> MigrationJobEnvironment(string? replicaId) =>
        ChildHostEnvironment.MigrationJob(fixture, replicaId);

    private Dictionary<string, string> LongLeaseEnvironment(string replicaId, string leaseTtl, int maxStartupSeconds, out int port)
    {
        var environment = ServingEnvironment(replicaId, leaseTtl, maxStartupSeconds, out port);
        environment["Cluster__CommandPendingTtl"] = "03:00:00";
        environment["Cluster__ProxyReadTimeout"] = "03:00:00";
        return environment;
    }

    private Dictionary<string, string> ServingEnvironment(string? replicaId, string leaseTtl, int maxStartupSeconds, out int port) =>
        ChildHostEnvironment.Serving(fixture, replicaId, leaseTtl, maxStartupSeconds, out port);

    private static ChildHost Start(Dictionary<string, string> environment, params string[] arguments) =>
        ChildHost.Start(environment, arguments);

    [GeneratedRegex(@"Opened (\d+)")]
    private static partial Regex OpenedSkip();
}
