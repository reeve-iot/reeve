using System.Diagnostics;
using System.Net.Sockets;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests;

public sealed class RedisContainerFixture : IAsyncLifetime
{
    private const string RedisImage = "redis:8.12.2-alpine";

    private static string? CiRedisHost => LaneRedis.CiHost;
    private static bool UseCiServices => CiRedisHost is not null;

    private readonly string containerName = $"reeve-redis-it-{Guid.NewGuid():N}";
    private int redisPort;

    public string Host { get; private set; } = "127.0.0.1";
    public int Port { get; private set; }

    public string ConnectionString => $"{Host}:{Port}";

    public async ValueTask InitializeAsync()
    {
        if (!UseCiServices)
        {
            redisPort = GetFreeTcpPort();
            Host = "127.0.0.1";
            Port = redisPort;

            await RunDockerCommandAsync(
                "run",
                "-d",
                "--rm",
                "--name",
                containerName,
                "-p",
                $"{redisPort}:6379",
                RedisImage,
                "redis-server",
                "--bind",
                "0.0.0.0",
                "--protected-mode",
                "no");
        }
        else
        {
            Host = CiRedisHost!;
            Port = 6379;
        }

        await WaitForAsync(
            async () =>
            {
                try
                {
                    using var multiplexer = await ConnectionMultiplexer.ConnectAsync(ConnectionString);
                    var pong = await multiplexer.GetDatabase().PingAsync();
                    return pong > TimeSpan.Zero || pong == TimeSpan.Zero;
                }
                catch
                {
                    return false;
                }
            },
            isReady => isReady,
            TimeSpan.FromSeconds(45),
            "Redis test container did not become ready.");
    }

    public async Task<IConnectionMultiplexer> ConnectAsync()
    {
        var config = ConfigurationOptions.Parse(ConnectionString);
        config.AbortOnConnectFail = false;
        return await WarmedAsync(await ConnectionMultiplexer.ConnectAsync(config));
    }

    public async Task<IConnectionMultiplexer> ConnectAsync(int database)
    {
        var config = ConfigurationOptions.Parse(ConnectionString);
        config.AbortOnConnectFail = false;
        config.DefaultDatabase = database;
        return await WarmedAsync(await ConnectionMultiplexer.ConnectAsync(config));
    }

    private static async Task<IConnectionMultiplexer> WarmedAsync(IConnectionMultiplexer multiplexer)
    {
        await multiplexer.GetDatabase().PingAsync();
        return multiplexer;
    }

    public async ValueTask DisposeAsync()
    {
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
            CreateNoWindow = true,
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

[CollectionDefinition("RedisIntegration")]
public sealed class RedisIntegrationCollection : ICollectionFixture<RedisContainerFixture>
{
}
