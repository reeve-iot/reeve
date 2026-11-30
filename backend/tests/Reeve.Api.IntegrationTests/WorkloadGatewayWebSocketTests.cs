using System.Net;
using System.Net.WebSockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadGatewayWebSocketTests
{
    private readonly ReeveApiFactory factory;

    public WorkloadGatewayWebSocketTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task No_authorization_header_is_rejected()
    {
        var instanceId = Guid.NewGuid();

        var connect = async () => await ConnectAsync(instanceId, bearer: null);

        (await CaptureConnectFailureAsync(connect)).Should().BeTrue();
    }

    [Fact]
    public async Task Garbage_token_is_rejected()
    {
        var instanceId = Guid.NewGuid();

        var connect = async () => await ConnectAsync(instanceId, bearer: "not-a-real-token");

        (await CaptureConnectFailureAsync(connect)).Should().BeTrue();
    }

    [Fact]
    public async Task Token_in_query_string_is_ignored_and_rejected()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);

        var connect = async () => await ConnectAsync(instanceId, bearer: null, queryToken: raw);

        (await CaptureConnectFailureAsync(connect)).Should().BeTrue();
    }

    [Fact]
    public async Task Token_bound_to_A_on_route_B_is_rejected_by_binding()
    {
        var instanceA = Guid.NewGuid();
        var instanceB = Guid.NewGuid();
        var tokenForA = await MintTokenAsync(instanceA);

        var connect = async () => await ConnectAsync(instanceB, bearer: tokenForA);

        (await CaptureConnectFailureAsync(connect)).Should().BeTrue();
    }

    [Fact]
    public async Task Valid_token_but_HELLO_claims_a_different_instance_is_closed()
    {
        var instanceA = Guid.NewGuid();
        var instanceB = Guid.NewGuid();
        var tokenForA = await MintTokenAsync(instanceA);

        using var socket = await ConnectAsync(instanceA, bearer: tokenForA);
        await SendHelloAsync(socket, instanceB);

        await AssertClosedAsync(socket);
        (await IsOnlineAsync(instanceA)).Should().BeFalse();
    }

    [Fact]
    public async Task Missing_HELLO_closes_after_the_deadline()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);

        using var socket = await ConnectAsync(instanceId, bearer: raw);
        await SendRawAsync(socket, SessionProtocol.Serialize(SessionProtocol.CreateHeartbeat()));

        await AssertClosedAsync(socket);
    }

    [Fact]
    public async Task Valid_token_and_matching_HELLO_establishes_a_session()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);

        using var socket = await ConnectAsync(instanceId, bearer: raw);
        await SendHelloAsync(socket, instanceId, specHash: "spec-abc", appVersion: "1.2.3");

        var ack = await ReceiveEnvelopeAsync(socket);
        ack.Should().NotBeNull();
        ack!.Type.Should().Be(SessionFrameType.HelloAck);

        (await IsOnlineAsync(instanceId)).Should().BeTrue();
        var session = await GetSessionAsync(instanceId);
        session.Should().NotBeNull();
        session!.SpecHash.Should().Be("spec-abc");
        session.AppVersion.Should().Be("1.2.3");
    }

    [Fact]
    public async Task Revoking_the_token_force_closes_the_live_session()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);

        using var socket = await ConnectAsync(instanceId, bearer: raw);
        await SendHelloAsync(socket, instanceId);
        _ = await ReceiveEnvelopeAsync(socket);
        (await IsOnlineAsync(instanceId)).Should().BeTrue();

        using (var scope = factory.Services.CreateScope())
        {
            var tokens = scope.ServiceProvider.GetRequiredService<IWorkloadTokenService>();
            await tokens.RevokeAllForInstanceAsync(instanceId);
        }

        await AssertClosedAsync(socket);
        (await IsOnlineAsync(instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_second_session_supersedes_the_first_for_the_same_instance()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);

        using var first = await ConnectAsync(instanceId, bearer: raw);
        await SendHelloAsync(first, instanceId);
        _ = await ReceiveEnvelopeAsync(first);

        using var second = await ConnectAsync(instanceId, bearer: raw);
        await SendHelloAsync(second, instanceId);
        _ = await ReceiveEnvelopeAsync(second);

        await AssertClosedAsync(first);
        (await IsOnlineAsync(instanceId)).Should().BeTrue();
    }

    [Fact]
    public async Task Heartbeat_timeout_closes_the_session()
    {
        await using var timedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workloads:Gateway:ServerPingSeconds", "1");
        });
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenViaAsync(timedFactory, instanceId);

        using var socket = await ConnectAsync(timedFactory, instanceId, bearer: raw);
        await SendHelloAsync(socket, instanceId);
        _ = await ReceiveEnvelopeAsync(socket);

        factory.Clock.UtcNow = factory.Clock.UtcNow.AddSeconds(200);

        await AssertClosedAsync(socket, timeout: TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_fenced_instance_is_refused_registration_and_told_why()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);
        using var hold = Fence().Hold([instanceId], "reloading matter 3.9.0", TimeSpan.FromMinutes(2));

        using var socket = await ConnectAsync(instanceId, bearer: raw);
        await SendHelloAsync(socket, instanceId);

        await AssertClosedAsync(socket);
        (await IsOnlineAsync(instanceId)).Should().BeFalse("a fenced replica binds no session to a plugin it is about to unload");

        socket.CloseStatus.Should().Be(WebSocketCloseStatus.EndpointUnavailable);
        socket.CloseStatusDescription.Should().Contain("matter 3.9.0", "the adapter's operator has to be able to tell why");
    }

    [Fact]
    public async Task A_fenced_refusal_is_not_recorded_as_a_failed_handshake()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);
        using (var seedScope = factory.Services.CreateScope())
        {
            var repository = seedScope.ServiceProvider.GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>();
            await repository.AddAsync(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(
                instanceId, Guid.NewGuid(), "test.module", "test-workload", DateTimeOffset.UtcNow));
            await seedScope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.KnownWorkloadInstanceIds>().ReadAsync(default);
        }

        using var hold = Fence().Hold([instanceId], "reloading matter 3.9.0", TimeSpan.FromMinutes(2));

        using var socket = await ConnectAsync(instanceId, bearer: raw);
        await SendHelloAsync(socket, instanceId);
        await AssertClosedAsync(socket);

        using var scope = factory.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<IWorkloadSessionDiagnosticsReader>();
        var diagnostics = await reader.GetAsync(instanceId, default);

        diagnostics.Should().NotBeNull("a refusal the operator cannot see is a refusal they cannot diagnose");
        diagnostics!.LastAttemptState.Should().Be(WorkloadSessionAttemptState.ReloadDeferred);
        diagnostics.LastAttemptState.IsHandshakeFailure().Should().BeFalse();
    }

    [Fact]
    public async Task A_fence_raised_after_the_check_still_leaves_no_session_behind()
    {
        var instanceId = Guid.NewGuid();
        await using var raced = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IWorkloadRegistrationFence>(new FenceRaisedAfterTheCheck());
        }));

        var raw = await MintTokenViaAsync(raced, instanceId);
        using var socket = await ConnectAsync(raced, instanceId, bearer: raw);
        await SendHelloAsync(socket, instanceId);

        var answer = await ReceiveEnvelopeAsync(socket);

        answer.Should().BeNull("a handshake the fence catches at registration is never acknowledged");
        socket.CloseStatus.Should().Be(WebSocketCloseStatus.EndpointUnavailable);
    }

    private sealed class FenceRaisedAfterTheCheck : IWorkloadRegistrationFence
    {
        private int checks;

        public bool IsFenced(Guid instanceId, out string? reason)
        {
            reason = "reloading right under this handshake";
            return Interlocked.Increment(ref checks) > 1;
        }
    }

    [Fact]
    public async Task A_malformed_hello_inside_the_fence_is_still_answered_as_malformed()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);
        using var hold = Fence().Hold([instanceId], "reloading matter 3.9.0", TimeSpan.FromMinutes(2));

        using var socket = await ConnectAsync(instanceId, bearer: raw);
        await SendRawAsync(socket, SessionProtocol.Serialize(SessionProtocol.CreateHeartbeat()));

        await AssertClosedAsync(socket);
        socket.CloseStatusDescription.Should().NotContain("matter 3.9.0");
    }

    [Fact]
    public async Task An_instance_fenced_for_another_plugin_registers_as_it_always_did()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);
        using var hold = Fence().Hold([Guid.NewGuid()], "reloading something else", TimeSpan.FromMinutes(2));

        using var socket = await ConnectAsync(instanceId, bearer: raw);
        await SendHelloAsync(socket, instanceId);

        (await ReceiveEnvelopeAsync(socket))!.Type.Should().Be(SessionFrameType.HelloAck);
        (await IsOnlineAsync(instanceId)).Should().BeTrue();
    }

    [Fact]
    public async Task A_lifted_fence_lets_the_next_attempt_register()
    {
        var instanceId = Guid.NewGuid();
        var raw = await MintTokenAsync(instanceId);

        var hold = Fence().Hold([instanceId], "reloading matter 3.9.0", TimeSpan.FromMinutes(2));
        using (var refused = await ConnectAsync(instanceId, bearer: raw))
        {
            await SendHelloAsync(refused, instanceId);
            await AssertClosedAsync(refused);
        }

        hold.Dispose();

        using var accepted = await ConnectAsync(instanceId, bearer: raw);
        await SendHelloAsync(accepted, instanceId);

        (await ReceiveEnvelopeAsync(accepted))!.Type.Should().Be(SessionFrameType.HelloAck);
        (await IsOnlineAsync(instanceId)).Should().BeTrue();
    }

    [Fact]
    public async Task Refusals_at_the_fence_do_not_spend_the_handshake_budget()
    {
        const int permits = 3;
        await using var limited = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Workloads:Gateway:HandshakeRateLimitPermits", permits.ToString());
        });

        var instanceId = Guid.NewGuid();
        var raw = await MintTokenViaAsync(limited, instanceId);
        var fence = limited.Services.GetRequiredService<WorkloadRegistrationFence>();

        var hold = fence.Hold([instanceId], "reloading matter 3.9.0", TimeSpan.FromMinutes(2));
        for (var attempt = 0; attempt < permits; attempt++)
        {
            using var refused = await ConnectAsync(limited, instanceId, bearer: raw);
            await SendHelloAsync(refused, instanceId);
            await AssertClosedAsync(refused);
        }

        hold.Dispose();

        using var accepted = await ConnectAsync(limited, instanceId, bearer: raw);
        await SendHelloAsync(accepted, instanceId);

        (await ReceiveEnvelopeAsync(accepted))!.Type.Should().Be(SessionFrameType.HelloAck);
    }

    private WorkloadRegistrationFence Fence()
        => factory.Services.GetRequiredService<WorkloadRegistrationFence>();

    private Task<WebSocket> ConnectAsync(Guid instanceId, string? bearer, string? queryToken = null)
        => ConnectAsync(factory, instanceId, bearer, queryToken);

    private static async Task<WebSocket> ConnectAsync(WebApplicationFactory<Program> f, Guid instanceId, string? bearer, string? queryToken = null)
    {
        var wsClient = f.Server.CreateWebSocketClient();
        if (bearer is not null)
        {
            wsClient.ConfigureRequest = request => request.Headers["Authorization"] = $"Bearer {bearer}";
        }

        var baseAddress = f.Server.BaseAddress;
        var builder = new UriBuilder(baseAddress)
        {
            Scheme = baseAddress.Scheme == "https" ? "wss" : "ws",
            Path = $"/ws/workloads/{instanceId}",
        };
        if (queryToken is not null)
        {
            builder.Query = $"access_token={Uri.EscapeDataString(queryToken)}";
        }

        return await wsClient.ConnectAsync(builder.Uri, CancellationToken.None);
    }

    private Task<string> MintTokenAsync(Guid instanceId) => MintTokenViaAsync(factory, instanceId);

    private static async Task<string> MintTokenViaAsync(WebApplicationFactory<Program> f, Guid instanceId)
    {
        using var scope = f.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IWorkloadTokenService>();
        var minted = await tokens.MintAsync(instanceId);
        return minted.RawToken;
    }

    private async Task<bool> IsOnlineAsync(Guid instanceId)
    {
        var registry = factory.Services.GetRequiredService<IWorkloadSessionRegistry>();
        for (var i = 0; i < 50; i++)
        {
            if (await registry.IsOnlineAsync(instanceId))
            {
                return true;
            }

            await Task.Delay(20);
        }

        return await registry.IsOnlineAsync(instanceId);
    }

    private async Task<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId)
    {
        var registry = factory.Services.GetRequiredService<IWorkloadSessionRegistry>();
        return await registry.GetSessionAsync(instanceId);
    }

    private static async Task SendHelloAsync(WebSocket socket, Guid instanceId, string specHash = "spec-hash", string appVersion = "1.0.0")
    {
        var hello = new HelloFrame(instanceId.ToString(), appVersion, specHash, new ProtocolRange("1", "1"));
        await SendRawAsync(socket, SessionProtocol.Serialize(SessionProtocol.CreateHello(hello)));
    }

    private static async Task SendRawAsync(WebSocket socket, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
    }

    private static async Task<SessionEnvelope?> ReceiveEnvelopeAsync(WebSocket socket, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        var buffer = new byte[16 * 1024];
        try
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var parsed = SessionProtocol.Parse(message.ToArray());
            return parsed.IsSuccess ? parsed.Envelope : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task AssertClosedAsync(WebSocket socket, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        var buffer = new byte[8192];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            socket.State.Should().NotBe(WebSocketState.Open, "the gateway should have closed the socket");
            return;
        }
        catch (WebSocketException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return;
        }

        socket.State.Should().NotBe(WebSocketState.Open);
    }

    private static async Task<bool> CaptureConnectFailureAsync(Func<Task<WebSocket>> connect)
    {
        try
        {
            using var socket = await connect();
            return false;
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or HttpRequestException)
        {
            return true;
        }
    }
}
