using System.Diagnostics;
using System.Net.Sockets;
using Npgsql;

namespace Reeve.Infrastructure.IntegrationTests;

public sealed class PostgresContainerFixture : IAsyncLifetime
{
    private const string PostgresUser = "reeve";
    private const string PostgresPassword = "reeve";
    private const string PostgresImage = "timescale/timescaledb:2.32.3-pg18";

    private static string? CiPostgresHost => Environment.GetEnvironmentVariable("CI_POSTGRES_HOST");
    private static string CiAdminUser => Environment.GetEnvironmentVariable("POSTGRES_USER") ?? "postgres";
    private static string CiAdminPassword => Environment.GetEnvironmentVariable("POSTGRES_PASSWORD") ?? "postgres";
    private static bool UseCiServices => CiPostgresHost is not null;

    private readonly string containerName = $"reeve-infra-it-{Guid.NewGuid():N}";
    private int postgresPort;

    public async ValueTask InitializeAsync()
    {
        string host;
        int port;

        if (!UseCiServices)
        {
            postgresPort = GetFreeTcpPort();
            host = "127.0.0.1";
            port = postgresPort;

            await RunDockerCommandAsync(
                "run",
                "-d",
                "--rm",
                "--shm-size",
                "1g",
                "--name",
                containerName,
                "-e",
                $"POSTGRES_USER={PostgresUser}",
                "-e",
                $"POSTGRES_PASSWORD={PostgresPassword}",
                "-p",
                $"{postgresPort}:5432",
                PostgresImage,
                "postgres",
                "-c", "fsync=off",
                "-c", "full_page_writes=off",
                "-c", "synchronous_commit=off",
                "-c", "wal_level=minimal",
                "-c", "max_wal_senders=0",
                "-c", "max_connections=500");
        }
        else
        {
            host = CiPostgresHost!;
            port = 5432;
            postgresPort = 5432;
        }

        TestDbContextFactory.PostgresHost = host;
        TestDbContextFactory.PostgresPort = port;

        var adminUser = UseCiServices ? CiAdminUser : PostgresUser;
        var adminPassword = UseCiServices ? CiAdminPassword : PostgresPassword;
        var adminConnectionString = $"Host={host};Port={port};Database=postgres;Username={adminUser};Password={adminPassword};Include Error Detail=true;Pooling=false";

        await WaitForAsync(
            async () =>
            {
                try
                {
                    await using var connection = new NpgsqlConnection(adminConnectionString);
                    await connection.OpenAsync();
                    return true;
                }
                catch
                {
                    return false;
                }
            },
            isReady => isReady,
            TimeSpan.FromSeconds(120),
            "PostgreSQL test container did not become ready.");

        await using var adminConnection = new NpgsqlConnection(adminConnectionString);
        await adminConnection.OpenAsync();

        if (UseCiServices)
        {
            await using var createUser = new NpgsqlCommand($"DO $$ BEGIN IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '{PostgresUser}') THEN CREATE USER {PostgresUser} WITH PASSWORD '{PostgresPassword}' CREATEDB SUPERUSER; ELSE ALTER USER {PostgresUser} CREATEDB SUPERUSER; END IF; END $$;", adminConnection);
            await createUser.ExecuteNonQueryAsync();
        }

        await using var createDb = new NpgsqlCommand($"CREATE DATABASE reeve;", adminConnection);
        try
        {
            await createDb.ExecuteNonQueryAsync();
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == "42P04")
        {
        }

        if (UseCiServices)
        {
            await using var grantPriv = new NpgsqlCommand($"GRANT ALL PRIVILEGES ON DATABASE reeve TO {PostgresUser};", adminConnection);
            await grantPriv.ExecuteNonQueryAsync();
        }

        await TestDbContextFactory.EnsureTemplateAsync(adminConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await Devices.Grains.SharedDeviceSilo.StopAsync();
        await TestDbContextFactory.DropCreatedDatabasesAsync();

        if (!UseCiServices)
        {
            await RunProcessAsync("docker", ["rm", "-f", "-v", containerName]);
        }
    }

    private static async Task RunDockerCommandAsync(params string[] arguments)
    {
        var result = await RunProcessAsync("docker", arguments);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Docker command failed: docker {string.Join(' ', arguments)}{Environment.NewLine}{result.StdErr}");
        }
    }

    private static async Task<ProcessResult> RunProcessAsync(string fileName, params string[] arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T>> action, Func<T, bool> predicate, TimeSpan timeout, string failureMessage)
    {
        var startedAt = DateTime.UtcNow;
        while (DateTime.UtcNow - startedAt < timeout)
        {
            var result = await action();
            if (predicate(result))
            {
                return result;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException(failureMessage);
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
}
