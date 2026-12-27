using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Reeve.Tests.Shared;

internal abstract class TcpLink : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<TcpClient, TcpClient> open = new();
    private readonly CancellationTokenSource disposed = new();
    private CancellationTokenSource silenced = new();
    private readonly string upstreamHost;
    private readonly int upstreamPort;
    private readonly Task accepting;
    private volatile bool cut;

    protected TcpLink(string upstreamHost, int upstreamPort)
    {
        this.upstreamHost = upstreamHost;
        this.upstreamPort = upstreamPort;
        listener.Start();
        accepting = AcceptAsync();
    }

    protected int LocalPort => ((IPEndPoint)listener.LocalEndpoint).Port;

    public bool IsCut => cut;

    public void Cut()
    {
        cut = true;
        foreach (var (client, upstream) in open)
        {
            Reset(client, upstream);
        }
    }

    public void Restore() => cut = false;

    public void SilenceOpenConnections() => Interlocked.Exchange(ref silenced, new CancellationTokenSource()).Cancel();

    public async ValueTask DisposeAsync()
    {
        await disposed.CancelAsync();
        listener.Stop();
        foreach (var (client, upstream) in open)
        {
            Reset(client, upstream);
        }

        await accepting;
        disposed.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!disposed.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(disposed.Token);
            }
            catch (Exception) when (disposed.IsCancellationRequested)
            {
                return;
            }

            _ = PipeAsync(client);
        }
    }

    private async Task PipeAsync(TcpClient client)
    {
        var upstream = new TcpClient();
        var silence = Volatile.Read(ref silenced).Token;
        try
        {
            if (cut)
            {
                return;
            }

            await upstream.ConnectAsync(upstreamHost, upstreamPort, disposed.Token);
            open[client] = upstream;
            if (cut)
            {
                return;
            }

            await Task.WhenAny(CopyAsync(client, upstream, silence), CopyAsync(upstream, client, silence));
            if (silence.IsCancellationRequested)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, disposed.Token);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            open.TryRemove(client, out _);
            Reset(client, upstream);
        }
    }

    private async Task CopyAsync(TcpClient from, TcpClient to, CancellationToken silence)
    {
        try
        {
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(disposed.Token, silence);
            await from.GetStream().CopyToAsync(to.GetStream(), ended.Token);
        }
        catch (Exception)
        {
        }
    }

    private static void Reset(TcpClient client, TcpClient upstream)
    {
        foreach (var socket in new[] { client, upstream })
        {
            try
            {
                socket.LingerState = new LingerOption(true, 0);
            }
            catch (Exception)
            {
            }

            socket.Dispose();
        }
    }
}

internal sealed class DatabaseLink : TcpLink
{
    public DatabaseLink(string connectionString)
        : base(HostOf(connectionString), new NpgsqlConnectionStringBuilder(connectionString).Port)
    {
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Host = IPAddress.Loopback.ToString(),
            Port = LocalPort,
        }.ConnectionString;
    }

    public string ConnectionString { get; }

    private static string HostOf(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString).Host
        ?? throw new InvalidOperationException("The database connection string names no host.");
}
