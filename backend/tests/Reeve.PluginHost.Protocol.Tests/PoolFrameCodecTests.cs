using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Frames;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolFrameCodecTests
{
    [Fact]
    public async Task A_frame_written_is_read_back_with_its_kind_and_payload()
    {
        var stream = new MemoryStream();
        await PoolFrameCodec.WriteAsync(stream, new PoolFrame(PoolFrameKind.Request, new byte[] { 1, 2, 3 }), CancellationToken.None);
        stream.Position = 0;

        var frame = await PoolFrameCodec.ReadAsync(stream, CancellationToken.None);

        frame.Should().NotBeNull();
        frame!.Value.Kind.Should().Be(PoolFrameKind.Request);
        frame.Value.Payload.ToArray().Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Two_frames_in_one_stream_are_read_in_order()
    {
        var stream = new MemoryStream();
        await PoolFrameCodec.WriteAsync(stream, new PoolFrame(PoolFrameKind.Hello, new byte[] { 9 }), CancellationToken.None);
        await PoolFrameCodec.WriteAsync(stream, new PoolFrame(PoolFrameKind.Heartbeat, ReadOnlyMemory<byte>.Empty), CancellationToken.None);
        stream.Position = 0;

        var first = await PoolFrameCodec.ReadAsync(stream, CancellationToken.None);
        var second = await PoolFrameCodec.ReadAsync(stream, CancellationToken.None);

        first!.Value.Kind.Should().Be(PoolFrameKind.Hello);
        first.Value.Payload.ToArray().Should().Equal(9);
        second!.Value.Kind.Should().Be(PoolFrameKind.Heartbeat);
        second.Value.Payload.Length.Should().Be(0);
    }

    [Fact]
    public async Task Read_returns_null_at_a_clean_end_of_stream()
    {
        var frame = await PoolFrameCodec.ReadAsync(new MemoryStream(), CancellationToken.None);

        frame.Should().BeNull();
    }

    [Fact]
    public async Task Read_refuses_a_length_above_the_cap_before_reading_the_payload()
    {
        var stream = new MemoryStream(new byte[] { 0x00, 0x10, 0x00, 0x01 });

        var act = async () => await PoolFrameCodec.ReadAsync(stream, CancellationToken.None);

        (await act.Should().ThrowAsync<PoolProtocolException>()).Which.Code.Should().Be("frame_too_large");
    }

    [Fact]
    public async Task Read_refuses_a_zero_length()
    {
        var stream = new MemoryStream(new byte[] { 0, 0, 0, 0 });

        var act = async () => await PoolFrameCodec.ReadAsync(stream, CancellationToken.None);

        (await act.Should().ThrowAsync<PoolProtocolException>()).Which.Code.Should().Be("frame_empty");
    }

    [Fact]
    public async Task Read_refuses_an_unknown_kind()
    {
        var stream = new MemoryStream(new byte[] { 0, 0, 0, 1, 0x63 });

        var act = async () => await PoolFrameCodec.ReadAsync(stream, CancellationToken.None);

        (await act.Should().ThrowAsync<PoolProtocolException>()).Which.Code.Should().Be("frame_kind_unknown");
    }

    [Fact]
    public async Task Read_refuses_a_stream_that_ends_inside_a_frame()
    {
        var stream = new MemoryStream(new byte[] { 0, 0, 0, 5, (byte)PoolFrameKind.Request, 7 });

        var act = async () => await PoolFrameCodec.ReadAsync(stream, CancellationToken.None);

        (await act.Should().ThrowAsync<PoolProtocolException>()).Which.Code.Should().Be("frame_truncated");
    }

    [Fact]
    public async Task Write_refuses_a_payload_that_does_not_fit()
    {
        var frame = new PoolFrame(PoolFrameKind.Request, new byte[PoolFrameCodec.MaxFrameBytes]);

        var act = async () => await PoolFrameCodec.WriteAsync(new MemoryStream(), frame, CancellationToken.None);

        (await act.Should().ThrowAsync<PoolProtocolException>()).Which.Code.Should().Be("frame_too_large");
    }
}
