using System.Buffers;
using System.Net.Sockets;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class Socks5Relay(Socket client, Socket target)
{
    private const int BufferSize = 81920;

    private long bytesSent;
    private long bytesReceived;
    private int closed;

    public long BytesSent => Interlocked.Read(ref bytesSent);

    public long BytesReceived => Interlocked.Read(ref bytesReceived);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(Close);
        try
        {
            await Task.WhenAll(
                CopyAsync(client, target, towardTarget: true, cancellationToken),
                CopyAsync(target, client, towardTarget: false, cancellationToken));
        }
        finally
        {
            Close();
        }
    }

    private static void ShutdownSend(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task CopyAsync(Socket source, Socket destination, bool towardTarget, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await source.ReceiveAsync(Memory<byte>.Empty, SocketFlags.None, cancellationToken);
                var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                var read = 0;
                try
                {
                    read = await source.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, cancellationToken);
                    if (read == 0)
                    {
                        ShutdownSend(destination);
                        return;
                    }

                    var chunk = buffer.AsMemory(0, read);
                    while (chunk.Length > 0)
                    {
                        var sent = await destination.SendAsync(chunk, SocketFlags.None, cancellationToken);
                        chunk = chunk[sent..];
                    }

                    if (towardTarget)
                    {
                        Interlocked.Add(ref bytesSent, read);
                    }
                    else
                    {
                        Interlocked.Add(ref bytesReceived, read);
                    }
                }
                finally
                {
                    buffer.AsSpan(0, read).Clear();
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            Close();
        }
        catch
        {
            Close();
            throw;
        }
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref closed, 1) == 0)
        {
            client.Dispose();
            target.Dispose();
        }
    }
}
