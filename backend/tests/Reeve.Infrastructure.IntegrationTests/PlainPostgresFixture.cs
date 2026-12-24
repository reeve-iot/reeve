using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using Npgsql;

namespace Reeve.Infrastructure.IntegrationTests;

public sealed class PlainPostgresFixture : IAsyncLifetime
{
    private const string User = "plain";
    private const string Password = "plain";
    private const string Image = "postgres:19-alpine";

    private readonly string containerName = $"reeve-plain-pg-{Guid.NewGuid():N}";
    private readonly ConcurrentQueue<string> databaseNames = new();
    private NpgsqlConnectionStringBuilder? databaseTemplate;
    private bool ownsContainer;
    private int port;

    private static string? ServiceHost => Environment.GetEnvironmentVariable("CI_PLAIN_POSTGRES_HOST");

    public string AdminConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        if (ServiceHost is { Length: > 0 } serviceHost)
        {
            var user = Environment.GetEnvironmentVariable("POSTGRES_USER") ?? "postgres";
            var password = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD") ?? "postgres";
            Configure(serviceHost, 5432, user, password);
        }
        else
        {
            port = GetFreeTcpPort();
            ownsContainer = true;

            await RunAsync("docker",
                "run", "-d", "--rm",
                "--name", containerName,
                "-e", $"POSTGRES_USER={User}",
                "-e", $"POSTGRES_PASSWORD={Password}",
                "-p", $"{port}:5432",
                Image);

            Configure("127.0.0.1", port, User, Password);
        }

        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await using var probe = new NpgsqlConnection(AdminConnectionString);
                await probe.OpenAsync();
                break;
            }
            catch
            {
                await Task.Delay(500);
            }
        }
    }

    private void Configure(string host, int hostPort, string user, string password)
    {
        var admin = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = hostPort,
            Database = "postgres",
            Username = user,
            Password = password,
            Pooling = false,
        };
        AdminConnectionString = admin.ConnectionString;
        databaseTemplate = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { IncludeErrorDetail = true };
    }

    public async Task<string> CreateDatabaseAsync()
    {
        var name = $"plain_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\";", connection);
        await create.ExecuteNonQueryAsync();
        databaseNames.Enqueue(name);
        return new NpgsqlConnectionStringBuilder(databaseTemplate!.ConnectionString) { Database = name }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        if (ownsContainer)
        {
            await RunAsync("docker", "rm", "-f", "-v", containerName);
            return;
        }

        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        var failed = new List<string>();
        var failures = new List<Exception>();
        while (databaseNames.TryDequeue(out var name))
        {
            try
            {
                await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);", connection);
                await drop.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                failed.Add(name);
                failures.Add(exception);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException($"The databases {string.Join(", ", failed)} could not be dropped.", failures);
        }
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var free = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return free;
    }

    private static async Task RunAsync(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(info)!;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException(
                $"These tests need a plain PostgreSQL and could not start '{file}'. Install docker, or set "
                + "CI_PLAIN_POSTGRES_HOST to a PostgreSQL that has no TimescaleDB in its image.", e);
        }

        using (process)
        {
            await process.WaitForExitAsync();
        }
    }
}
