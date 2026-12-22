using System.Net.WebSockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Http;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.PluginDeployment;

namespace Reeve.Api.Workloads;

public static partial class WorkloadGatewayEndpoint
{
    public const string Route = WorkloadGatewayRoute.PathPrefix + "{instanceId}";

    private const string BearerPrefix = "Bearer ";

    private const string ShuttingDownReason = "the replica is shutting down";

    private const int HeartbeatsPerTokenCheck = 2;

    private static readonly TimeSpan TokenCheckTimeout = TimeSpan.FromSeconds(5);

    public static void MapWorkloadGateway(this WebApplication app)
    {
        app.Map(Route, HandleAsync)
            .AllowAnonymous()
            .DisableRateLimiting()
            .WithName("WorkloadGateway");
    }

    private static async Task HandleAsync(HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Reeve.Workloads.Gateway");

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("This endpoint accepts WebSocket connections only.", context.RequestAborted);
            return;
        }

        var routeValue = context.Request.RouteValues["instanceId"]?.ToString();
        if (!Guid.TryParse(routeValue, out var routeInstanceId) || routeInstanceId == Guid.Empty)
        {
            await RejectBeforeAcceptAsync(context, StatusCodes.Status404NotFound, "Malformed workload instance id.");
            return;
        }

        var rateLimiter = context.RequestServices.GetRequiredService<IWorkloadHandshakeRateLimiter>();
        var source = context.Connection.RemoteIpAddress?.ToString();
        if (!await rateLimiter.TryAcquireAsync(source, context.RequestAborted))
        {
            logger.LogWarning("Workload handshake rate limit exceeded for source {Source} (instance {InstanceId}).", source ?? "unknown", routeInstanceId);
            await RejectBeforeAcceptAsync(context, StatusCodes.Status429TooManyRequests, "Too many handshake attempts.");
            return;
        }

        var rawToken = ExtractBearerFromHeaderOnly(context);
        if (rawToken is null)
        {
            await RecordAttemptBestEffortAsync(context, routeInstanceId, WorkloadSessionAttemptState.Unauthorized401BadToken, "missing credential");
            await RejectBeforeAcceptAsync(context, StatusCodes.Status401Unauthorized, "Missing workload gateway credential.");
            return;
        }

        var tokenService = context.RequestServices.GetRequiredService<IWorkloadTokenService>();
        var tokenInfo = await tokenService.ResolveAsync(rawToken, context.RequestAborted);
        if (tokenInfo is null)
        {
            logger.LogWarning("Workload handshake rejected for instance {InstanceId}: invalid/expired/revoked token.", routeInstanceId);
            await RecordAttemptBestEffortAsync(context, routeInstanceId, WorkloadSessionAttemptState.Unauthorized401BadToken, "invalid/expired/revoked token");
            await RejectBeforeAcceptAsync(context, StatusCodes.Status401Unauthorized, "Invalid workload gateway credential.");
            return;
        }

        if (tokenInfo.InstanceId != routeInstanceId)
        {
            logger.LogWarning(
                "Workload handshake rejected: token bound to {TokenInstanceId} but route is {RouteInstanceId} (binding mismatch).",
                tokenInfo.InstanceId, routeInstanceId);
            await RecordAttemptBestEffortAsync(context, routeInstanceId, WorkloadSessionAttemptState.InstanceIdMismatch409, "token bound to a different instance");
            await RejectBeforeAcceptAsync(context, StatusCodes.Status401Unauthorized, "Token is not bound to this instance.");
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await RecordAttemptBestEffortAsync(context, routeInstanceId, WorkloadSessionAttemptState.ConnectedAwaitingHello, null, tokenVerified: true);
        await RunSessionAsync(context, socket, routeInstanceId, rawToken, tokenInfo, source, rateLimiter, logger);
    }

