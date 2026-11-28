using System.IO.Pipelines;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Tests.Http;

internal sealed class StoppingHost : IHostApplicationLifetime
{
    private readonly CancellationTokenSource stopping = new();

    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => stopping.Token;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void StopApplication() => stopping.Cancel();

    public IServiceProvider Services(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostApplicationLifetime>(this);
        services.AddSingleton<ClusterConnections>();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }
}

internal sealed class WebSocketPair : IDisposable
{
    private readonly Pipe clientToServer = new();
    private readonly Pipe serverToClient = new();

    public WebSocketPair()
    {
        Client = WebSocket.CreateFromStream(
            new DuplexStream(serverToClient.Reader.AsStream(leaveOpen: true), clientToServer.Writer.AsStream(leaveOpen: true)),
            isServer: false,
            subProtocol: null,
            keepAliveInterval: Timeout.InfiniteTimeSpan);
        Server = WebSocket.CreateFromStream(
            new DuplexStream(clientToServer.Reader.AsStream(leaveOpen: true), serverToClient.Writer.AsStream(leaveOpen: true)),
            isServer: true,
            subProtocol: null,
            keepAliveInterval: Timeout.InfiniteTimeSpan);
    }

    public WebSocket Client { get; }

    public WebSocket Server { get; }

    public async Task<(WebSocketCloseStatus? Status, string? Description)> AwaitServerCloseAsync(TimeSpan within)
    {
        using var deadline = new CancellationTokenSource(within);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var received = await Client.ReceiveAsync(buffer, deadline.Token);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                var close = (received.CloseStatus, received.CloseStatusDescription);
                await serverToClient.Writer.CompleteAsync();
                await Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", deadline.Token);
                return close;
            }
        }
    }

    public void Dispose()
    {
        Client.Dispose();
        Server.Dispose();
        clientToServer.Writer.Complete();
        clientToServer.Reader.Complete();
        serverToClient.Writer.Complete();
        serverToClient.Reader.Complete();
    }

    private sealed class DuplexStream(Stream reader, Stream writer) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            reader.ReadAsync(buffer, cancellationToken);
        public override void Flush() => writer.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => writer.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            writer.WriteAsync(buffer, cancellationToken);
    }
}

internal sealed class AcceptingWebSocketFeature(WebSocket socket) : IHttpWebSocketFeature
{
    public bool IsWebSocketRequest => true;

    public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => Task.FromResult(socket);

    public static DefaultHttpContext Context(WebSocket server, IServiceProvider services)
    {
        var http = new DefaultHttpContext { RequestServices = services };
        http.Features.Set<IHttpWebSocketFeature>(new AcceptingWebSocketFeature(server));
        http.Response.Body = new MemoryStream();
        return http;
    }
}

internal sealed class ResponseCutRecorder : HttpResponseFeature, IHttpRequestLifetimeFeature
{
    public bool Started { get; set; }

    public bool Aborted { get; private set; }

    public override bool HasStarted => Started;

    public CancellationToken RequestAborted { get; set; }

    public void Abort() => Aborted = true;

    public DefaultHttpContext Context(IServiceProvider? services = null)
    {
        var http = new DefaultHttpContext();
        if (services is not null)
        {
            http.RequestServices = services;
        }

        http.Features.Set<IHttpResponseFeature>(this);
        http.Features.Set<IHttpRequestLifetimeFeature>(this);
        return http;
    }
}

internal sealed class FirstWriteSignalStream : MemoryStream
{
    private readonly TaskCompletionSource firstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task FirstWrite => firstWrite.Task;

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await base.WriteAsync(buffer, cancellationToken);
        firstWrite.TrySetResult();
    }
}
