using System.Net.Sockets;
using System.Text;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class RedisMonitor : IAsyncDisposable
{
    private readonly TcpClient client;
    private readonly StringBuilder captured = new();
    private readonly Task reading;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private RedisMonitor(TcpClient client)
    {
        this.client = client;
        reading = ReadAsync();
    }

    public static async Task<RedisMonitor> StartAsync(string endpoint)
    {
        var separator = endpoint.LastIndexOf(':');
        var client = new TcpClient();
        await client.ConnectAsync(endpoint[..separator], int.Parse(endpoint[(separator + 1)..]));
        await client.GetStream().WriteAsync("MONITOR\r\n"u8.ToArray());
        var monitor = new RedisMonitor(client);
        await monitor.acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return monitor;
    }

    public async Task<string> StopAsync()
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        await stop.CancelAsync();
        await reading.ContinueWith(_ => { }, TaskScheduler.Default);
        return Snapshot();
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        client.Dispose();
        stop.Dispose();
    }

    private string Snapshot()
    {
        lock (captured)
            return captured.ToString();
    }

    private async Task ReadAsync()
    {
        var buffer = new byte[16 * 1024];
        var stream = client.GetStream();
        while (!stop.IsCancellationRequested)
        {
            var read = await stream.ReadAsync(buffer, stop.Token);
            if (read == 0)
                return;
            lock (captured)
            {
                captured.Append(Encoding.UTF8.GetString(buffer, 0, read));
                if (captured.ToString().Contains("+OK"))
                    acknowledged.TrySetResult();
            }
        }
    }
}
