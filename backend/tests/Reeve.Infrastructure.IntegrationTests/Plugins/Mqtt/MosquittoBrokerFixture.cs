using System.Net.Sockets;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt;

public sealed class MosquittoBrokerFixture : IAsyncLifetime
{
    private const string MosquittoImage = "eclipse-mosquitto:2";
    private const int BrokerContainerPort = 1883;

    private const string MosquittoConf =
        "listener 1883 0.0.0.0\n" +
        "allow_anonymous true\n";

    private readonly IContainer _container;

    public MosquittoBrokerFixture()
    {
        Host = "127.0.0.1";
        Port = GetFreeTcpPort();

        _container = BuildContainer(Port);
    }

    public string Host { get; private set; }

    public int Port { get; }

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        Host = await ResolveReachableHostAsync();
    }

    private async Task<string> ResolveReachableHostAsync()
    {
        var candidates = new List<string> { "127.0.0.1", _container.Hostname };
        if (DefaultGateway() is { } gateway)
        {
            candidates.Add(gateway);
        }

        foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal))
        {
            if (await CanConnectAsync(candidate, Port))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            $"the broker published {Port} but none of [{string.Join(", ", candidates)}] accepted a connection");
    }

    private static async Task<bool> CanConnectAsync(string host, int port)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static string? DefaultGateway()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/net/route").Skip(1))
            {
                var columns = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                if (columns.Length < 3 || columns[1] != "00000000" || columns[2].Length != 8)
                {
                    continue;
                }

                var raw = Convert.ToUInt32(columns[2], 16);
                return new System.Net.IPAddress(raw).ToString();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
        }

        return null;
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    public async Task RestartAsync()
    {
        await _container.StopAsync();
        await _container.StartAsync();
    }

    public Task StopAsync() => _container.StopAsync();

    public Task StartAsync() => _container.StartAsync();

    private static IContainer BuildContainer(int hostPort) =>
        new ContainerBuilder(MosquittoImage)
            .WithResourceMapping(
                Encoding.UTF8.GetBytes(MosquittoConf),
                "/mosquitto/config/mosquitto.conf")
            .WithPortBinding(hostPort, BrokerContainerPort)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged(@"mosquitto version 2\..* running"))
            .Build();

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
