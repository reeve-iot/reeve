using System.Net.Sockets;
using System.Text;
using Reeve.Infrastructure.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal sealed class FakeSocks5Authority : ISocks5Authority
{
    public const string Username = "instance";
    public const string Password = "secret";

    public FakeSocks5Session Session { get; } = new();

    public Task<ISocks5Session?> AuthenticateAsync(byte[] username, byte[] password, CancellationToken cancellationToken) =>
        Task.FromResult<ISocks5Session?>(
            username.SequenceEqual(Encoding.UTF8.GetBytes(Username)) && password.SequenceEqual(Encoding.UTF8.GetBytes(Password))
                ? Session
                : null);
}

internal sealed class FakeSocks5Session : ISocks5Session
{
    private readonly CancellationTokenSource closed = new();
    private readonly object gate = new();
    private readonly List<string> hosts = [];
    private int enters;
    private int exits;
    private int connected;
    private int ended;

    public string Name => "fake-instance";

    public Socks5Entry Entry { get; set; } = Socks5Entry.Entered;

    public bool Admits { get; set; } = true;

    public Func<string, int, CancellationToken, Task<Socks5Dial>> Dial { get; set; } = (_, _, _) =>
        Task.FromResult(Socks5Dial.Failed(Socks5Reply.HostUnreachable));

    public Action? OnAdmit { get; set; }

    public CancellationToken Closed => closed.Token;

    public int Enters => Volatile.Read(ref enters);

    public int Exits => Volatile.Read(ref exits);

    public int ConnectedCalls => Volatile.Read(ref connected);

    public int EndedCalls => Volatile.Read(ref ended);

    public TaskCompletionSource<(long Sent, long Received)> EndedWith { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<string> Hosts
    {
        get
        {
            lock (gate)
            {
                return [.. hosts];
            }
        }
    }

    public Socks5Entry TryEnter()
    {
        if (Entry == Socks5Entry.Entered)
        {
            Interlocked.Increment(ref enters);
        }

        return Entry;
    }

    public void Exit() => Interlocked.Increment(ref exits);

    public bool Admit(string host, int port)
    {
        lock (gate)
        {
            hosts.Add(host);
        }

        OnAdmit?.Invoke();
        return Admits;
    }

    public Task<Socks5Dial> DialAsync(string host, int port, CancellationToken cancellationToken) =>
        Dial(host, port, cancellationToken);

    public TaskCompletionSource ConnectedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Connected(string host, int port)
    {
        Interlocked.Increment(ref connected);
        ConnectedSignal.TrySetResult();
    }

    public void Ended(string host, int port, TimeSpan duration, long bytesSent, long bytesReceived)
    {
        Interlocked.Increment(ref ended);
        EndedWith.TrySetResult((bytesSent, bytesReceived));
    }

    public Task CloseAsync() => closed.CancelAsync();

    public static async Task<Socks5Dial> ConnectTo(System.Net.IPEndPoint endPoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endPoint, cancellationToken);
            return Socks5Dial.Connected(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
