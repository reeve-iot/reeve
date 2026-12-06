using System.Buffers;
using System.Buffers.Binary;

namespace Reeve.PluginHost.Protocol.Frames;

public static class PoolFrameCodec
{
    public const int MaxFrameBytes = 1024 * 1024;

    private const int LengthBytes = 4;

    public static async ValueTask WriteAsync(Stream output, PoolFrame frame, CancellationToken cancellationToken)
    {
        var length = frame.Payload.Length + 1;
        if (length > MaxFrameBytes)
        {
            throw new PoolProtocolException("frame_too_large", $"A frame of {length} bytes exceeds the limit of {MaxFrameBytes} bytes.");
        }

        var buffer = ArrayPool<byte>.Shared.Rent(LengthBytes + length);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer, length);
            buffer[LengthBytes] = (byte)frame.Kind;
            frame.Payload.CopyTo(buffer.AsMemory(LengthBytes + 1));
            await output.WriteAsync(buffer.AsMemory(0, LengthBytes + length), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async ValueTask<PoolFrame?> ReadAsync(Stream input, CancellationToken cancellationToken)
    {
        var header = new byte[LengthBytes];
        var read = await input.ReadAtLeastAsync(header, LengthBytes, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < LengthBytes)
        {
            throw Truncated();
        }

        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length == 0)
        {
            throw new PoolProtocolException("frame_empty", "A frame must carry at least its kind byte.");
        }

        if (length < 0 || length > MaxFrameBytes)
        {
            throw new PoolProtocolException("frame_too_large", $"A frame of {(uint)length} bytes exceeds the limit of {MaxFrameBytes} bytes.");
        }

        var body = new byte[length];
        var bodyRead = await input.ReadAtLeastAsync(body, length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (bodyRead < length)
        {
            throw Truncated();
        }

        if (!Enum.IsDefined((PoolFrameKind)body[0]))
        {
            throw new PoolProtocolException("frame_kind_unknown", $"Frame kind {body[0]} is not known.");
        }

        return new PoolFrame((PoolFrameKind)body[0], body.AsMemory(1));
    }

    private static PoolProtocolException Truncated() =>
        new("frame_truncated", "The stream ended inside a frame.");
}
