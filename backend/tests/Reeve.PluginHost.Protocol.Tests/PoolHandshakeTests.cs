using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolHandshakeTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly Guid ReplicaId = Guid.Parse("6f0c1d3e-2b4a-4c5d-8e7f-0a1b2c3d4e5f");

    private static PoolHello HelloFor(string build) => new(build, "default", ReplicaId, 4242);

    [Fact]
    public async Task A_matching_build_is_accepted()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Accepted.Should().BeTrue();
        result.Hello!.PoolId.Should().Be("default");
        var received = await ack.WaitAsync(HangGuard);
        received.Accepted.Should().BeTrue();
        received.HostBuild.Should().Be("1.2.0");
        received.HeartbeatSeconds.Should().Be(5);
        received.Refusal.Should().BeNull();
    }

    [Fact]
    public async Task A_different_build_is_refused_and_named()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.3.0", 5, _ => null, time, CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.Refusal.Should().Be("build_mismatch");
        var received = await ack.WaitAsync(HangGuard);
        received.Accepted.Should().BeFalse();
        received.Refusal.Should().Be("build_mismatch");
        received.HostBuild.Should().Be("1.3.0");
    }

    [Fact]
    public async Task Two_ends_of_one_build_shake_hands()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor(PoolBuild.Current), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, PoolBuild.Current, 5, _ => null, time, CancellationToken.None);

        result.Accepted.Should().BeTrue();
        (await ack.WaitAsync(HangGuard)).Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task A_peer_that_reports_only_the_version_number_is_refused()
    {
        var versionOnly = typeof(PoolBuild).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>()
            .Single().InformationalVersion;
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor(versionOnly), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, PoolBuild.Current, 5, _ => null, time, CancellationToken.None);

        result.Refusal.Should().Be("build_mismatch");
        (await ack.WaitAsync(HangGuard)).Refusal.Should().Be("build_mismatch");
    }

    [Theory]
    [InlineData("1.2.0", "1.2.0+abc")]
    [InlineData("1.2.0+sha", "1.2.0+sha.abc")]
    public void The_build_carries_exactly_one_plus_after_the_version(string informationalVersion, string expected)
    {
        var build = PoolBuild.Compose(informationalVersion, "abc");

        build.Should().Be(expected);
        build.Count(character => character == '+').Should().Be(1);
    }

    [Fact]
    public async Task Builds_are_compared_ordinally()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0+abc", 5, _ => null, time, CancellationToken.None);

        result.Refusal.Should().Be("build_mismatch");
        (await ack.WaitAsync(HangGuard)).Refusal.Should().Be("build_mismatch");
    }

    [Fact]
    public async Task Admit_can_refuse_with_its_own_code()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0", 5, _ => "pool_unknown", time, CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.Refusal.Should().Be("pool_unknown");
        var received = await ack.WaitAsync(HangGuard);
        received.Accepted.Should().BeFalse();
        received.Refusal.Should().Be("pool_unknown");
        received.HeartbeatSeconds.Should().Be(5);
    }

    [Fact]
    public async Task Admit_is_not_asked_about_a_mismatched_build()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        var asked = false;

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.3.0", 5, _ => { asked = true; return null; }, time, CancellationToken.None);
        await ack.WaitAsync(HangGuard);

        asked.Should().BeFalse();
    }

    [Fact]
    public async Task A_first_frame_that_is_not_a_hello_is_refused()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await PoolFrameCodec.WriteAsync(streams.AOutput, new PoolFrame(PoolFrameKind.Request, Encoding.UTF8.GetBytes("{}")), CancellationToken.None);

        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.Refusal.Should().Be("hello_expected");
        var answer = await ReadAckAsync(streams.AInput);
        answer.Accepted.Should().BeFalse();
        answer.Refusal.Should().Be("hello_expected");
        answer.HostBuild.Should().Be("1.2.0");
    }

    [Fact]
    public async Task A_hello_frame_with_a_missing_member_is_refused_as_not_a_hello()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await PoolFrameCodec.WriteAsync(streams.AOutput, new PoolFrame(PoolFrameKind.Hello, Encoding.UTF8.GetBytes("{}")), CancellationToken.None);

        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Refusal.Should().Be("hello_expected");
        (await ReadAckAsync(streams.AInput)).Refusal.Should().Be("hello_expected");
    }

    [Fact]
    public async Task A_first_frame_the_codec_refuses_is_refused_as_not_a_hello()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await streams.AOutput.WriteAsync(new byte[] { 0, 0, 0, 1, 99 });

        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.Hello.Should().BeNull();
        result.Refusal.Should().Be("hello_expected");
        (await ReadAckAsync(streams.AInput)).Refusal.Should().Be("hello_expected");
    }

    [Fact]
    public async Task The_host_reports_a_stream_that_ends_before_any_frame_and_writes_nothing()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await streams.AOutput.DisposeAsync();

        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Should().Be(new PoolHandshakeResult(false, null, "handshake_closed"));
        await streams.BOutput.DisposeAsync();
        (await PoolFrameCodec.ReadAsync(streams.AInput, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task The_host_gives_up_after_the_timeout()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        var input = new ReadEnteredStream(streams.BInput);

        var accept = PoolHandshake.AcceptAsync(input, streams.BOutput, "1.2.0", 5, _ => null, time, CancellationToken.None);
        await input.ReadEntered.WaitAsync(HangGuard);
        time.Advance(PoolHandshake.Timeout);
        var result = await accept.WaitAsync(HangGuard);

        result.Should().Be(new PoolHandshakeResult(false, null, "handshake_timeout"));
        await streams.BOutput.DisposeAsync();
        (await PoolFrameCodec.ReadAsync(streams.AInput, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_longer_timeout_holds_past_the_default_and_expires_at_its_own_limit()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        var input = new ReadEnteredStream(streams.BInput);
        var limit = TimeSpan.FromSeconds(30);

        var accept = PoolHandshake.AcceptAsync(input, streams.BOutput, "1.2.0", 5, _ => null, limit, time, CancellationToken.None);
        await input.ReadEntered.WaitAsync(HangGuard);
        time.Advance(PoolHandshake.Timeout);
        var givenUpAtDefault = accept.IsCompleted;
        time.Advance(limit - PoolHandshake.Timeout);
        var result = await accept.WaitAsync(HangGuard);

        givenUpAtDefault.Should().BeFalse();
        result.Should().Be(new PoolHandshakeResult(false, null, "handshake_timeout"));
    }

    [Fact]
    public async Task The_host_still_returns_its_refusal_when_the_pool_is_already_gone()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await PoolFrameCodec.WriteAsync(streams.AOutput, new PoolFrame(PoolFrameKind.Heartbeat, ReadOnlyMemory<byte>.Empty), CancellationToken.None);

        var result = await PoolHandshake.AcceptAsync(streams.BInput, new BrokenWriteStream(), "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Should().Be(new PoolHandshakeResult(false, null, "hello_expected"));
    }

    [Fact]
    public async Task Cancelling_the_host_surfaces_as_cancellation_not_as_a_timeout()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        var input = new ReadEnteredStream(streams.BInput);
        using var cancellation = new CancellationTokenSource();

        var accept = PoolHandshake.AcceptAsync(input, streams.BOutput, "1.2.0", 5, _ => null, time, cancellation.Token);
        await input.ReadEntered.WaitAsync(HangGuard);
        await cancellation.CancelAsync();

        await accept.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_host_reads_exactly_the_hello_and_leaves_the_next_frame_to_the_session()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await PoolFrameCodec.WriteAsync(streams.AOutput, PoolProtocolJson.ToFrame(PoolFrameKind.Hello, HelloFor("1.2.0"), PoolProtocolJson.Default.PoolHello), CancellationToken.None);
        await PoolFrameCodec.WriteAsync(streams.AOutput, new PoolFrame(PoolFrameKind.Heartbeat, ReadOnlyMemory<byte>.Empty), CancellationToken.None);

        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Accepted.Should().BeTrue();
        var next = await PoolFrameCodec.ReadAsync(streams.BInput, CancellationToken.None);
        next!.Value.Kind.Should().Be(PoolFrameKind.Heartbeat);
    }

    [Fact]
    public async Task The_pool_gives_up_after_the_timeout()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        var input = new ReadEnteredStream(streams.AInput);

        var send = PoolHandshake.SendHelloAsync(input, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        await input.ReadEntered.WaitAsync(HangGuard);
        time.Advance(PoolHandshake.Timeout);

        var failure = await send.Invoking(task => task).Should().ThrowAsync<PoolProtocolException>();
        failure.Which.Code.Should().Be("handshake_timeout");
    }

    [Fact]
    public async Task The_pool_reports_a_closed_stream()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await streams.BOutput.DisposeAsync();

        var send = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);

        var failure = await send.Invoking(task => task).Should().ThrowAsync<PoolProtocolException>();
        failure.Which.Code.Should().Be("handshake_closed");
    }

    [Fact]
    public async Task The_pool_rejects_an_answer_that_is_not_a_hello_ack()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await PoolFrameCodec.WriteAsync(streams.BOutput, new PoolFrame(PoolFrameKind.Heartbeat, ReadOnlyMemory<byte>.Empty), CancellationToken.None);

        var send = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);

        var failure = await send.Invoking(task => task).Should().ThrowAsync<PoolProtocolException>();
        failure.Which.Code.Should().Be("hello_ack_expected");
    }

    [Fact]
    public async Task The_pool_rejects_a_hello_ack_with_a_missing_member()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await PoolFrameCodec.WriteAsync(streams.BOutput, new PoolFrame(PoolFrameKind.HelloAck, Encoding.UTF8.GetBytes("{}")), CancellationToken.None);

        var send = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);

        var failure = await send.Invoking(task => task).Should().ThrowAsync<PoolProtocolException>();
        failure.Which.Code.Should().Be("hello_ack_expected");
    }

    [Fact]
    public async Task A_pool_that_is_gone_when_the_host_accepts_is_reported_as_closed()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        var hello = HelloFor("1.2.0");
        await PoolFrameCodec.WriteAsync(streams.AOutput, PoolProtocolJson.ToFrame(PoolFrameKind.Hello, hello, PoolProtocolJson.Default.PoolHello), CancellationToken.None);

        var result = await PoolHandshake.AcceptAsync(streams.BInput, new BrokenWriteStream(), "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Should().Be(new PoolHandshakeResult(false, hello, "handshake_closed"));
    }

    [Fact]
    public async Task A_host_read_that_fails_is_reported_as_closed()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var result = await PoolHandshake.AcceptAsync(new BrokenReadStream(), streams.BOutput, "1.2.0", 5, _ => null, time, CancellationToken.None);

        result.Should().Be(new PoolHandshakeResult(false, null, "handshake_closed"));
    }

    [Fact]
    public async Task A_pool_write_that_fails_is_reported_as_closed()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var send = PoolHandshake.SendHelloAsync(streams.AInput, new BrokenWriteStream(), HelloFor("1.2.0"), time, CancellationToken.None);

        var failure = await send.Invoking(task => task).Should().ThrowAsync<PoolProtocolException>();
        failure.Which.Code.Should().Be("handshake_closed");
    }

    [Fact]
    public async Task A_pool_read_that_fails_is_reported_as_closed()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var send = PoolHandshake.SendHelloAsync(new BrokenReadStream(), streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);

        var failure = await send.Invoking(task => task).Should().ThrowAsync<PoolProtocolException>();
        failure.Which.Code.Should().Be("handshake_closed");
    }

    [Fact]
    public async Task An_awaited_admit_delays_the_acknowledgement_until_it_completes()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var accept = PoolHandshake.AcceptAsync(
            streams.BInput,
            streams.BOutput,
            "1.2.0",
            5,
            async (_, _) =>
            {
                entered.TrySetResult();
                return await release.Task;
            },
            time,
            CancellationToken.None);
        await entered.Task.WaitAsync(HangGuard);

        ack.IsCompleted.Should().BeFalse("the host has not answered while its admit is awaiting");
        accept.IsCompleted.Should().BeFalse();

        release.SetResult(null);
        var result = await accept.WaitAsync(HangGuard);
        var received = await ack.WaitAsync(HangGuard);

        result.Accepted.Should().BeTrue();
        received.Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task An_awaited_admit_receives_the_hello_and_the_handshake_token()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        PoolHello? seen = null;
        var token = default(CancellationToken);

        _ = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        await PoolHandshake.AcceptAsync(
            streams.BInput,
            streams.BOutput,
            "1.2.0",
            5,
            (hello, admitToken) =>
            {
                seen = hello;
                token = admitToken;
                return ValueTask.FromResult<string?>(null);
            },
            time,
            cancellation.Token).WaitAsync(HangGuard);

        seen.Should().Be(HelloFor("1.2.0"));
        token.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task A_refusal_from_an_awaited_admit_is_sent_to_the_pool()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(
            streams.BInput,
            streams.BOutput,
            "1.2.0",
            5,
            async (_, _) =>
            {
                await Task.Yield();
                return "pool_hosted_elsewhere";
            },
            time,
            CancellationToken.None);

        result.Accepted.Should().BeFalse();
        result.Refusal.Should().Be("pool_hosted_elsewhere");
        result.Hello.Should().Be(HelloFor("1.2.0"));
        var received = await ack.WaitAsync(HangGuard);
        received.Accepted.Should().BeFalse();
        received.Refusal.Should().Be("pool_hosted_elsewhere");
    }

    [Fact]
    public async Task An_awaited_admit_is_not_asked_about_a_mismatched_build()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        var asked = false;

        _ = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(
            streams.BInput,
            streams.BOutput,
            "1.3.0",
            5,
            (_, _) =>
            {
                asked = true;
                return ValueTask.FromResult<string?>(null);
            },
            time,
            CancellationToken.None);

        asked.Should().BeFalse();
        result.Refusal.Should().Be("build_mismatch");
    }

    [Fact]
    public async Task Cancelling_the_host_during_an_awaited_admit_surfaces_as_cancellation_and_writes_nothing()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var accept = PoolHandshake.AcceptAsync(
            streams.BInput,
            streams.BOutput,
            "1.2.0",
            5,
            async (_, admitToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, admitToken);
                return null;
            },
            time,
            cancellation.Token);
        await entered.Task.WaitAsync(HangGuard);
        await cancellation.CancelAsync();

        await accept.Invoking(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await streams.BOutput.DisposeAsync();
        (await PoolFrameCodec.ReadAsync(streams.AInput, CancellationToken.None).AsTask().WaitAsync(HangGuard)).Should().BeNull("neither an acknowledgement nor a refusal was written");
    }

    [Fact]
    public async Task The_synchronous_admit_still_works_beside_the_awaited_one()
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();

        var ack = PoolHandshake.SendHelloAsync(streams.AInput, streams.AOutput, HelloFor("1.2.0"), time, CancellationToken.None);
        var result = await PoolHandshake.AcceptAsync(streams.BInput, streams.BOutput, "1.2.0", 5, _ => "pool_unknown", PoolHandshake.Timeout, time, CancellationToken.None);

        result.Refusal.Should().Be("pool_unknown");
        (await ack.WaitAsync(HangGuard)).Refusal.Should().Be("pool_unknown");
    }

    private static async Task<PoolHelloAck> ReadAckAsync(Stream input)
    {
        var frame = await PoolFrameCodec.ReadAsync(input, CancellationToken.None);
        frame!.Value.Kind.Should().Be(PoolFrameKind.HelloAck);
        return PoolProtocolJson.FromFrame(frame.Value, PoolProtocolJson.Default.PoolHelloAck);
    }

    private sealed class ReadEnteredStream(Stream inner) : Stream
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReadEntered => entered.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = inner.ReadAsync(buffer, cancellationToken);
            entered.TrySetResult();
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BrokenReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("The pipe is closed.");

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BrokenWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("The pipe is closed.");

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
