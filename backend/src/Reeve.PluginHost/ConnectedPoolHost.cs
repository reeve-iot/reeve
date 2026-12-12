using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;

namespace Reeve.PluginHost;

internal sealed partial class ConnectedPoolHost
{
    private readonly PoolConnectSettings settings;
    private readonly TimeProvider timeProvider;
    private readonly PoolHostRunner runner;
    private readonly ReconnectBackoff backoff;
    private readonly ILogger logger;
    private readonly Uri route;

    public ConnectedPoolHost(PoolConnectSettings settings, TimeProvider timeProvider, ILoggerFactory loggerFactory, PoolHostRunner runner, ReconnectBackoff backoff)
    {
        this.settings = settings;
        this.timeProvider = timeProvider;
        this.runner = runner;
        this.backoff = backoff;
        logger = loggerFactory.CreateLogger<ConnectedPoolHost>();
        route = new UriBuilder(settings.Url) { Path = settings.Url.AbsolutePath.TrimEnd('/') + PoolGatewayRoute.Prefix + settings.PoolId }.Uri;
    }

    public Guid ReplicaId { get; } = Guid.NewGuid();

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var exitCode = await ConnectLoopAsync(cancellationToken).ConfigureAwait(false);
        if (exitCode == PoolHostExitCodes.Ok && cancellationToken.IsCancellationRequested)
        {
            LogStopSignal(logger, settings.PoolId);
        }

        return exitCode;
    }

    private async Task<int> ConnectLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var attempt = await AttemptAsync(cancellationToken).ConfigureAwait(false);
            if (attempt.ExitCode is { } exitCode)
            {
                return exitCode;
            }

            if (!await WaitAsync(attempt.Reason!, cancellationToken).ConfigureAwait(false))
            {
                return PoolHostExitCodes.Ok;
            }
        }

        return PoolHostExitCodes.Ok;
    }

    private async Task<Attempt> AttemptAsync(CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + settings.Token);
        string? failure = null;
        using (var deadline = new CancellationTokenSource(PoolHandshake.Timeout, timeProvider))
        using (var dial = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token))
        {
            try
            {
                await socket.ConnectAsync(route, dial.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                return new Attempt(PoolHostExitCodes.Ok, null);
            }
            catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or HttpRequestException or IOException or SocketException)
            {
                failure = deadline.IsCancellationRequested
                    ? $"the backend did not answer the connection or the upgrade within {PoolHandshake.Timeout.TotalSeconds:0} s"
                    : DescribeDialFailure(socket, exception);
            }
        }

        if (failure is not null)
        {
            socket.Dispose();
            return new Attempt(null, failure);
        }

        await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        var run = await runner.RunOnceAsync(stream, stream, settings.PoolId, ReplicaId, cancellationToken, LogBackendAccepted).ConfigureAwait(false);
        if (run.SessionAccepted)
        {
            LogShutdownIfRequested(run, cancellationToken);

            return new Attempt(run.ExitCode, null);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new Attempt(PoolHostExitCodes.Ok, null);
        }

        return new Attempt(
            null,
            run.ExitCode == PoolHostExitCodes.HandshakeRefused
                ? DescribeRefusal(run)
                : $"the handshake failed with {run.Refusal}");
    }

    private void LogBackendAccepted(string backendBuild)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var printable = PoolBuild.Printable(backendBuild);
            LogAccepted(logger, settings.PoolId, ReplicaId, printable);
        }
    }

    private void LogShutdownIfRequested(PoolHostRun run, CancellationToken cancellationToken)
    {
        if (run.ExitCode == PoolHostExitCodes.Ok && !cancellationToken.IsCancellationRequested)
        {
            if (run.ShutdownReason is { } reason)
            {
                LogShutdownRequestedWithReason(logger, settings.PoolId, reason);
            }
            else
            {
                LogShutdownRequested(logger, settings.PoolId);
            }
        }
    }

    private static string DescribeRefusal(PoolHostRun run) =>
        run.Refusal == PoolRefusals.BuildMismatch
            ? $"the backend refused the handshake with {run.Refusal}: this pool is build {PoolBuild.Current}, the backend is build {PoolBuild.Printable(run.HostBuild!)}"
            : $"the backend refused the handshake with {run.Refusal ?? "no reason"}";

    internal static string DescribeDialFailure(ClientWebSocket socket, Exception exception)
    {
        if (socket.HttpStatusCode != 0)
        {
            return $"the backend answered HTTP {(int)socket.HttpStatusCode} to the upgrade";
        }

        SocketError? socketError = null;
        HttpRequestError? requestError = null;
        var innermost = exception;
        for (var current = exception; current is not null; current = current.InnerException)
        {
            innermost = current;
            socketError ??= (current as SocketException)?.SocketErrorCode;
            if (requestError is null && current is HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } request)
            {
                requestError = request.HttpRequestError;
            }
        }

        if (socketError is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData || requestError == HttpRequestError.NameResolutionError)
        {
            return "the host name of REEVE_POOL_URL could not be resolved";
        }

        return socketError is not null
            ? $"the connection failed with {socketError}"
            : requestError is not null
                ? $"the connection failed with {requestError}"
                : $"the connection failed with {innermost.GetType().Name}";
    }

    private async Task<bool> WaitAsync(string reason, CancellationToken cancellationToken)
    {
        var delay = backoff.NextDelay();
        LogDialFailed(logger, reason, (long)delay.TotalMilliseconds);
        try
        {
            await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private sealed record Attempt(int? ExitCode, string? Reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The backend asked the pool {PoolId} to shut down. The pool ends with exit code 0.")]
    private static partial void LogShutdownRequested(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The backend asked the pool {PoolId} to shut down: {Reason}. The pool ends with exit code 0.")]
    private static partial void LogShutdownRequestedWithReason(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The backend accepted the handshake of the pool {PoolId} replica {ReplicaId}. The backend is build {BackendBuild}.")]
    private static partial void LogAccepted(ILogger logger, string poolId, Guid replicaId, string backendBuild);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool {PoolId} received a stop signal. The pool ends with exit code 0.")]
    private static partial void LogStopSignal(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool did not get a session with the backend: {Reason}. The next attempt is in {DelayMilliseconds} ms.")]
    private static partial void LogDialFailed(ILogger logger, string reason, long delayMilliseconds);
}
