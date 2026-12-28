using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class KeepOpenServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopped = new();
    private readonly List<int> served = [];
    private readonly List<Task> handlers = [];
    private readonly Task accepting;

    public KeepOpenServer()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        accepting = AcceptAsync();
    }

    public int Port { get; }

    public IReadOnlyList<int> ConnectionOfEachRequest
    {
        get
        {
            lock (served)
            {
                return served.ToList();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopped.CancelAsync();
        await accepting;
        await Task.WhenAll(handlers);
        listener.Stop();
        stopped.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            for (var connection = 1; ; connection++)
            {
                var socket = await listener.AcceptSocketAsync(stopped.Token);
                handlers.Add(ServeAsync(socket, connection));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ServeAsync(Socket socket, int connection)
    {
        try
        {
            using var stream = new NetworkStream(socket, ownsSocket: true);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            while (await reader.ReadLineAsync(stopped.Token) is not null)
            {
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stopped.Token)))
                {
                }

                lock (served)
                {
                    served.Add(connection);
                }

                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), stopped.Token);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
        }
    }
}
