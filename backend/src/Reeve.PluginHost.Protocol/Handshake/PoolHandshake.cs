using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;

namespace Reeve.PluginHost.Protocol.Handshake;

public static class PoolHandshake
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<PoolHelloAck> SendHelloAsync(Stream input, Stream output, PoolHello hello, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        try
        {
            await PoolFrameCodec.WriteAsync(output, PoolProtocolJson.ToFrame(PoolFrameKind.Hello, hello, PoolProtocolJson.Default.PoolHello), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostInHandshake(exception, cancellationToken))
        {
            throw new PoolProtocolException(PoolRefusals.HandshakeClosed, "The host closed the stream before the hello was written.");
        }

        var frame = await ReadWithinTimeoutAsync(input, Timeout, timeProvider, cancellationToken).ConfigureAwait(false);
        if (frame is null)
        {
            throw new PoolProtocolException(PoolRefusals.HandshakeClosed, "The host closed the stream before it answered the hello.");
        }

        if (frame.Value.Kind != PoolFrameKind.HelloAck)
        {
            throw new PoolProtocolException(PoolRefusals.HelloAckExpected, $"The host answered the hello with a {frame.Value.Kind} frame.");
        }

        try
        {
            return PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolHelloAck);
        }
        catch (PoolProtocolException exception)
        {
            throw new PoolProtocolException(PoolRefusals.HelloAckExpected, exception.Message);
        }
    }

    public static Task<PoolHandshakeResult> AcceptAsync(Stream input, Stream output, string hostBuild, int heartbeatSeconds, Func<PoolHello, string?> admit, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        AcceptAsync(input, output, hostBuild, heartbeatSeconds, admit, Timeout, timeProvider, cancellationToken);

    public static Task<PoolHandshakeResult> AcceptAsync(Stream input, Stream output, string hostBuild, int heartbeatSeconds, Func<PoolHello, string?> admit, TimeSpan timeout, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        AcceptAsync(input, output, hostBuild, heartbeatSeconds, (hello, _) => ValueTask.FromResult(admit(hello)), timeout, timeProvider, cancellationToken);

    public static Task<PoolHandshakeResult> AcceptAsync(Stream input, Stream output, string hostBuild, int heartbeatSeconds, Func<PoolHello, CancellationToken, ValueTask<string?>> admit, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        AcceptAsync(input, output, hostBuild, heartbeatSeconds, admit, Timeout, timeProvider, cancellationToken);

    public static async Task<PoolHandshakeResult> AcceptAsync(Stream input, Stream output, string hostBuild, int heartbeatSeconds, Func<PoolHello, CancellationToken, ValueTask<string?>> admit, TimeSpan timeout, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        PoolFrame? frame;
        try
        {
            frame = await ReadWithinTimeoutAsync(input, timeout, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolProtocolException exception) when (exception.Code == PoolRefusals.HandshakeTimeout)
        {
            return new PoolHandshakeResult(false, null, PoolRefusals.HandshakeTimeout);
        }
        catch (PoolProtocolException)
        {
            return await RefuseAsync(output, hostBuild, heartbeatSeconds, PoolRefusals.HelloExpected, cancellationToken).ConfigureAwait(false);
        }

        if (frame is null)
        {
            return new PoolHandshakeResult(false, null, PoolRefusals.HandshakeClosed);
        }

        PoolHello hello;
        try
        {
            if (frame.Value.Kind != PoolFrameKind.Hello)
            {
                return await RefuseAsync(output, hostBuild, heartbeatSeconds, PoolRefusals.HelloExpected, cancellationToken).ConfigureAwait(false);
            }

            hello = PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolHello);
        }
        catch (PoolProtocolException)
        {
            return await RefuseAsync(output, hostBuild, heartbeatSeconds, PoolRefusals.HelloExpected, cancellationToken).ConfigureAwait(false);
        }

        var refusal = string.Equals(hello.Build, hostBuild, StringComparison.Ordinal)
            ? await admit(hello, cancellationToken).ConfigureAwait(false)
            : PoolRefusals.BuildMismatch;
        if (refusal is not null)
        {
            var refused = await RefuseAsync(output, hostBuild, heartbeatSeconds, refusal, cancellationToken).ConfigureAwait(false);
            return refused with { Hello = hello };
        }

        var ack = new PoolHelloAck(true, hostBuild, null, heartbeatSeconds);
        try
        {
            await PoolFrameCodec.WriteAsync(output, PoolProtocolJson.ToFrame(PoolFrameKind.HelloAck, ack, PoolProtocolJson.Default.PoolHelloAck), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostInHandshake(exception, cancellationToken))
        {
            return new PoolHandshakeResult(false, hello, PoolRefusals.HandshakeClosed);
        }

        return new PoolHandshakeResult(true, hello, null);
    }

    public static async Task<PoolHandshakeResult> RefuseAsync(Stream output, string hostBuild, int heartbeatSeconds, string refusal, CancellationToken cancellationToken)
    {
        var ack = new PoolHelloAck(false, hostBuild, refusal, heartbeatSeconds);
        try
        {
            await PoolFrameCodec.WriteAsync(output, PoolProtocolJson.ToFrame(PoolFrameKind.HelloAck, ack, PoolProtocolJson.Default.PoolHelloAck), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostInHandshake(exception, cancellationToken))
        {
        }

        return new PoolHandshakeResult(false, null, refusal);
    }

    private static async Task<PoolFrame?> ReadWithinTimeoutAsync(Stream input, TimeSpan limit, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(limit, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await PoolFrameCodec.ReadAsync(input, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PoolProtocolException(PoolRefusals.HandshakeTimeout, $"No frame arrived within {limit.TotalSeconds:0} seconds.");
        }
        catch (Exception exception) when (PoolConnectionLoss.IsLostInHandshake(exception, cancellationToken))
        {
            return null;
        }
    }
}
