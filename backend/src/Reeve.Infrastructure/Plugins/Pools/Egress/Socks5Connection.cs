using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed partial class Socks5Connection(
    Socket client,
    ISocks5Authority authority,
    TimeSpan handshakeTimeout,
    Action releasePending,
    TimeProvider timeProvider,
    ILogger logger,
    CancellationToken stopToken)
{
    private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Completed => completed.Task;

    public async Task RunAsync()
    {
        try
        {
            var established = await HandshakeAsync();
            if (established is not null)
            {
                await RelayAsync(established);
            }
        }
        catch (Exception exception) when (exception is Socks5ProtocolException or OperationCanceledException or IOException
            or ObjectDisposedException or SocketException)
        {
        }
        catch (Exception exception)
        {
            LogConnectionFailed(logger, exception);
        }
        finally
        {
            client.Dispose();
        }
    }

    public void MarkCompleted() => completed.TrySetResult();

    private async Task<Established?> HandshakeAsync()
    {
        ISocks5Session? session = null;
        Socket? target = null;
        var entered = false;
        var handedOver = false;
        var pendingHeld = true;

        void ReleasePending()
        {
            if (pendingHeld)
            {
                pendingHeld = false;
                releasePending();
            }
        }

        void ReleaseAll()
        {
            ReleasePending();
            target?.Dispose();
            target = null;
            if (entered)
            {
                entered = false;
                session!.Exit();
            }
        }

        try
        {
            client.NoDelay = true;
            using var deadline = new CancellationTokenSource(handshakeTimeout, timeProvider);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stopToken);
            var token = handshake.Token;
            var stream = new NetworkStream(client, ownsSocket: false);

            if (!await Socks5Wire.ReadGreetingAsync(stream, token))
            {
                ReleaseAll();
                await Socks5Wire.WriteMethodAsync(stream, passwordAuthentication: false, token);
                return null;
            }

            await Socks5Wire.WriteMethodAsync(stream, passwordAuthentication: true, token);
            var credentials = await Socks5Wire.ReadCredentialsAsync(stream, token);
            try
            {
                session = authority.Authenticate(credentials.Username, credentials.Password);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(credentials.Username);
                CryptographicOperations.ZeroMemory(credentials.Password);
            }

            if (session is null)
            {
                LogWrongCredentials(logger);
                ReleaseAll();
                await Socks5Wire.WriteAuthenticationAsync(stream, accepted: false, token);
                return null;
            }

            await Socks5Wire.WriteAuthenticationAsync(stream, accepted: true, token);
            var request = await Socks5Wire.ReadRequestAsync(stream, token);
            if (!request.IsConnect)
            {
                ReleaseAll();
                await Socks5Wire.WriteReplyAsync(stream, Socks5Reply.CommandNotSupported, token);
                return null;
            }

            if (session.TryEnter() != Socks5Entry.Entered)
            {
                ReleaseAll();
                await Socks5Wire.WriteReplyAsync(stream, Socks5Reply.GeneralFailure, token);
                return null;
            }

            entered = true;
            using var dialing = CancellationTokenSource.CreateLinkedTokenSource(token, session.Closed);
            if (!session.Admit(request.Host, request.Port))
            {
                ReleaseAll();
                await Socks5Wire.WriteReplyAsync(stream, Socks5Reply.NotAllowed, dialing.Token);
                return null;
            }

            var dial = await session.DialAsync(request.Host, request.Port, dialing.Token);
            if (dial.Socket is null)
            {
                ReleaseAll();
                await Socks5Wire.WriteReplyAsync(stream, dial.Reply, dialing.Token);
                return null;
            }

            target = dial.Socket;
            target.NoDelay = true;
            var startedAt = timeProvider.GetTimestamp();
            session.Connected(request.Host, request.Port);
            ReleasePending();
            await Socks5Wire.WriteReplyAsync(stream, Socks5Reply.Succeeded, dialing.Token);
            handedOver = true;
            return new Established(session, target, request.Host, request.Port, startedAt);
        }
        finally
        {
            if (!handedOver)
            {
                ReleaseAll();
            }

            ReleasePending();
        }
    }

    private async Task RelayAsync(Established established)
    {
        var session = established.Session;
        try
        {
            using var relaying = CancellationTokenSource.CreateLinkedTokenSource(stopToken, session.Closed);
            var relay = new Socks5Relay(client, established.Target);
            try
            {
                await relay.RunAsync(relaying.Token);
            }
            finally
            {
                session.Ended(
                    established.Host, established.Port, timeProvider.GetElapsedTime(established.StartedAt),
                    relay.BytesSent, relay.BytesReceived);
            }
        }
        finally
        {
            established.Target.Dispose();
            session.Exit();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A SOCKS5 client presented credentials that match no running instance.")]
    private static partial void LogWrongCredentials(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "A SOCKS5 connection failed unexpectedly and was closed.")]
    private static partial void LogConnectionFailed(ILogger logger, Exception exception);

    private sealed record Established(ISocks5Session Session, Socket Target, string Host, int Port, long StartedAt);
}
