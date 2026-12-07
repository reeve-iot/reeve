using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PoolGatewayWebSocketTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ReeveApiFactory factory;

    public PoolGatewayWebSocketTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task A_request_that_is_not_a_web_socket_is_refused_with_400()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ws/pools/{NewPoolId()}");

        ((int)response.StatusCode).Should().Be(400);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("Bad_Id")]
    public async Task A_pool_id_that_does_not_match_the_pattern_or_is_default_is_refused_with_404(string poolId)
    {
        var failure = await FailureOfAsync(factory, poolId, PoolTokens.Generate().Raw);

        failure.Should().Contain("404");
    }

    [Fact]
    public async Task A_clustered_host_refuses_the_dial()
    {
        await using var clustered = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Coordination:Clustered", "true");
            builder.UseSetting("Workflow:Engine:ReplicaId", $"pool-gateway-{Guid.NewGuid():N}");
            builder.UseSetting("Managed:WorkloadProviders:Kubernetes:Namespace", "reeve-workloads");
            builder.UseSetting("Managed:WorkloadProviders:Kubernetes:ConnectionMode", "inCluster");
            builder.UseSetting("Managed:WorkloadProviders:Manual:ExternalGatewayUrl", "");
            builder.UseSetting("Managed:WorkloadOrchestrator:Provider", "kubernetes");
        });
        await clustered.Services.WaitUntilServingAsync();

        var failure = await FailureOfAsync(clustered, NewPoolId(), PoolTokens.Generate().Raw);

        failure.Should().Contain("409");
    }

    [Fact]
    public async Task A_host_that_began_to_stop_refuses_the_dial_with_503()
    {
        await using var stopping = factory.WithWebHostBuilder(_ => { });
        var poolId = NewPoolId();
        var token = await InsertPoolAsync(stopping, poolId);
        stopping.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        var failure = await FailureOfAsync(stopping, poolId, token);

        failure.Should().Contain("503");
    }

    [Fact]
    public async Task Handshakes_past_the_limit_of_the_pool_gateway_are_refused_with_429()
    {
        await using var limited = factory.WithWebHostBuilder(builder => builder.UseSetting("Workloads:Gateway:HandshakeRateLimitPermits", "2"));
        var poolId = NewPoolId();

        var first = await FailureOfAsync(limited, poolId, bearer: null);
        var second = await FailureOfAsync(limited, poolId, bearer: null);
        var third = await FailureOfAsync(limited, poolId, bearer: null);

        first.Should().Contain("401");
        second.Should().Contain("401");
        third.Should().Contain("429");
    }

    [Fact]
    public async Task A_dial_without_a_bearer_is_refused_with_401()
    {
        var failure = await FailureOfAsync(factory, NewPoolId(), bearer: null);

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task A_dial_without_a_bearer_logs_one_warning_that_names_the_pool()
    {
        var logs = new CapturedLogEvents();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(logs)));
        var poolId = NewPoolId();

        await FailureOfAsync(host, poolId, bearer: null);

        var expected = $"No pool gateway credential was presented for '{poolId}'.";
        var lines = logs.Events.Where(entry => entry.Rendered == expected).ToList();
        lines.Should().ContainSingle();
        lines[0].Level.Should().Be(LogEventLevel.Warning);
    }

    [Fact]
    public async Task A_token_that_matches_no_pool_is_refused_with_401()
    {
        var failure = await FailureOfAsync(factory, NewPoolId(), PoolTokens.Generate().Raw);

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task A_token_that_does_not_parse_is_refused_with_401()
    {
        var failure = await FailureOfAsync(factory, NewPoolId(), "not-a-pool-token");

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task The_token_of_another_pool_is_refused_with_401()
    {
        var garage = NewPoolId();
        var orchard = NewPoolId();
        await InsertPoolAsync(factory, garage);
        var orchardToken = await InsertPoolAsync(factory, orchard);

        var failure = await FailureOfAsync(factory, garage, orchardToken);

        failure.Should().Contain("401");
    }

    [Fact]
    public async Task An_accepted_dial_runs_the_handshake_and_the_pool_is_published()
    {
        var poolId = NewPoolId();
        var token = await InsertPoolAsync(factory, poolId);
        var minted = Guid.NewGuid();

        using var socket = await ConnectAsync(factory, poolId, token);
        await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        var ack = await PoolHandshake.SendHelloAsync(stream, stream, new PoolHello(PoolBuild.Current, poolId, minted, 4242), TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);

        ack.Accepted.Should().BeTrue();
        var replica = await factory.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(HangGuard);
        replica.PoolId.Should().Be(poolId);
        replica.ReplicaId.Value.Should().Be(minted);
    }

    [Fact]
    public async Task No_log_line_of_a_refused_and_an_accepted_dial_holds_the_token_or_its_hash()
    {
        var logs = new CapturedLogEvents();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(logs)));
        var garage = NewPoolId();
        var orchard = NewPoolId();
        var garageToken = await InsertPoolAsync(host, garage);
        var orchardToken = await InsertPoolAsync(host, orchard);
        var unknownToken = PoolTokens.Generate().Raw;

        await FailureOfAsync(host, garage, bearer: null);
        await FailureOfAsync(host, garage, unknownToken);
        await FailureOfAsync(host, garage, orchardToken);
        using var socket = await ConnectAsync(host, garage, garageToken);
        await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        var ack = await PoolHandshake.SendHelloAsync(stream, stream, new PoolHello(PoolBuild.Current, garage, Guid.NewGuid(), 4242), TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);

        ack.Accepted.Should().BeTrue();
        var events = logs.Events;
        foreach (var secret in new[] { garageToken, orchardToken, unknownToken })
        {
            events.Any(entry => entry.Text.Contains(secret, StringComparison.Ordinal)).Should().BeFalse("no log event holds a token");
            events.Any(entry => entry.Text.Contains(PoolTokens.Hash(secret), StringComparison.Ordinal)).Should().BeFalse("no log event holds the hash of a token");
        }

        var capturedAnything = events.Count > 0;
        var capturedUnknown = events.Any(entry => entry.Level == LogEventLevel.Warning && entry.Rendered == $"A pool gateway credential for '{garage}' is not valid.");
        var capturedAnotherPool = events.Any(entry => entry.Level == LogEventLevel.Warning && entry.Rendered.StartsWith($"The pool gateway credential presented for '{garage}' belongs to another pool", StringComparison.Ordinal));
        capturedAnything.Should().BeTrue("the sink received the host's events");
        capturedUnknown.Should().BeTrue("the refusal of an unknown credential was logged and captured");
        capturedAnotherPool.Should().BeTrue("the refusal of another pool's credential was logged and captured");
    }

    [Fact]
    public async Task A_backend_stop_ends_the_pool_s_socket_and_the_host_stops_without_waiting_for_it()
    {
        var host = factory.WithWebHostBuilder(_ => { });
        var poolId = NewPoolId();
        var token = await InsertPoolAsync(host, poolId);
        using var socket = await ConnectAsync(host, poolId, token);
        await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        var ack = await PoolHandshake.SendHelloAsync(stream, stream, new PoolHello(PoolBuild.Current, poolId, Guid.NewGuid(), 4242), TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);
        ack.Accepted.Should().BeTrue();
        var shutdownSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new PoolSession(stream, stream, new PoolSessionOptions(), TimeProvider.System, NullLogger.Instance);
        session.Handle(
            PoolTargets.Shutdown,
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            (_, _, _) =>
            {
                shutdownSeen.TrySetResult();
                return Task.FromResult(new PoolEmpty());
            });
        var run = session.RunAsync(CancellationToken.None);
        await host.Services.GetRequiredService<IPoolReplicas>().WaitForLocalAsync(poolId, CancellationToken.None).WaitAsync(HangGuard);

        var stopped = host.DisposeAsync().AsTask();
        await shutdownSeen.Task.WaitAsync(HangGuard);
        var end = await run.WaitAsync(HangGuard);
        await stopped.WaitAsync(HangGuard);

        end.Should().Be(PoolSessionEnd.PeerClosed);
    }

    private static string NewPoolId() => $"pool-{Guid.NewGuid():N}"[..20];

    private static async Task<string> InsertPoolAsync(WebApplicationFactory<Program> host, string poolId)
    {
        var token = PoolTokens.Generate();
        using var scope = host.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        database.PluginPools.Add(new PluginPool(poolId, poolId, token.Hash, DateTimeOffset.UtcNow));
        await database.SaveChangesAsync();
        return token.Raw;
    }

    private static async Task<WebSocket> ConnectAsync(WebApplicationFactory<Program> host, string poolId, string? bearer)
    {
        var client = host.Server.CreateWebSocketClient();
        if (bearer is not null)
        {
            client.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {bearer}";
        }

        var baseAddress = host.Server.BaseAddress;
        var builder = new UriBuilder(baseAddress)
        {
            Scheme = baseAddress.Scheme == "https" ? "wss" : "ws",
            Path = $"{PoolGatewayRoute.Prefix}{poolId}",
        };
        return await client.ConnectAsync(builder.Uri, CancellationToken.None);
    }

    private static async Task<string> FailureOfAsync(WebApplicationFactory<Program> host, string poolId, string? bearer)
    {
        try
        {
            using var socket = await ConnectAsync(host, poolId, bearer);
        }
        catch (InvalidOperationException exception)
        {
            return exception.Message;
        }

        return "the dial was accepted";
    }

    private sealed record CapturedEvent(LogEventLevel Level, string Rendered, string Text);

    private sealed class CapturedLogEvents : ILogEventSink
    {
        private readonly ConcurrentQueue<CapturedEvent> events = new();

        internal IReadOnlyList<CapturedEvent> Events => [.. events];

        public void Emit(LogEvent logEvent)
        {
            var rendered = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            var text = string.Join('\n', [rendered, .. logEvent.Properties.Select(property => property.Value.ToString()), logEvent.Exception?.ToString() ?? string.Empty]);
            events.Enqueue(new CapturedEvent(logEvent.Level, rendered, text));
        }
    }
}
