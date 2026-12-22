using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class PoolEgressAuthority(
    PoolEgressGrants grants,
    PoolInstanceCredentials instances,
    SsrfGuard guard,
    TimeSpan connectTimeout,
    TimeProvider timeProvider,
    ILogger logger) : ISocks5Authority
{
    public async Task<ISocks5Session?> AuthenticateAsync(byte[] username, byte[] password, CancellationToken cancellationToken) =>
        (grants.Authenticate(username, password) ?? await instances.AuthenticateAsync(username, password, cancellationToken)) is { } grant
            ? new PoolEgressSession(grant, guard, connectTimeout, timeProvider, logger)
            : null;
}

internal sealed partial class PoolEgressSession(
    PoolEgressGrant grant,
    SsrfGuard guard,
    TimeSpan connectTimeout,
    TimeProvider timeProvider,
    ILogger logger) : ISocks5Session
{
    public string Name => grant.SubjectId.ToString("N");

    public CancellationToken Closed => grant.Closed;

    public Socks5Entry TryEnter()
    {
        if (grant.TryEnter())
        {
            return Socks5Entry.Entered;
        }

        if (grant.Closed.IsCancellationRequested)
        {
            return Socks5Entry.Closed;
        }

        if (grant.TryMarkLimitReported())
        {
            LogLimitReached(logger, grant.SubjectId, PoolEgressLimits.MaxConnectionsPerInstance);
        }

        return Socks5Entry.Full;
    }

    public void Exit() => grant.Exit();

    public bool Admit(string host, int port)
    {
        if (grant.Gate.Admits(host, port))
        {
            return true;
        }

        grant.Gate.HostRefused(host, port);
        return false;
    }

    internal static Task DisposeWhenLate(Task<Socket> connect) =>
        connect.ContinueWith(
            static task =>
            {
                if (task.IsCompletedSuccessfully)
                {
                    task.Result.Dispose();
                }
                else
                {
                    _ = task.Exception;
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    public async Task<Socks5Dial> DialAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (!grant.Gate.Admits(host, port))
        {
            return Socks5Dial.Failed(Socks5Reply.NotAllowed);
        }

        if (!grant.TryBeginDial())
        {
            if (grant.TryMarkDialLimitReported())
            {
                LogDialLimitReached(logger, grant.SubjectId, PoolEgressLimits.MaxDialsPerInstance);
            }

            return Socks5Dial.Failed(Socks5Reply.GeneralFailure);
        }

        try
        {
            return await DialGrantedAsync(host, port, cancellationToken);
        }
        finally
        {
            grant.EndDial();
        }
    }

    private async Task<Socks5Dial> DialGrantedAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(connectTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var connect = guard.ConnectCheckedAsync(host, port, grant.Gate.ConnectPolicy, linked.Token);
        try
        {
            return Socks5Dial.Connected(await connect.WaitAsync(linked.Token));
        }
        catch (OperationCanceledException)
        {
            _ = DisposeWhenLate(connect);
            if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return Socks5Dial.Failed(Socks5Reply.HostUnreachable);
            }

            throw;
        }
        catch (SsrfBlockedException blocked)
        {
            grant.Gate.AddressRefused(blocked);
            return Socks5Dial.Failed(
                blocked.Reason == SsrfBlockReason.DnsUnresolvable ? Socks5Reply.HostUnreachable : Socks5Reply.NotAllowed);
        }
        catch (SocketException exception)
        {
            return Socks5Dial.Failed(exception.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => Socks5Reply.ConnectionRefused,
                SocketError.NetworkUnreachable => Socks5Reply.NetworkUnreachable,
                _ => Socks5Reply.HostUnreachable,
            });
        }
    }

    public void Connected(string host, int port) => grant.Gate.Connected(host, port);

    public void Ended(string host, int port, TimeSpan duration, long bytesSent, long bytesReceived) =>
        grant.Gate.ConnectionClosed(host, port, duration, bytesSent, bytesReceived);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The binding subject {SubjectId:N} reached its limit of {Limit} open egress connections; a connection was refused.")]
    private static partial void LogLimitReached(ILogger logger, Guid subjectId, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The binding subject {SubjectId:N} reached its limit of {Limit} egress dials in progress; a request was refused.")]
    private static partial void LogDialLimitReached(ILogger logger, Guid subjectId, int limit);
}
