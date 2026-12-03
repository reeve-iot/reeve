using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Storage;
using Xunit;

namespace Reeve.PluginHost.Tests.Storage;

public sealed class PoolObjectStorageUploadTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);
    private static readonly Guid Handle = Guid.NewGuid();

    private static (PoolObjectStorage Storage, ScriptedStorageCaller Caller) StorageOver(FakeTimeProvider clock, int chunks)
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.WriteOpen, new StorageWriteOpenResponse(Handle));
        caller.Script(StorageTargets.WriteChunk, Enumerable.Range(0, chunks).Select(_ => (object)new PoolEmpty()).ToArray());
        caller.Script(StorageTargets.WriteCommit, new PoolEmpty());
        caller.Script(StorageTargets.Close, new PoolEmpty());
        return (new PoolObjectStorage(Guid.NewGuid(), new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), caller), clock), caller);
    }

    private static byte[] Sent(ScriptedStorageCaller caller) =>
        caller.RequestsOf<StorageWriteChunkRequest>(StorageTargets.WriteChunk).SelectMany(request => request.Data).ToArray();

    private static async Task ReleaseAsync(ScriptedSource source, Task put)
    {
        if (put.IsCompleted)
        {
            return;
        }

        await source.EndAsync();
        await Task.WhenAny(put.WaitAsync(Guard));
    }

    [Fact]
    public async Task A_slow_source_gets_a_partial_chunk_sent_once_the_flush_interval_has_passed()
    {
        var clock = new FakeTimeProvider();
        var (storage, caller) = StorageOver(clock, chunks: 2);
        var source = new ScriptedSource();
        var put = storage.PutStreamAsync("slow", source);
        try
        {
            await source.DeliverAsync([1, 2, 3]);
            caller.CountOf(StorageTargets.WriteChunk).Should().Be(0);

            clock.Advance(PoolObjectStorage.FlushInterval - TimeSpan.FromSeconds(1));
            await source.DeliverAsync([4, 5]);
            caller.CountOf(StorageTargets.WriteChunk).Should().Be(0);

            clock.Advance(TimeSpan.FromSeconds(1));
            await source.DeliverAsync([6]);
            caller.CountOf(StorageTargets.WriteChunk).Should().Be(1);
            Sent(caller).Should().Equal(1, 2, 3, 4, 5, 6);

            await source.DeliverAsync([7]);
            clock.Advance(PoolObjectStorage.FlushInterval);
            await source.DeliverAsync([8]);
            caller.CountOf(StorageTargets.WriteChunk).Should().Be(2);

            await source.EndAsync();
            await put.WaitAsync(Guard);

            Sent(caller).Should().Equal(1, 2, 3, 4, 5, 6, 7, 8);
            caller.CountOf(StorageTargets.WriteCommit).Should().Be(1);
        }
        finally
        {
            await ReleaseAsync(source, put);
        }
    }

    [Fact]
    public async Task A_source_that_delivers_small_pieces_without_time_passing_sends_one_chunk_at_the_end()
    {
        var clock = new FakeTimeProvider();
        var (storage, caller) = StorageOver(clock, chunks: 1);
        var source = new ScriptedSource();
        var put = storage.PutStreamAsync("fast", source);
        try
        {
            for (byte piece = 0; piece < 5; piece++)
            {
                await source.DeliverAsync([piece]);
            }

            caller.CountOf(StorageTargets.WriteChunk).Should().Be(0);

            await source.EndAsync();
            await put.WaitAsync(Guard);

            caller.CountOf(StorageTargets.WriteChunk).Should().Be(1);
            Sent(caller).Should().Equal(0, 1, 2, 3, 4);
        }
        finally
        {
            await ReleaseAsync(source, put);
        }
    }

    [Fact]
    public async Task The_interval_runs_from_the_open_for_the_first_chunk()
    {
        var clock = new FakeTimeProvider();
        var (storage, caller) = StorageOver(clock, chunks: 1);
        var source = new ScriptedSource();
        var put = storage.PutStreamAsync("late-first", source);
        try
        {
            clock.Advance(PoolObjectStorage.FlushInterval);
            await source.DeliverAsync([9]);

            caller.CountOf(StorageTargets.WriteChunk).Should().Be(1);
            Sent(caller).Should().Equal(9);
        }
        finally
        {
            await ReleaseAsync(source, put);
        }
    }

    [Fact]
    public async Task A_stream_read_open_carries_its_own_deadline()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ReadOpen, new StorageReadOpenResponse(true, Handle, 3, [1, 2, 3], true));
        var storage = new PoolObjectStorage(Guid.NewGuid(), new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), caller), TimeProvider.System);

        await using var stream = await storage.OpenReadAsync("k");

        caller.DeadlinesOf(StorageTargets.ReadOpen).Should().Equal(PoolObjectStorage.ReadOpenDeadline);
    }

    [Fact]
    public async Task A_bytes_read_open_carries_its_own_deadline()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ReadOpen, new StorageReadOpenResponse(true, null, 3, [1, 2, 3], true));
        var storage = new PoolObjectStorage(Guid.NewGuid(), new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), caller), TimeProvider.System);

        await storage.GetBytesAsync("k");

        caller.DeadlinesOf(StorageTargets.ReadOpen).Should().Equal(PoolObjectStorage.ReadOpenDeadline);
    }

    private sealed class ScriptedSource : Stream
    {
        private readonly Channel<TaskCompletionSource<byte[]>> reads = Channel.CreateUnbounded<TaskCompletionSource<byte[]>>();
        private int ended;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public async Task DeliverAsync(byte[] piece)
        {
            var read = await reads.Reader.ReadAsync().AsTask().WaitAsync(Guard);
            read.SetResult(piece);
            await reads.Reader.WaitToReadAsync().AsTask().WaitAsync(Guard);
        }

        public async Task EndAsync()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0)
            {
                return;
            }

            var read = await reads.Reader.ReadAsync().AsTask().WaitAsync(Guard);
            read.SetResult([]);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Writer.TryWrite(read);
            var piece = await read.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            piece.CopyTo(buffer);
            return piece.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
