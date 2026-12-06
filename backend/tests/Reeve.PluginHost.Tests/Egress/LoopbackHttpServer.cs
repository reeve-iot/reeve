using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Reeve.PluginHost.Tests.Egress;

internal sealed class LoopbackHttpServer : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopped = new();
    private readonly Func<ServedRequest, Task<ServedResponse>> serve;
    private readonly object gate = new();
    private readonly List<Socket> sockets = [];
    private readonly List<Task> handlers = [];
    private readonly List<ServedRequest> requests = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
    private readonly Task acceptLoop;

    public LoopbackHttpServer(Func<ServedRequest, Task<ServedResponse>> serve)
    {
        this.serve = serve;
        listener.Start();
        EndPoint = (IPEndPoint)listener.LocalEndpoint;
        acceptLoop = AcceptAsync();
    }

    public LoopbackHttpServer(Func<ServedRequest, ServedResponse> serve)
        : this(request => Task.FromResult(serve(request)))
    {
    }

    public IPEndPoint EndPoint { get; }

    public int Port => EndPoint.Port;

    public IReadOnlyList<ServedRequest> Requests
    {
        get
        {
            lock (gate)
            {
                return requests.ToList();
            }
        }
    }

    public async Task WaitForRequestsAsync(int count)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (requests.Count >= count)
            {
                return;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
        }

        try
        {
            await signal.Task.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The loopback server waited {HangGuard.TotalSeconds:0} s for {count} requests and saw {Requests.Count}.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopped.CancelAsync();
        listener.Stop();
        Socket[] open;
        lock (gate)
        {
            open = [.. sockets];
        }

        foreach (var socket in open)
        {
            socket.Dispose();
        }

        await acceptLoop.WaitAsync(HangGuard);
        Task[] running;
        lock (gate)
        {
            running = [.. handlers];
        }

        await Task.WhenAll(running).WaitAsync(HangGuard);
        stopped.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(stopped.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            var running = HandleAsync(socket);
            lock (gate)
            {
                sockets.Add(socket);
                handlers.Add(running);
            }
        }
    }

    private async Task HandleAsync(Socket socket)
    {
        try
        {
            using (socket)
            using (var stream = new NetworkStream(socket, ownsSocket: false))
            using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
            {
                while (true)
                {
                    var requestLine = await reader.ReadLineAsync(stopped.Token);
                    if (requestLine is null)
                    {
                        return;
                    }

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(stopped.Token)))
                    {
                        var colon = line.IndexOf(':');
                        headers[line[..colon]] = line[(colon + 1)..].Trim();
                    }

                    var parts = requestLine.Split(' ');
                    var request = new ServedRequest(parts[0], parts[1], headers);
                    lock (gate)
                    {
                        requests.Add(request);
                        foreach (var wait in waiting.Where(wait => requests.Count >= wait.Count).ToList())
                        {
                            waiting.Remove(wait);
                            wait.Signal.TrySetResult();
                        }
                    }

                    var response = await serve(request);
                    var body = Encoding.ASCII.GetBytes(response.Body);
                    var head = new StringBuilder()
                        .Append("HTTP/1.1 ").Append(response.Status).Append(" Status\r\n")
                        .Append("Content-Length: ").Append(body.Length).Append("\r\n");
                    if (response.Location is not null)
                    {
                        head.Append("Location: ").Append(response.Location).Append("\r\n");
                    }

                    head.Append("\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), stopped.Token);
                    await stream.WriteAsync(body, stopped.Token);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    internal sealed record ServedRequest(string Method, string Target, IReadOnlyDictionary<string, string> Headers);

    internal sealed record ServedResponse(int Status, string Body = "", string? Location = null)
    {
        public static ServedResponse Ok(string body = "ok") => new(200, body);

        public static ServedResponse Redirect(string location) => new(302, string.Empty, location);
    }
}
