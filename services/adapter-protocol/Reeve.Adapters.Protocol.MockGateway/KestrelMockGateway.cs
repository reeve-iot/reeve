using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Adapters.Protocol.MockGateway;

/// <summary>A real-socket mock gateway (self-hosted Kestrel at <c>/ws/workloads/{instanceId}</c>): bind a
/// client to <see cref="GatewayUrl"/> and assert against <see cref="Recorder"/>.</summary>
public sealed class KestrelMockGateway : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly MockGatewayOptions options;
    private readonly Func<DateTimeOffset> clock;
    private readonly object gate = new();

    private int nextOrdinal;
    private WebSocketServerChannel? currentChannel;
    private MockGatewaySession? currentSession;

    private KestrelMockGateway(WebApplication app, MockGatewayOptions options, Func<DateTimeOffset> clock)
    {
        this.app = app;
        this.options = options;
        this.clock = clock;
        Recorder = new GatewayFrameRecorder();
    }

    /// <summary>The shared record of everything received + the HELLOs accepted.</summary>
    public GatewayFrameRecorder Recorder { get; }

    /// <summary>The base <c>ws://</c> address Kestrel bound to (append the route to reach the gateway).</summary>
    public Uri BaseAddress { get; private set; } = null!;

    /// <summary>The full gateway WS URL for the fixture's <see cref="MockGatewayOptions.ExpectedInstanceId"/> (or a random instance).</summary>
    public Uri GatewayUrl { get; private set; } = null!;

    internal WebSocketServerChannel? CurrentChannel
    {
        get { lock (gate) return currentChannel; }
    }

    /// <summary>The live server session (most recent connection), or <c>null</c> before the first connect.</summary>
    public MockGatewaySession? CurrentSession
    {
        get { lock (gate) return currentSession; }
    }

    /// <summary>How many connections the client has opened so far.</summary>
    public int ConnectionCount => Recorder.ConnectionCount;

    /// <summary>Sends a heartbeat from the current session (to test the client's heartbeat handling).</summary>
    public Task SendHeartbeatAsync(CancellationToken cancellationToken = default) =>
        RequireSession().SendHeartbeatAsync(cancellationToken);

    /// <summary>Sends a COMMAND from the current session; returns the sent messageId.</summary>
    public Task<string> SendCommandAsync(Reeve.Adapters.Protocol.AdapterCommand command, CancellationToken cancellationToken = default) =>
        RequireSession().SendCommandAsync(command, cancellationToken);

    /// <summary>Sends a <c>reauth</c> frame from the current session.</summary>
    public Task SendReauthAsync(string? reason = null, CancellationToken cancellationToken = default) =>
        RequireSession().SendReauthAsync(reason, cancellationToken);

    private MockGatewaySession RequireSession() =>
        CurrentSession ?? throw new InvalidOperationException("No live mock-gateway session; the client has not connected yet.");

    /// <summary>Starts a Kestrel mock gateway on an ephemeral loopback port. Await the returned instance, then read <see cref="GatewayUrl"/>.</summary>
    public static async Task<KestrelMockGateway> StartAsync(MockGatewayOptions? options = null, Func<DateTimeOffset>? clock = null)
    {
        var opts = options ?? new MockGatewayOptions();
        var effectiveClock = clock ?? (() => DateTimeOffset.UtcNow);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var appInstance = builder.Build();
        appInstance.UseWebSockets();

        var gateway = new KestrelMockGateway(appInstance, opts, effectiveClock);
        appInstance.Map("/ws/workloads/{instanceId}", gateway.HandleAsync);

        await appInstance.StartAsync().ConfigureAwait(false);

        var address = appInstance.Urls.First().Replace("http://", "ws://");
        gateway.BaseAddress = new Uri(address);
        var instance = opts.ExpectedInstanceId ?? Guid.NewGuid();
        gateway.GatewayUrl = new Uri($"{address}/ws/workloads/{instance}");
        return gateway;
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (options.ExpectedBearerToken is { } expected)
        {
            var header = context.Request.Headers.Authorization.ToString();
            if (header != $"Bearer {expected}")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var channel = new WebSocketServerChannel(socket);
        var ordinal = Interlocked.Increment(ref nextOrdinal) - 1;
        var session = new MockGatewaySession(channel, options, Recorder, ordinal, clock);
        lock (gate)
        {
            currentChannel = channel;
            currentSession = session;
        }

        await session.RunAsync(context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Force-closes the current live socket to exercise the client's reconnect + snapshot path.</summary>
    public async Task ForceDisconnectAsync()
    {
        WebSocketServerChannel? channel;
        lock (gate)
        {
            channel = currentChannel;
        }

        if (channel is not null)
        {
            await channel.ForceCloseAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync().ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
    }
}
