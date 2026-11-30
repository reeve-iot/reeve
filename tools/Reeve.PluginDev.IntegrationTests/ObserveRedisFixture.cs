using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Reeve.PluginDev.IntegrationTests;

public sealed class ObserveRedisFixture : IAsyncLifetime
{
    private const string Image = "redis:8.12.0-alpine";

    private readonly string container = $"reeve-plugindev-redis-{Guid.NewGuid():N}";
    private bool started;

    public string Endpoint { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        var provided = Environment.GetEnvironmentVariable("REEVE_TEST_REDIS");
        if (!string.IsNullOrWhiteSpace(provided))
        {
            Endpoint = provided;
            return;
        }

        var port = FreePort();
        Endpoint = $"127.0.0.1:{port}";
        var run = await RunAsync("docker", "run", "-d", "--rm", "--name", container, "-p", $"{port}:6379", Image,
            "redis-server", "--bind", "0.0.0.0", "--protected-mode", "no");
        if (run.ExitCode != 0) throw new InvalidOperationException($"Could not start a Redis container: {run.StdErr}");
        started = true;
        await WaitForPortAsync(port);
    }

    public async ValueTask DisposeAsync()
    {
        if (started) await RunAsync("docker", "rm", "-f", "-v", container);
    }

    private static async Task WaitForPortAsync(int port)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(250);
            }
        }

        throw new TimeoutException($"The Redis container never accepted a connection on port {port}.");
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<(int ExitCode, string StdErr)> RunAsync(string file, params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stderr);
    }
}

[CollectionDefinition("ObserveRedis")]
public sealed class ObserveRedisCollection : ICollectionFixture<ObserveRedisFixture>
{
}