    private static async Task RunSessionAsync(
        HttpContext context,
        WebSocket socket,
        Guid routeInstanceId,
        string rawToken,
        WorkloadTokenInfo tokenInfo,
        string? source,
        IWorkloadHandshakeRateLimiter rateLimiter,
        ILogger logger)
    {
        var clock = context.RequestServices.GetRequiredService<ISystemClock>();
        var options = context.RequestServices.GetRequiredService<IOptions<WorkloadGatewayOptions>>().Value;
        var registry = context.RequestServices.GetRequiredService<IWorkloadSessionRegistry>();
        var sink = context.RequestServices.GetRequiredService<IWorkloadSessionSink>();
        var time = context.RequestServices.GetRequiredService<TimeProvider>();

        HelloFrame? hello;
        using (var helloScope = context.CloseSocketOnShutdown(socket, null, ShuttingDownReason))
        {
            hello = await ReadHelloAsync(socket, options.HelloTimeout, helloScope.Token);
        }

        if (context.StoppingToken().IsCancellationRequested)
        {
            await RefundHandshakePermitAsync("a session ended by shutdown");
            return;
        }

        var verdict = WorkloadHandshakeVerifier.VerifyHello(routeInstanceId, tokenInfo.InstanceId, hello);
        if (!verdict.IsAccepted || hello is null)
        {
            await RejectHelloAsync(context, socket, routeInstanceId, verdict, logger);
            return;
        }

        async Task RefundHandshakePermitAsync(string what)
        {
            try
            {
                await rateLimiter.ReleaseAsync(source, context.RequestAborted);
            }
            catch (Exception ex)
            {
                LogPermitRefundFailed(logger, ex, what);
            }
        }

        if (!await IsTokenStillActiveAsync(context, rawToken, tokenInfo))
        {
            logger.LogWarning(
                "Workload session for instance {InstanceId} refused before registration: its token was revoked or rotated while the HELLO was awaited.",
                routeInstanceId);
            await CloseRawAsync(socket, WebSocketCloseStatus.NormalClosure, "token revoked");
            await RecordDisconnectBestEffortAsync(context, routeInstanceId, WorkloadSessionDisconnectCause.ServerRevokedToken, null, tokenVerified: true);
            return;
        }

        var now = clock.UtcNow;
        await using var connection = new WorkloadGatewayConnection(
            socket,
            routeInstanceId,
            Guid.NewGuid(),
            hello,
            now,
            tokenInfo.ExpiresAtUtc,
            sink,
            time,
            logger);

        using var shutdownScope = new ShutdownCloseScope(context, ct => connection.CloseOutputGoingAwayAsync(ShuttingDownReason, ct));
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, connection.ClosingToken, shutdownScope.Token);
        Task<WorkloadSessionDisconnectCause?> receive = Task.FromResult<WorkloadSessionDisconnectCause?>(null);
        Task<WorkloadSessionDisconnectCause> heartbeat = Task.FromResult(WorkloadSessionDisconnectCause.None);
        var tokenCheck = Task.CompletedTask;
        try
        {
            try
            {
                await registry.RegisterAsync(connection, context.RequestAborted);
            }
            catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
            {
                await RefundHandshakePermitAsync("a session the backend could not register");
                throw;
            }

            if (!await IsTokenStillActiveAsync(context, rawToken, tokenInfo))
            {
                logger.LogWarning(
                    "Workload session {SessionId} for instance {InstanceId} refused: its token was revoked or rotated while the HELLO was awaited.",
                    connection.SessionId, routeInstanceId);
                await connection.CloseAsync("token revoked", WorkloadSessionDisconnectCause.ServerRevokedToken, CancellationToken.None);
                return;
            }

            LogSessionEstablished(logger, connection.SessionId, routeInstanceId, hello.SpecHash, hello.AppVersion, hello.Protocol.Version);

            await RecordAttemptBestEffortAsync(context, routeInstanceId, WorkloadSessionAttemptState.SessionLive, null, tokenVerified: true);

            await connection.SendAsync(
                SessionProtocol.CreateHelloAck(new HelloAckFrame(WorkloadProtocolPolicy.BackendRange, connection.HeartbeatSeconds, connection.SessionId.ToString())),
                context.RequestAborted);

            await RefundSuccessfulHandshakePermitAsync(rateLimiter, source, logger, context.RequestAborted);

            receive = UnflowedStart.Run(() => connection.ReceiveLoopAsync(
                () => clock.UtcNow,
                sessionCts.Token));
            heartbeat = UnflowedStart.Run(() => RunHeartbeatAsync(
                connection,
                clock,
                options,
                time,
                logger,
                sessionCts.Token));
            var scopes = context.RequestServices.GetRequiredService<IServiceScopeFactory>();
            tokenCheck = UnflowedStart.Run(() => CloseOnceRevokedAsync(
                connection,
                ct => IsTokenStillActiveAsync(scopes, rawToken, tokenInfo, ct),
                options,
                time,
                logger,
                sessionCts.Token));

            await Task.WhenAny(receive, heartbeat);
        }
        finally
        {
            await sessionCts.CancelAsync();
            await RemoveBestEffortAsync(registry, routeInstanceId, connection.SessionId, logger);
            await connection.CloseAsync("session ended", CancellationToken.None);
            var heartbeatCause = await SwallowCause(heartbeat);
            var receiveCause = await SwallowReceiveCause(receive);
            await tokenCheck;
            var disconnectCause = DisconnectCauseOf(heartbeatCause, connection, receiveCause);
            await RecordDisconnectBestEffortAsync(context, routeInstanceId, disconnectCause, null, tokenVerified: true);
            LogWorkloadSessionClosed(logger, connection.SessionId, routeInstanceId);
        }
    }

    private static async Task RejectHelloAsync(HttpContext context, WebSocket socket, Guid routeInstanceId,
        WorkloadHandshakeResult verdict, ILogger logger)
    {
        logger.LogWarning(
            "Workload HELLO rejected for instance {InstanceId}: {Rejection}.",
            routeInstanceId, verdict.Rejection);
        var attemptState = verdict.Rejection == WorkloadHandshakeRejection.InstanceBindingMismatch
            ? WorkloadSessionAttemptState.InstanceIdMismatch409
            : WorkloadSessionAttemptState.HelloRejected;
        await RecordAttemptBestEffortAsync(context, routeInstanceId, attemptState, verdict.Rejection.ToString(), tokenVerified: true);
        var status = verdict.Rejection == WorkloadHandshakeRejection.MalformedHello
            ? WebSocketCloseStatus.ProtocolError
            : WebSocketCloseStatus.PolicyViolation;
        await CloseRawAsync(socket, status, verdict.Rejection.ToString());
    }

    private static async Task RefundSuccessfulHandshakePermitAsync(IWorkloadHandshakeRateLimiter rateLimiter, string? source, ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await rateLimiter.ReleaseAsync(source, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to refund the workload handshake permit for a successful session (non-fatal).");
        }
    }

    private static WorkloadSessionDisconnectCause DisconnectCauseOf(WorkloadSessionDisconnectCause heartbeatCause,
        WorkloadGatewayConnection connection, WorkloadSessionDisconnectCause? receiveCause) =>
        heartbeatCause != WorkloadSessionDisconnectCause.None
            ? heartbeatCause
            : connection.ServerCloseCause ?? receiveCause ?? WorkloadSessionDisconnectCause.ClientClosed;

    private static async Task<bool> IsTokenStillActiveAsync(HttpContext context, string rawToken, WorkloadTokenInfo handshakeToken)
    {
        var tokenService = context.RequestServices.GetRequiredService<IWorkloadTokenService>();
        var current = await tokenService.ResolveAsync(rawToken, context.RequestAborted);
        return current is not null && current.Id == handshakeToken.Id;
    }

    private static async Task<bool> IsTokenStillActiveAsync(IServiceScopeFactory scopes, string rawToken,
        WorkloadTokenInfo handshakeToken, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<IWorkloadTokenService>();
        var current = await tokenService.ResolveStrictAsync(rawToken, cancellationToken);
        return current is not null && current.Id == handshakeToken.Id;
    }

    private static async Task RemoveBestEffortAsync(IWorkloadSessionRegistry registry, Guid instanceId, Guid sessionId, ILogger logger)
    {
        try
        {
            await registry.RemoveAsync(instanceId, sessionId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Removing workload session {SessionId} of instance {InstanceId} from the registry failed.", sessionId, instanceId);
        }
    }

    private static async Task<WorkloadSessionDisconnectCause> RunHeartbeatAsync(
        WorkloadGatewayConnection connection,
        ISystemClock clock,
        WorkloadGatewayOptions options,
        TimeProvider time,
        ILogger logger,
        CancellationToken token)
    {
        var renewalRequested = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(options.ServerPingInterval, time, token);

                var now = clock.UtcNow;

                if (connection.IsTokenExpired(now))
                {
                    await connection.CloseAsync("token expired", token);
                    return WorkloadSessionDisconnectCause.ServerRevokedToken;
                }

                if (!connection.IsDispatching
                    && HeartbeatPolicy.IsTimedOut(connection.LastActivityUtc, now, connection.HeartbeatSeconds))
                {
                    await connection.CloseAsync("heartbeat timeout", token);
                    return WorkloadSessionDisconnectCause.HeartbeatTimeout;
                }

                await connection.SendAsync(SessionProtocol.CreateHeartbeat(), token);

                if (!renewalRequested && connection.IsTokenNearExpiry(now, options.ReauthWindow))
                {
                    renewalRequested = await connection.SendAsync(
                        SessionProtocol.CreateReauth(new ReauthFrame("token near expiry")), token);
                    if (renewalRequested)
                    {
                        LogRenewalRequested(logger, connection.SessionId, connection.InstanceId);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return WorkloadSessionDisconnectCause.None;
    }

    private static async Task CloseOnceRevokedAsync(
        WorkloadGatewayConnection connection,
        Func<CancellationToken, Task<bool>> isTokenActive,
        WorkloadGatewayOptions options,
        TimeProvider time,
        ILogger logger,
        CancellationToken token)
    {
        try
        {
            do
            {
                await Task.Delay(options.ServerPingInterval * HeartbeatsPerTokenCheck, time, token);
            }
            while (await IsActiveOrUnknownAsync());
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return;
        }

        logger.LogWarning(
            "Workload session {SessionId} of instance {InstanceId} closes: its token is no longer valid.",
            connection.SessionId, connection.InstanceId);
        await connection.CloseAsync("token revoked", WorkloadSessionDisconnectCause.ServerRevokedToken, CancellationToken.None);

        async Task<bool> IsActiveOrUnknownAsync()
        {
            using var bound = new CancellationTokenSource(TokenCheckTimeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, bound.Token);
            try
            {
                return await isTokenActive(linked.Token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(ex,
                    "The token of workload session {SessionId} of instance {InstanceId} could not be checked; the session stays open.",
                    connection.SessionId, connection.InstanceId);
                return true;
            }
        }
    }

    internal static Task<WorkloadSessionDisconnectCause> RunHeartbeatForTestAsync(
        WorkloadGatewayConnection connection,
        ISystemClock clock,
        WorkloadGatewayOptions options,
        TimeProvider time,
        CancellationToken token)
        => RunHeartbeatAsync(connection, clock, options, time, NullLogger.Instance, token);

    private static async Task<HelloFrame?> ReadHelloAsync(WebSocket socket, TimeSpan deadline, CancellationToken hostToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        timeoutCts.CancelAfter(deadline);
        var token = timeoutCts.Token;
        var buffer = new byte[8192];

        try
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > 64 * 1024)
                {
                    return null;
                }
            }
            while (!result.EndOfMessage);

            var parsed = SessionProtocol.Parse(message.ToArray());
            if (!parsed.IsSuccess || parsed.Envelope is not { Type: SessionFrameType.Hello } envelope)
            {
                return null;
            }

            var read = SessionProtocol.TryReadPayload<HelloFrame>(envelope);
            return read is { IsSuccess: true, Payload: { } hello } ? hello : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (WebSocketException)
        {
            return null;
        }
    }

    internal static string? ExtractBearerFromHeaderOnly(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        var trimmed = header.AsSpan().TrimStart();
        if (trimmed.Length <= BearerPrefix.Length ||
            !trimmed[..BearerPrefix.Length].Equals(BearerPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var value = trimmed[BearerPrefix.Length..].TrimStart().ToString();
        return value.Length > 0 ? value : null;
    }

    private static async Task RejectBeforeAcceptAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsync(message, context.RequestAborted);
    }

    private static async Task CloseRawAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                var truncated = reason.Length > 120 ? reason[..120] : reason;
                await socket.CloseAsync(status, truncated, CancellationToken.None);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private static async Task<WorkloadSessionDisconnectCause> SwallowCause(Task<WorkloadSessionDisconnectCause> task)
    {
        try
        {
            return await task;
        }
        catch
        {
            return WorkloadSessionDisconnectCause.None;
        }
    }

    private static async Task<WorkloadSessionDisconnectCause?> SwallowReceiveCause(Task<WorkloadSessionDisconnectCause?> task)
    {
        try
        {
            return await task;
        }
        catch
        {
            return null;
        }
    }

    private static async Task RecordAttemptBestEffortAsync(
        HttpContext context,
        Guid instanceId,
        WorkloadSessionAttemptState state,
        string? detail,
        bool tokenVerified = false)
    {
        var recorder = context.RequestServices.GetService<IWorkloadSessionDiagnosticsRecorder>();
        if (recorder is null)
        {
            return;
        }

        try
        {
            await recorder.RecordAttemptAsync(instanceId, state, detail, CancellationToken.None, tokenVerified);
        }
        catch
        {
        }
    }

    private static async Task RecordDisconnectBestEffortAsync(
        HttpContext context,
        Guid instanceId,
        WorkloadSessionDisconnectCause cause,
        string? detail,
        bool tokenVerified = false)
    {
        var recorder = context.RequestServices.GetService<IWorkloadSessionDiagnosticsRecorder>();
        if (recorder is null)
        {
            return;
        }

        try
        {
            await recorder.RecordDisconnectAsync(instanceId, cause, detail, CancellationToken.None, tokenVerified);
        }
        catch
        {
        }
    }

    internal static Task HandleForTestAsync(HttpContext context) => HandleAsync(context);

    internal static Task RunSessionForTestAsync(
        HttpContext context,
        WebSocket socket,
        Guid routeInstanceId,
        string rawToken,
        WorkloadTokenInfo tokenInfo,
        string? source,
        CancellationToken cancellationToken)
    {
        context.RequestAborted = cancellationToken;
        var rateLimiter = context.RequestServices.GetRequiredService<IWorkloadHandshakeRateLimiter>();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Reeve.Workloads.Gateway");
        return RunSessionAsync(context, socket, routeInstanceId, rawToken, tokenInfo, source, rateLimiter, logger);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to refund the workload handshake permit for {What} (non-fatal).")]
    private static partial void LogPermitRefundFailed(ILogger logger, Exception exception, string what);

    [LoggerMessage(Level = LogLevel.Information, Message = "Asked workload session {SessionId} of instance {InstanceId} to renew its token, which is near its expiry.")]
    private static partial void LogRenewalRequested(ILogger logger, Guid sessionId, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload session {SessionId} established for instance {InstanceId} (specHash {SpecHash}, appVersion {AppVersion}, protocol {ProtocolVersion}).")]
    private static partial void LogSessionEstablished(ILogger logger, Guid sessionId, Guid instanceId, string specHash, string appVersion, string protocolVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload session {SessionId} for instance {InstanceId} closed.")]
    private static partial void LogWorkloadSessionClosed(ILogger logger, Guid sessionId, Guid instanceId);
}
