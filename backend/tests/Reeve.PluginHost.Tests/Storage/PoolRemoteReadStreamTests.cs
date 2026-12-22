using AwesomeAssertions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Storage;
using Xunit;

namespace Reeve.PluginHost.Tests.Storage;

public sealed class PoolRemoteReadStreamTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);
    private static readonly Guid Handle = Guid.NewGuid();

    private static byte[] Pattern(int length, int seed = 0) =>
        Enumerable.Range(0, length).Select(index => (byte)(((index + seed) * 31) + 7)).ToArray();

    private static async Task<(Stream Stream, ScriptedStorageCaller Caller)> OpenAsync(StorageReadOpenResponse open, params object[] next)
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ReadOpen, open);
        caller.Script(StorageTargets.ReadNext, next);
        caller.Script(StorageTargets.Close, new PoolEmpty(), new PoolEmpty());
        var storage = new PoolObjectStorage(Guid.NewGuid(), new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), caller), TimeProvider.System);
        var stream = await storage.OpenReadAsync("key");
        return (stream!, caller);
    }

    [Fact]
    public async Task It_reports_its_length_and_position_and_refuses_to_seek()
    {
        var (stream, _) = await OpenAsync(new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false), new StorageChunkResponse(Pattern(6, 4), true));
        await using var owned = stream;

        stream.CanRead.Should().BeTrue();
        stream.CanSeek.Should().BeFalse();
        stream.CanWrite.Should().BeFalse();
        stream.Length.Should().Be(10);
        stream.Position.Should().Be(0);
        var buffer = new byte[3];
        (await stream.ReadAsync(buffer)).Should().Be(3);
        stream.Position.Should().Be(3);
        ((Action)(() => stream.Position = 0)).Should().Throw<NotSupportedException>();
        ((Action)(() => stream.Seek(0, SeekOrigin.Begin))).Should().Throw<NotSupportedException>();
        ((Action)(() => stream.SetLength(1))).Should().Throw<NotSupportedException>();
        ((Action)(() => stream.Write(buffer, 0, 1))).Should().Throw<NotSupportedException>();
    }

    [Fact]
    public async Task A_length_the_backend_did_not_tell_is_not_supported()
    {
        var (stream, _) = await OpenAsync(new StorageReadOpenResponse(true, Handle, null, Pattern(4), false));
        await using var owned = stream;

        ((Action)(() => _ = stream.Length)).Should().Throw<NotSupportedException>();
    }

    [Fact]
    public async Task An_object_the_first_answer_ended_reports_the_bytes_received_as_its_length()
    {
        var (stream, _) = await OpenAsync(new StorageReadOpenResponse(true, null, null, Pattern(4), true));
        await using var owned = stream;

        stream.Length.Should().Be(4);
    }

    [Fact]
    public async Task A_disposed_stream_cannot_read()
    {
        var (stream, _) = await OpenAsync(new StorageReadOpenResponse(true, null, 4, Pattern(4), true));
        stream.CanRead.Should().BeTrue();

        await stream.DisposeAsync();

        stream.CanRead.Should().BeFalse();
    }

    [Fact]
    public async Task A_read_cancelled_before_it_reaches_the_host_closes_the_handle()
    {
        var (stream, caller) = await OpenAsync(new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false));
        var buffer = new byte[4];
        (await stream.ReadAsync(buffer)).Should().Be(4);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        var read = async () => await stream.ReadAsync(buffer, cancel.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        await caller.CloseSeen.WaitAsync(Guard);
        caller.CountOf(StorageTargets.Close).Should().Be(1);
        var later = async () => await stream.ReadAsync(buffer);
        (await later.Should().ThrowAsync<IOException>()).Which.Message.Should().Be("An earlier read of this storage stream failed.");
        await stream.DisposeAsync();
        caller.CountOf(StorageTargets.Close).Should().Be(1);
    }

    [Fact]
    public async Task A_failed_read_is_kept_as_the_inner_exception_of_later_reads()
    {
        var (stream, _) = await OpenAsync(
            new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false),
            new PoolCallException("boom", "The host failed."));
        var buffer = new byte[4];
        (await stream.ReadAsync(buffer)).Should().Be(4);

        var first = async () => await stream.ReadAsync(buffer);
        var second = async () => await stream.ReadAsync(buffer);

        var original = (await first.Should().ThrowAsync<IOException>()).Which;
        original.InnerException.Should().BeOfType<HostCallFailedException>();
        var later = (await second.Should().ThrowAsync<IOException>()).Which;
        later.Message.Should().Be("An earlier read of this storage stream failed.");
        later.InnerException.Should().BeSameAs(original);
    }

    [Theory]
    [InlineData(PoolCallCodes.DeadlineExceeded, typeof(TimeoutException))]
    [InlineData(PoolCallCodes.SessionEnded, typeof(HostCallFailedException))]
    [InlineData(PoolCallCodes.Busy, typeof(HostCallFailedException))]
    [InlineData(HostFaultCodes.HostCancelled, typeof(OperationCanceledException))]
    public async Task The_first_read_that_the_pool_cannot_complete_is_an_io_exception(string code, Type inner)
    {
        var (stream, _) = await OpenAsync(
            new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false),
            new PoolCallException(code, "The call did not finish."));
        var buffer = new byte[4];
        (await stream.ReadAsync(buffer)).Should().Be(4);

        var first = async () => await stream.ReadAsync(buffer);
        var second = async () => await stream.ReadAsync(buffer);

        (await first.Should().ThrowAsync<IOException>()).Which.InnerException.Should().BeOfType(inner);
        await second.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task The_first_read_that_times_out_is_an_io_exception()
    {
        var (stream, _) = await OpenAsync(
            new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false),
            new PoolCallException(PoolCallCodes.DeadlineExceeded, "The chunk did not arrive."));
        var buffer = new byte[4];
        stream.ReadExactly(buffer);

        var read = () => stream.ReadExactly(buffer);

        read.Should().Throw<IOException>().Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task The_first_read_refused_by_the_host_is_an_io_exception()
    {
        var (stream, _) = await OpenAsync(
            new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false),
            new PoolCallException(HostFaultCodes.HostFailed, "The store failed."));
        var buffer = new byte[4];
        (await stream.ReadAsync(buffer)).Should().Be(4);

        var read = async () => await stream.ReadAsync(buffer);

        (await read.Should().ThrowAsync<IOException>()).Which.InnerException.Should().BeOfType<HostCallFailedException>();
    }

    [Fact]
    public async Task A_cancelled_first_read_is_a_cancellation()
    {
        var (stream, _) = await OpenAsync(
            new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false),
            new StorageChunkResponse(Pattern(6, 4), true));
        var buffer = new byte[4];
        (await stream.ReadAsync(buffer)).Should().Be(4);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        var read = async () => await stream.ReadAsync(buffer, cancel.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_busy_answer_leaves_the_stream_usable_and_does_not_close_it()
    {
        var (stream, caller) = await OpenAsync(
            new StorageReadOpenResponse(true, Handle, 8, Pattern(4), false),
            new PoolCallException(HandleCodes.Busy, "The handle is in use by another call."),
            new StorageChunkResponse(Pattern(4, 4), true));
        var buffer = new byte[4];
        (await stream.ReadAsync(buffer)).Should().Be(4);

        var busy = async () => await stream.ReadAsync(buffer);
        (await busy.Should().ThrowAsync<IOException>()).Which.InnerException.Should().BeAssignableTo<InvalidOperationException>();

        (await stream.ReadAsync(buffer)).Should().Be(4);
        buffer.Should().Equal(Pattern(4, 4));
        await stream.DisposeAsync();
        caller.CountOf(StorageTargets.Close).Should().Be(0);
    }

    [Fact]
    public async Task Small_reads_are_served_from_the_chunk_without_a_call()
    {
        var first = Pattern(10);
        var (stream, caller) = await OpenAsync(new StorageReadOpenResponse(true, Handle, 14, first, false), new StorageChunkResponse(Pattern(4, 10), true));
        await using var owned = stream;
        var collected = new List<byte>();
        var buffer = new byte[3];

        while (collected.Count < 10)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(3, 10 - collected.Count)));
            collected.AddRange(buffer.Take(read));
        }

        collected.Should().Equal(first);
        caller.CountOf(StorageTargets.ReadNext).Should().Be(0);
        (await stream.ReadAsync(buffer)).Should().Be(3);
        caller.CountOf(StorageTargets.ReadNext).Should().Be(1);
    }

    [Fact]
    public async Task After_the_end_reads_return_zero_and_make_no_call()
    {
        var (stream, caller) = await OpenAsync(new StorageReadOpenResponse(true, Handle, 6, Pattern(4), false), new StorageChunkResponse(Pattern(2, 4), true));
        await using var owned = stream;
        var all = new MemoryStream();

        await stream.CopyToAsync(all);

        all.ToArray().Should().Equal(Pattern(6));
        (await stream.ReadAsync(new byte[4])).Should().Be(0);
        stream.Read(new byte[4], 0, 4).Should().Be(0);
        caller.CountOf(StorageTargets.ReadNext).Should().Be(1);
    }

    [Fact]
    public async Task Disposing_before_the_end_closes_the_handle_and_after_the_end_sends_nothing()
    {
        var (early, earlyCaller) = await OpenAsync(new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false));

        await early.DisposeAsync();
        early.Dispose();

        await earlyCaller.CloseSeen.WaitAsync(Guard);
        earlyCaller.CountOf(StorageTargets.Close).Should().Be(1);

        var (done, doneCaller) = await OpenAsync(new StorageReadOpenResponse(true, Handle, 6, Pattern(4), false), new StorageChunkResponse(Pattern(2, 4), true));
        await done.CopyToAsync(Stream.Null);
        await done.DisposeAsync();
        done.Dispose();

        doneCaller.CountOf(StorageTargets.Close).Should().Be(0);

        var (whole, wholeCaller) = await OpenAsync(new StorageReadOpenResponse(true, null, 4, Pattern(4), true));
        await whole.DisposeAsync();

        wholeCaller.Targets.Should().Equal(StorageTargets.ReadOpen);
    }

    [Fact]
    public async Task A_read_after_dispose_throws_object_disposed()
    {
        var (stream, _) = await OpenAsync(new StorageReadOpenResponse(true, null, 4, Pattern(4), true));
        await stream.DisposeAsync();

        var read = async () => await stream.ReadAsync(new byte[2]);

        await read.Should().ThrowAsync<ObjectDisposedException>();
        ((Action)(() => stream.ReadExactly(new byte[2]))).Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task A_read_after_the_host_closed_the_handle_is_an_io_exception()
    {
        var (stream, caller) = await OpenAsync(
            new StorageReadOpenResponse(true, Handle, 10, Pattern(4), false),
            new PoolCallException(HandleCodes.Unknown, "The binding holds no such handle."));
        var buffer = new byte[4];
        (await stream.ReadAsync(buffer)).Should().Be(4);

        var first = async () => await stream.ReadAsync(buffer);
        var second = async () => await stream.ReadAsync(buffer);

        (await first.Should().ThrowAsync<IOException>()).Which.Message.Should().Be("The host closed this storage stream: it was unused for too long, its binding ended or its backend replica is gone. Repeat the transfer.");
        await second.Should().ThrowAsync<IOException>();
        await stream.DisposeAsync();
        caller.CountOf(StorageTargets.Close).Should().Be(0);
        caller.CountOf(StorageTargets.ReadNext).Should().Be(1);
    }

    [Fact]
    public async Task The_synchronous_read_returns_the_same_bytes()
    {
        var expected = Pattern(25);
        var (stream, _) = await OpenAsync(
            new StorageReadOpenResponse(true, Handle, 25, expected[..10], false),
            new StorageChunkResponse(expected[10..20], false),
            new StorageChunkResponse(expected[20..], true));
        await using var owned = stream;
        var collected = new List<byte>();
        var buffer = new byte[7];
        int read;

        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            collected.AddRange(buffer.Take(read));
        }

        collected.Should().Equal(expected);
        stream.Position.Should().Be(25);
    }

    [Fact]
    public async Task The_synchronous_span_read_returns_the_same_bytes()
    {
        var expected = Pattern(12);
        var (stream, _) = await OpenAsync(new StorageReadOpenResponse(true, Handle, 12, expected[..5], false), new StorageChunkResponse(expected[5..], true));
        await using var owned = stream;
        var collected = new List<byte>();
        Span<byte> buffer = stackalloc byte[4];
        int read;

        while ((read = stream.Read(buffer)) > 0)
        {
            collected.AddRange(buffer[..read].ToArray());
        }

        collected.Should().Equal(expected);
    }
}
