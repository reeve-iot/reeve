using System.IO.Pipelines;
using System.Net.WebSockets;
using AwesomeAssertions;
using Reeve.Api.Controllers;
using Reeve.Infrastructure.Cameras;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class CameraSocketStreamResultTests
{
    [Fact]
    public async Task A_refused_renewal_sends_the_viewer_limit_close_before_stopping_the_loop()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        using var client = WebSocket.CreateFromStream(
            new DuplexStream(
                serverToClient.Reader.AsStream(leaveOpen: true),
                clientToServer.Writer.AsStream(leaveOpen: true)),
            isServer: false,
            subProtocol: null,
            keepAliveInterval: Timeout.InfiniteTimeSpan);
        using var server = WebSocket.CreateFromStream(
            new DuplexStream(
                clientToServer.Reader.AsStream(leaveOpen: true),
                serverToClient.Writer.AsStream(leaveOpen: true)),
            isServer: true,
            subProtocol: null,
            keepAliveInterval: Timeout.InfiniteTimeSpan);
        using var streaming = new CancellationTokenSource();
        using var renewalLifetime = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sendLock = new SemaphoreSlim(1, 1);
        var slot = new CameraViewerSlot(
            () => Task.FromResult(CameraSlotRenewalResult.Refused),
            () => Task.CompletedTask,
            TimeSpan.FromMilliseconds(10), TimeProvider.System);

        var renewing = CameraSocketStreamResult.RenewWhileStreamingAsync(
            slot, server, sendLock, streaming, renewalLifetime);
        var close = await client.ReceiveAsync(new ArraySegment<byte>(new byte[128]), deadline.Token);

        close.MessageType.Should().Be(WebSocketMessageType.Close);
        close.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
        close.CloseStatusDescription.Should().Be("viewer limit");
        (await renewing).Should().BeTrue();
        streaming.IsCancellationRequested.Should().BeTrue();

        await clientToServer.Writer.CompleteAsync();
        await clientToServer.Reader.CompleteAsync();
        await serverToClient.Writer.CompleteAsync();
        await serverToClient.Reader.CompleteAsync();
    }

    private sealed class DuplexStream(Stream reader, Stream writer) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            reader.ReadAsync(buffer, cancellationToken);
        public override void Flush() => writer.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => writer.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            writer.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                reader.Dispose();
                writer.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
