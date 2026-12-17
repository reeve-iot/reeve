using System.Net.WebSockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class LoopbackPoolGateway : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly Channel<LoopbackPoolConnection> connections = Channel.CreateUnbounded<LoopbackPoolConnection>();
    private readonly List<LoopbackPoolConnection> opened = [];
    private Func<LoopbackPoolConnection, Task>? serve;
    private WebApplication app = null!;
    private int disposed;

    public Uri Address { get; private set; } = null!;

    public bool HasPending => connections.Reader.TryPeek(out _);

    public static Task<LoopbackPoolGateway> StartAsync() => StartAsync(null);

    public static Task<LoopbackPoolGateway> StartServingAsync(Func<LoopbackPoolConnection, Task> serve) => StartAsync(serve);

    private static async Task<LoopbackPoolGateway> StartAsync(Func<LoopbackPoolConnection, Task>? serve)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var gateway = new LoopbackPoolGateway { serve = serve };
        gateway.app = builder.Build();
        gateway.app.UseWebSockets();
        gateway.app.Run(gateway.HandleAsync);
        await gateway.app.StartAsync();
        var http = new Uri(gateway.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        gateway.Address = new Uri($"ws://127.0.0.1:{http.Port}");
        return gateway;
    }

    public async Task<LoopbackPoolConnection> NextAsync() =>
        await connections.Reader.ReadAsync().AsTask().WaitAsync(HangGuard);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        LoopbackPoolConnection[] pending;
        lock (opened)
        {
            pending = opened.ToArray();
        }

        foreach (var connection in pending)
        {
            connection.Release();
        }

        await app.StopAsync();
        await app.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var connection = new LoopbackPoolConnection(context);
        if (serve is not null)
        {
            await serve(connection);
            return;
        }

        lock (opened)
        {
            opened.Add(connection);
        }

        connections.Writer.TryWrite(connection);
        await connection.Completion;
    }
}

public sealed class LoopbackPoolConnection
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly HttpContext context;
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal LoopbackPoolConnection(HttpContext context) => this.context = context;

    public string Path => context.Request.Path.Value ?? string.Empty;

    public string? Authorization => context.Request.Headers.Authorization.ToString() is { Length: > 0 } header ? header : null;

    public CancellationToken Aborted => context.RequestAborted;

    public Task Completion => released.Task;

    public async Task<WebSocketStream> AcceptAsync()
    {
        var socket = await context.WebSockets.AcceptWebSocketAsync().WaitAsync(HangGuard);
        return WebSocketStream.Create(socket, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
    }

    public async Task AcceptAndAbortAsync()
    {
        await context.WebSockets.AcceptWebSocketAsync().WaitAsync(HangGuard);
        Abort();
        Release();
    }

    public void Abort() => context.Abort();

    public Task RefuseAsync(int status)
    {
        context.Response.StatusCode = status;
        Release();
        return Task.CompletedTask;
    }

    public void Release() => released.TrySetResult();
}
