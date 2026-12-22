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
    Socks5WrongCredentialsLog wrongCredentials,
    CancellationToken stopToken)
{
    private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string? pendingName;

    public Task Completed => completed.Task;

    public string? PendingName => Volatile.Read(ref pendingName);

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
            TryLogConnectionFailed(exception);
        }
        finally
        {
            client.Dispose();
        }
    }

    public void MarkCompleted() => completed.TrySetResult();

    private void TryRecordWrongCredentials()
    {
        try
        {
            wrongCredentials.Record();
        }
        catch (Exception)
        {
            return;
        }
    }

    private void TryLogConnectionFailed(Exception exception)
    {
        try
        {
            LogConnectionFailed(logger, exception);
        }
        catch (Exception)
        {
            return;
        }
    }

    private async Task WriteReplyAsync(Stream stream, Socks5Reply reply)
    {
        using var deadline = new CancellationTokenSource(handshakeTimeout, timeProvider);
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stopToken);
        await Socks5Wire.WriteReplyAsync(stream, reply, writing.Token);
    }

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
                Volatile.Write(ref pendingName, null);
                releasePending();
            }
        }

        void ReleaseEntry()
        {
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
            Socks5Keepalive.Apply(client);
            var stream = new NetworkStream(client, ownsSocket: false);
            Socks5Request request;
            using (var deadline = new CancellationTokenSource(handshakeTimeout, timeProvider))
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stopToken))
            {
                var token = handshake.Token;
                if (!await Socks5Wire.ReadGreetingAsync(stream, token))
                {
                    await Socks5Wire.WriteMethodAsync(stream, passwordAuthentication: false, token);
                    return null;
                }

                await Socks5Wire.WriteMethodAsync(stream, passwordAuthentication: true, token);
                var credentials = await Socks5Wire.ReadCredentialsAsync(stream, token);
                try
                {
                    session = await authority.AuthenticateAsync(credentials.Username, credentials.Password, token);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(credentials.Username);
                    CryptographicOperations.ZeroMemory(credentials.Password);
                }

                if (session is null)
                {
                    TryRecordWrongCredentials();
                    await Socks5Wire.WriteAuthenticationAsync(stream, accepted: false, token);
                    return null;
                }

                Volatile.Write(ref pendingName, session.Name);
                await Socks5Wire.WriteAuthenticationAsync(stream, accepted: true, token);
                request = await Socks5Wire.ReadRequestAsync(stream, token);
            }

            if (!request.IsConnect)
            {
                await WriteReplyAsync(stream, Socks5Reply.CommandNotSupported);
                return null;
            }

            if (session.TryEnter() != Socks5Entry.Entered)
            {
                await WriteReplyAsync(stream, Socks5Reply.GeneralFailure);
                return null;
            }

            entered = true;
            ReleasePending();
            if (!session.Admit(request.Host, request.Port))
            {
                ReleaseEntry();
                await WriteReplyAsync(stream, Socks5Reply.NotAllowed);
                return null;
            }

            using var dialing = CancellationTokenSource.CreateLinkedTokenSource(stopToken, session.Closed);
            var dial = await session.DialAsync(request.Host, request.Port, dialing.Token);
            if (dial.Socket is null)
            {
                ReleaseEntry();
                await WriteReplyAsync(stream, dial.Reply);
                return null;
            }

            target = dial.Socket;
            if (dialing.IsCancellationRequested)
            {
                return null;
            }

            target.NoDelay = true;
            Socks5Keepalive.Apply(target);
            await WriteReplyAsync(stream, Socks5Reply.Succeeded);
            var startedAt = timeProvider.GetTimestamp();
            session.Connected(request.Host, request.Port);
            handedOver = true;
            return new Established(session, target, request.Host, request.Port, startedAt);
        }
        finally
        {
            if (!handedOver)
            {
                ReleaseEntry();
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

    [LoggerMessage(Level = LogLevel.Error, Message = "A SOCKS5 connection failed unexpectedly and was closed.")]
    private static partial void LogConnectionFailed(ILogger logger, Exception exception);

    private sealed record Established(ISocks5Session Session, Socket Target, string Host, int Port, long StartedAt);
}
