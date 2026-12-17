using System.Globalization;
using System.Reflection;
using AwesomeAssertions;
using Npgsql;
using Reeve.Application.Bootstrap;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;
using Reeve.Infrastructure.Cluster.HostWindow;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed class StartupWindowTests(MultiReplicaTotpTestFixture fixture, ITestOutputHelper output)
    : IClassFixture<MultiReplicaTotpTestFixture>, IAsyncLifetime
{
    private readonly List<string> createdDatabases = [];

    private const int RefusalExitCode = 76;
    private const string OtherBuild = "0.0.1+other";
    private const string RollFrom = "1.0.0";
    private const string BelowRollFrom = "0.9.0";
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(3);
    private static readonly string ThisBuild = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public enum Mode
    {
        MigrateOnly,
        MigratesAtStartup,
        MigratesNothing,
        CompilationSweep,
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        foreach (var name in createdDatabases)
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
            await OrleansTestDatabase.DropAsync(connection, name);
        }
    }

    [Fact]
    public async Task A_fresh_database_boots_and_the_replica_joins()
    {
        var database = await NewDatabaseAsync();
        var replicaId = $"window-fresh-{Guid.NewGuid():N}";
        var environment = Serving(database, replicaId, Mode.MigratesAtStartup, out var port);

        using var host = ChildHost.Start(environment, []);
        try
        {
            (await host.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(host.Log);
            (await ScalarAsync<string>(database, "SELECT state FROM reeve_cluster.member WHERE replica_id = @id", ("id", replicaId)))
                .Should().Be("active");
        }
        finally
        {
            output.WriteLine(host.Log);
        }
    }

    [Theory]
    [InlineData(Mode.MigrateOnly, "active")]
    [InlineData(Mode.MigrateOnly, "draining")]
    [InlineData(Mode.MigratesAtStartup, "active")]
    [InlineData(Mode.MigratesAtStartup, "draining")]
    [InlineData(Mode.MigratesNothing, "active")]
    [InlineData(Mode.MigratesNothing, "draining")]
    [InlineData(Mode.CompilationSweep, "active")]
    public async Task A_replica_refuses_beside_a_lease_of_another_build_before_it_migrates_anything(Mode mode, string state)
    {
        var database = await NewDatabaseAsync();
        await ExecuteAsync(database, """
            CREATE SCHEMA reeve_cluster;
            CREATE TABLE reeve_cluster.member (
                replica_id text PRIMARY KEY, epoch bigint NOT NULL, state text NOT NULL, lease_expires_at timestamptz NOT NULL,
                version text NOT NULL, protocol integer NOT NULL, process_id uuid NOT NULL);
            """);
        await InsertMemberAsync(database, "backend-old", OtherBuild, state, TimeSpan.FromMinutes(10));

        var exit = await RunAsync(database, mode, $"window-{Guid.NewGuid():N}");

        exit.Code.Should().Be(RefusalExitCode, exit.Log);
        exit.Log.Should().Contain("backend-old").And.Contain(OtherBuild).And.Contain(ThisBuild);
        if (mode != Mode.MigratesNothing)
        {
            (await ScalarAsync<bool>(database, "SELECT to_regclass('public.\"__EFMigrationsHistory\"') IS NULL")).Should().BeTrue("no host migration ran");
        }
    }

    [Fact]
    public async Task A_refusal_is_not_a_boot_failure_and_two_refusals_then_a_start_do_not_engage_safe_mode()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        await InsertMemberAsync(database, "backend-old", OtherBuild, "active", TimeSpan.FromMinutes(10));
        var replicaId = $"window-safe-{Guid.NewGuid():N}";

        for (var refusal = 1; refusal <= 2; refusal++)
        {
            var exit = await RunAsync(database, Mode.MigratesNothing, replicaId);
            exit.Code.Should().Be(RefusalExitCode, exit.Log);
            if (refusal == 1)
            {
                await ExecuteAsync(database, """UPDATE bootstrap.replica_boot_state SET "ConsecutiveFailures" = 1 WHERE "ReplicaId" = @id""", ("id", replicaId));
            }
        }

        await using (var connection = await OpenAsync(database))
        {
            await using var read = new NpgsqlCommand(
                """SELECT "ConsecutiveFailures", "LastFailureUtc", "LastFailureReason" FROM bootstrap.replica_boot_state WHERE "ReplicaId" = @id""",
                connection);
            read.Parameters.AddWithValue("id", replicaId);
            await using var reader = await read.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetInt32(0).Should().Be(1, "a refusal leaves the failure count as it was");
            reader.IsDBNull(1).Should().BeFalse();
            reader.GetString(2).Should().StartWith(BootRefusal.ReasonPrefix).And.Contain("backend-old").And.Contain(OtherBuild);
        }

        await ExecuteAsync(database, "DELETE FROM reeve_cluster.member WHERE replica_id = 'backend-old'");
        var environment = Serving(database, replicaId, Mode.MigratesNothing, out var port);
        using var serving = ChildHost.Start(environment, []);
        try
        {
            (await serving.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(serving.Log);
            serving.Log.Should().NotContain("[safe-mode] Engaged");
        }
        finally
        {
            output.WriteLine(serving.Log);
        }
    }

    [Fact]
    public async Task A_replica_starts_beside_its_own_build()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        await InsertMemberAsync(database, "backend-peer", ThisBuild, "active", TimeSpan.FromMinutes(10));
        var replicaId = $"window-peer-{Guid.NewGuid():N}";
        var environment = Serving(database, replicaId, Mode.MigratesNothing, out var port);

        using var host = ChildHost.Start(environment, []);
        try
        {
            (await host.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(host.Log);
        }
        finally
        {
            output.WriteLine(host.Log);
        }
    }

    [Fact]
    public async Task A_replica_starts_beside_its_own_draining_row_of_another_build()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        var replicaId = $"window-stale-{Guid.NewGuid():N}";
        await InsertMemberAsync(database, replicaId, OtherBuild, "draining", TimeSpan.FromMinutes(10));
        var environment = Serving(database, replicaId, Mode.MigratesNothing, out var port);

        using var host = ChildHost.Start(environment, []);
        try
        {
            (await host.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(host.Log);
        }
        finally
        {
            output.WriteLine(host.Log);
        }
    }

    [Fact]
    public async Task A_migration_job_with_the_id_of_a_live_member_of_another_build_refuses_and_records_nothing()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        var replicaId = $"window-job-{Guid.NewGuid():N}";
        await InsertMemberAsync(database, replicaId, OtherBuild, "active", TimeSpan.FromMinutes(10));

        var exit = await RunAsync(database, Mode.MigrateOnly, replicaId);

        exit.Code.Should().Be(RefusalExitCode, exit.Log);
        (await ScalarAsync<long>(database, """SELECT count(*) FROM bootstrap.replica_boot_state WHERE "ReplicaId" = @id""", ("id", replicaId)))
            .Should().Be(0, "a job is no replica, and its refusal must not overwrite the live replica's boot-state row");
    }

    [Fact]
    public async Task An_expired_lease_of_another_build_is_no_member()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        await InsertMemberAsync(database, "backend-gone", OtherBuild, "active", TimeSpan.FromMinutes(-5));

        var exit = await RunAsync(database, Mode.MigrateOnly, $"window-expired-{Guid.NewGuid():N}");

        exit.Code.Should().Be(0, exit.Log);
    }

    [Fact]
    public async Task With_a_roll_from_a_member_below_it_refuses_the_start()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        await InsertMemberAsync(database, "backend-old", "0.9.0", "active", TimeSpan.FromMinutes(10));

        var exit = await RunAsync(database, Mode.MigratesNothing, $"window-below-{Guid.NewGuid():N}", RollFrom);

        exit.Code.Should().Be(RefusalExitCode, exit.Log);
        exit.Log.Should().Contain("backend-old").And.Contain("0.9.0").And.Contain(RollFrom);
        (await ScalarAsync<string?>(database, "SELECT version_floor FROM reeve_cluster.cluster")).Should().BeNull("a refused replica raises nothing");
    }

    [Fact]
    public async Task With_a_roll_from_a_member_at_or_above_it_admits_the_start_and_the_floor_is_the_roll_from()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        await InsertMemberAsync(database, "backend-peer", "1.0.0+rc.1", "active", TimeSpan.FromMinutes(10));
        var replicaId = $"window-above-{Guid.NewGuid():N}";
        var environment = Serving(database, replicaId, Mode.MigratesNothing, out var port);

        using var host = ChildHost.Start(environment, ["--roll-from-for-testing", RollFrom]);
        try
        {
            (await host.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(host.Log);
            (await ScalarAsync<string>(database, "SELECT version_floor FROM reeve_cluster.cluster")).Should().Be(RollFrom);
        }
        finally
        {
            output.WriteLine(host.Log);
        }
    }

    [Fact]
    public async Task With_a_roll_from_an_own_stale_row_below_it_refuses_until_its_lease_has_expired()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        var replicaId = $"window-own-{Guid.NewGuid():N}";
        await InsertMemberAsync(database, replicaId, "0.9.0", "active", TimeSpan.FromMinutes(10));

        var refused = await RunAsync(database, Mode.MigratesNothing, replicaId, RollFrom);
        refused.Code.Should().Be(RefusalExitCode, refused.Log);

        await ExecuteAsync(database, "DELETE FROM reeve_cluster.member WHERE replica_id = @id", ("id", replicaId));
        var environment = Serving(database, replicaId, Mode.MigratesNothing, out var port);
        using var host = ChildHost.Start(environment, ["--roll-from-for-testing", RollFrom]);
        try
        {
            (await host.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(host.Log);
            (await ScalarAsync<string>(database, "SELECT version_floor FROM reeve_cluster.cluster")).Should().Be(RollFrom);
        }
        finally
        {
            output.WriteLine(host.Log);
        }
    }

    [Fact]
    public async Task A_full_stop_below_the_roll_from_admits_both_replicas_on_their_own_expired_rows_and_raises_the_floor()
    {
        var database = await NewDatabaseAsync();
        await MigrateAsync(database);
        var replicas = new[] { $"window-stop-0-{Guid.NewGuid():N}", $"window-stop-1-{Guid.NewGuid():N}" };
        await InsertMemberAsync(database, replicas[0], BelowRollFrom, "active", TimeSpan.FromSeconds(-1));
        await InsertMemberAsync(database, replicas[1], BelowRollFrom, "draining", TimeSpan.FromSeconds(-1));

        var ports = new int[replicas.Length];
        var hosts = replicas.Select((replicaId, index) => ChildHost.Start(Serving(database, replicaId, Mode.MigratesAtStartup, out ports[index]), ["--roll-from-for-testing", RollFrom])).ToArray();
        try
        {
            var ready = await Task.WhenAll(hosts.Select((host, index) => host.WaitUntilReadyAsync(ports[index], ProcessTimeout)));
            ready.Should().AllBeEquivalentTo(true, string.Join("\n", hosts.Select(host => host.Log)));
            (await ScalarAsync<string>(database, "SELECT version_floor FROM reeve_cluster.cluster")).Should().Be(RollFrom);
            foreach (var replicaId in replicas)
            {
                (await ScalarAsync<string>(database, "SELECT version FROM reeve_cluster.member WHERE replica_id = @id AND state = 'active'", ("id", replicaId)))
                    .Should().Be(ThisBuild);
            }
        }
        finally
        {
            foreach (var host in hosts)
            {
                output.WriteLine(host.Log);
                host.Dispose();
            }
        }
    }

    private sealed record Run(int Code, string Log);

    private async Task<Run> RunAsync(IClusterTestServices database, Mode mode, string replicaId, string? rollFrom = null)
    {
        var arguments = new List<string>();
        Dictionary<string, string> environment;
        if (mode == Mode.MigrateOnly)
        {
            environment = ChildHostEnvironment.MigrationJob(database, replicaId);
            arguments.Add("--migrate-only");
        }
        else
        {
            environment = Serving(database, replicaId, mode, out _);
            if (mode == Mode.CompilationSweep)
            {
                arguments.Add("--compilation-sweep");
            }
        }

        if (rollFrom is not null)
        {
            arguments.AddRange(["--roll-from-for-testing", rollFrom]);
        }

        using var host = ChildHost.Start(environment, [.. arguments]);
        try
        {
            return new Run(await host.WaitForExitAsync(ProcessTimeout), host.Log);
        }
        finally
        {
            output.WriteLine(host.Log);
        }
    }

    private static Dictionary<string, string> Serving(
        IClusterTestServices database, string replicaId, Mode mode, out int port)
    {
        var environment = ChildHostEnvironment.Serving(database, replicaId, "00:00:30", maxStartupSeconds: 240, out port);
        environment["Database__Startup__RunMigrationsOnStartup"] = mode == Mode.MigratesAtStartup ? "true" : "false";
        return environment;
    }

    private async Task MigrateAsync(IClusterTestServices database)
    {
        using var job = ChildHost.Start(ChildHostEnvironment.MigrationJob(database, "reeve-migrate"), ["--migrate-only"]);
        try
        {
            (await job.WaitForExitAsync(ProcessTimeout)).Should().Be(0, job.Log);
        }
        finally
        {
            output.WriteLine(job.Log);
        }

        await ExecuteAsync(database, "UPDATE reeve_cluster.cluster SET version_floor = NULL");
    }

    private async Task<TestDatabase> NewDatabaseAsync()
    {
        var name = $"window_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(fixture.PostgresConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await create.ExecuteNonQueryAsync();
            await OrleansTestDatabase.RecreateAsync(connection, name);
            createdDatabases.Add(name);
        }

        return new TestDatabase(fixture, name);
    }

    private static Task InsertMemberAsync(IClusterTestServices database, string replicaId, string version, string state, TimeSpan lease) =>
        ExecuteAsync(
            database,
            """
            INSERT INTO reeve_cluster.member (replica_id, epoch, state, lease_expires_at, version, protocol, process_id)
            VALUES (@id, 1, @state, clock_timestamp() + @lease, @version, 1, gen_random_uuid())
            """,
            ("id", replicaId), ("state", state), ("version", version), ("lease", lease));

    private static async Task<NpgsqlConnection> OpenAsync(IClusterTestServices database)
    {
        var connection = new NpgsqlConnection(database.PostgresConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(IClusterTestServices database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(IClusterTestServices database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenAsync(database);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    private sealed class TestDatabase(MultiReplicaTotpTestFixture fixture, string name) : IClusterTestServices
    {
        public string PostgresConnectionString => new NpgsqlConnectionStringBuilder(fixture.PostgresConnectionString)
        {
            Database = name,
        }.ConnectionString;

        public string RedisConnectionString => fixture.RedisConnectionString;
    }
}
