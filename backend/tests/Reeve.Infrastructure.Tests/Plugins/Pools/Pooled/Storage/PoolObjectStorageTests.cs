using System.Security.Cryptography;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.PluginHost.Storage;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Storage;

public sealed class PoolObjectStorageTests
{
    private const string OrderedTarget = "test.ordered";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    public static TheoryData<int> BoundarySizes =>
        [0, 1, StorageWireLimits.ChunkBytes, StorageWireLimits.ChunkBytes + 1, 2 * StorageWireLimits.ChunkBytes, (5 * 1024 * 1024) + 1];

    private static byte[] Pattern(int length, int seed = 0)
    {
        var data = new byte[length];
        for (var index = 0; index < length; index++)
        {
            data[index] = (byte)(((index + seed) * 31) + 7);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BoundarySizes))]
    public async Task An_object_round_trips_at_every_chunk_boundary(int size)
    {
        await using var rig = await PoolStorageRig.StartAsync(maxBytesPerRead: 100_000);
        var data = Pattern(size);

        await rig.Storage.PutBytesAsync("by-bytes", data, new PutOptions(Sensitive: true));
        await rig.Storage.PutStreamAsync("by-stream", new MemoryStream(data), size);

        Hash(rig.Backend.Peek("by-bytes")).Should().Equal(Hash(data));
        Hash(rig.Backend.Peek("by-stream")).Should().Equal(Hash(data));
        rig.Backend.SensitiveOf("by-bytes").Should().BeTrue();
        Hash(await rig.Storage.GetBytesAsync("by-stream")).Should().Equal(Hash(data));
        await using var read = (await rig.Storage.OpenReadAsync("by-bytes"))!;
        var collected = new MemoryStream();
        await read.CopyToAsync(collected);
        Hash(collected.ToArray()).Should().Equal(Hash(data));
        read.Position.Should().Be(size);
    }

    [Fact]
    public async Task A_stream_of_unknown_size_without_a_hint_is_stored_intact()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        var data = Pattern((2 * StorageWireLimits.ChunkBytes) + 17);

        await rig.Storage.PutStreamAsync("unhinted", new TrickleStream(data, 70_000));

        rig.Backend.Peek("unhinted").Should().Equal(data);
        rig.Calls.CountOf(StorageTargets.WriteChunk).Should().Be(3);
    }

    [Fact]
    public async Task A_small_object_costs_one_call_each_way()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        var data = Pattern(1000);

        await rig.Storage.PutBytesAsync("small", data);
        var read = await rig.Storage.GetBytesAsync("small");

        read.Should().Equal(data);
        rig.Calls.Targets.Should().Equal(StorageTargets.Put, StorageTargets.ReadOpen);
        rig.Calls.OwnersOf(StorageTargets.Put).Should().Equal(PoolOwners.Instance(rig.InstanceId));
        rig.Calls.UrgencyOf(StorageTargets.Put).Should().Equal(false);
    }

    [Fact]
    public async Task A_missing_object_reads_as_null_and_exists_metadata_and_delete_answer_what_the_backend_does()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        rig.Backend.Seed("present", Pattern(5));

        (await rig.Storage.GetBytesAsync("absent")).Should().BeNull();
        (await rig.Storage.OpenReadAsync("absent")).Should().BeNull();
        (await rig.Storage.ExistsAsync("present")).Should().BeTrue();
        (await rig.Storage.ExistsAsync("absent")).Should().BeFalse();
        (await rig.Storage.GetMetadataAsync("present"))!.SizeBytes.Should().Be(5);
        (await rig.Storage.GetMetadataAsync("absent")).Should().BeNull();
        (await rig.Storage.DeleteAsync("present")).Should().BeTrue();
        (await rig.Storage.DeleteAsync("present")).Should().BeFalse();
    }

    [Fact]
    public async Task A_source_that_throws_in_the_middle_stores_nothing_and_its_exception_reaches_the_plugin()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        var failure = new InvalidDataException("the source broke");
        var source = new FailingAfterStream(Pattern(StorageWireLimits.ChunkBytes + 10), StorageWireLimits.ChunkBytes + 5, failure);

        var put = () => rig.Storage.PutStreamAsync("broken", source);

        (await put.Should().ThrowAsync<InvalidDataException>()).Which.Should().BeSameAs(failure);
        await rig.CloseAnsweredAsync();
        rig.Backend.Keys.Should().BeEmpty();
        rig.Backend.Puts.Single().Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Cancelling_an_upload_stores_nothing()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        using var cancel = new CancellationTokenSource();
        var source = new CancellingStream(Pattern(StorageWireLimits.ChunkBytes + 10), StorageWireLimits.ChunkBytes, cancel);

        var put = () => rig.Storage.PutStreamAsync("cancelled", source, ct: cancel.Token);

        await put.Should().ThrowAsync<OperationCanceledException>();
        await rig.CloseAnsweredAsync();
        rig.Backend.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task An_upload_over_the_cap_is_refused_and_stores_nothing()
    {
        await using var rig = await PoolStorageRig.StartAsync(maxObjectSizeBytes: StorageWireLimits.ChunkBytes);
        var data = Pattern(StorageWireLimits.ChunkBytes + 1);

        var put = () => rig.Storage.PutBytesAsync("over", data);

        await put.Should().ThrowAsync<ArgumentException>();
        rig.Backend.Keys.Should().BeEmpty();
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task The_fifth_concurrent_upload_is_an_io_exception()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sources = Enumerable.Range(0, PooledHandleLimits.MaxUploadsPerInstance).Select(_ => new HeldStream(gate.Task)).ToList();
        var uploads = new List<Task>();
        try
        {
            for (var index = 0; index < sources.Count; index++)
            {
                uploads.Add(rig.Storage.PutStreamAsync($"held-{index}", sources[index]));
            }

            foreach (var source in sources)
            {
                await source.Reading.WaitAsync(Guard);
            }

            var fifth = () => rig.Storage.PutStreamAsync("fifth", new MemoryStream([1]));

            (await fifth.Should().ThrowAsync<IOException>()).Which.Message.Should().NotBeEmpty();
        }
        finally
        {
            gate.TrySetResult();
            await Task.WhenAll(uploads).WaitAsync(Guard);
        }

        rig.Backend.Keys.Should().HaveCount(PooledHandleLimits.MaxUploadsPerInstance);
    }

    [Fact]
    public async Task Listing_yields_every_key_in_order_across_pages()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        var keys = Enumerable.Range(0, 1200).Select(index => $"k/{index:D5}").ToList();
        foreach (var key in keys)
        {
            rig.Backend.Seed(key, [1]);
        }

        rig.Backend.Seed("other/x", [1]);

        var listed = new List<string>();
        await foreach (var key in rig.Storage.ListKeysAsync("k/"))
        {
            listed.Add(key);
        }

        listed.Should().Equal(keys);
        rig.Calls.CountOf(StorageTargets.ListNext).Should().Be(2);
        rig.Calls.CountOf(StorageTargets.Close).Should().Be(0);
        rig.Backend.OpenListings.Should().Be(0);
    }

    [Fact]
    public async Task Leaving_a_listing_early_closes_it_in_the_backend()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        for (var index = 0; index < StorageWireLimits.ListPageKeys + 10; index++)
        {
            rig.Backend.Seed($"k{index:D4}", [1]);
        }

        await foreach (var _ in rig.Storage.ListKeysAsync())
        {
            break;
        }

        await rig.CloseAnsweredAsync();
        rig.Backend.OpenListings.Should().Be(0);
        rig.Backend.ListingDisposals.Should().Be(1);
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task Disposing_a_read_early_closes_it_in_the_backend()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        rig.Backend.Seed("large", Pattern(StorageWireLimits.ChunkBytes + 1));
        var read = (await rig.Storage.OpenReadAsync("large"))!;
        (await read.ReadAsync(new byte[10])).Should().Be(10);

        await read.DisposeAsync();

        await rig.CloseAnsweredAsync();
        rig.Backend.OpenedStreams.Single().Disposed.Should().BeTrue();
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task A_read_after_the_idle_timeout_is_an_io_exception()
    {
        await using var rig = await PoolStorageRig.StartAsync();
        rig.Backend.Seed("large", Pattern(2 * StorageWireLimits.ChunkBytes));
        await using var read = (await rig.Storage.OpenReadAsync("large"))!;
        var buffer = new byte[StorageWireLimits.ChunkBytes];
        (await read.ReadAsync(buffer)).Should().BeGreaterThan(0);

        rig.Clock.Advance(PooledHandleLimits.IdleTimeout);
        await rig.Backend.OpenedStreams.Single().DisposedSignal.WaitAsync(Guard);

        var late = async () => await read.ReadAsync(buffer);

        (await late.Should().ThrowAsync<IOException>()).Which.Message.Should().Be("The host closed this storage stream: it was unused for too long, its binding ended or its backend replica is gone. Repeat the transfer.");
    }

    public static TheoryData<string> FailureKinds => ["migration", "unavailable", "invalid-key"];

    [Theory]
    [MemberData(nameof(FailureKinds))]
    public async Task Storage_failures_keep_their_SDK_exception_types(string kind)
    {
        await using var rig = await PoolStorageRig.StartAsync();
        Exception? expectedInner = null;
        Func<Task> act;
        switch (kind)
        {
            case "migration":
                rig.Backend.FailNext(new ObjectStorageMigrationInProgressException("Migrating now."));
                act = () => rig.Storage.PutBytesAsync("k", new byte[] { 1 });
                break;
            case "unavailable":
                expectedInner = new IOException("down");
                rig.Backend.FailNext(new ObjectStorageUnavailableException("The store is down.", expectedInner));
                act = () => rig.Storage.GetBytesAsync("k");
                break;
            default:
                act = () => rig.Storage.PutBytesAsync("bad key!", new byte[] { 1 });
                break;
        }

        var failure = (await act.Should().ThrowAsync<Exception>()).Which;

        switch (kind)
        {
            case "migration":
                failure.Should().BeOfType<ObjectStorageMigrationInProgressException>().Which.Message.Should().Be("Migrating now.");
                break;
            case "unavailable":
                failure.Should().BeOfType<ObjectStorageUnavailableException>().Which.Message.Should().Be("The store is down.");
                failure.InnerException.Should().BeOfType<HostCallFailedException>();
                break;
            default:
                failure.Should().BeOfType<ArgumentException>();
                break;
        }
    }

    [Fact]
    public async Task Limits_answers_the_backends_cap_over_a_blocking_call()
    {
        await using var rig = await PoolStorageRig.StartAsync(maxObjectSizeBytes: 12345);

        var limits = await Task.Run(() => rig.Storage.Limits);

        limits.MaxObjectSizeBytes.Should().Be(12345);
        rig.Calls.UrgencyOf(StorageTargets.Limits).Should().Equal(true);
        rig.Calls.OwnersOf(StorageTargets.Limits).Should().Equal(PoolOwners.Instance(rig.InstanceId));
    }

    [Fact]
    public async Task Storage_calls_do_not_wait_behind_the_instances_ordered_calls()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await PoolStorageRig.StartAsync(beforeStart: pair => pair.A.Handle(
            OrderedTarget,
            PoolPluginJson.Default.InstanceRef,
            PoolProtocolJson.Default.PoolEmpty,
            async (_, _, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return new PoolEmpty();
            }));
        Task? ordered = null;
        try
        {
            ordered = rig.HostCalls.OrderedAsync(OrderedTarget, new InstanceRef(rig.InstanceId), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None);
            await entered.Task.WaitAsync(Guard);

            await rig.Storage.PutBytesAsync("meanwhile", Pattern(100)).WaitAsync(Guard);
            var read = await rig.Storage.GetBytesAsync("meanwhile").WaitAsync(Guard);

            read.Should().Equal(Pattern(100));
            ordered.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
            if (ordered is not null)
            {
                await ordered.WaitAsync(Guard);
            }
        }
    }

    private static byte[] Hash(byte[]? data) => SHA256.HashData(data ?? throw new InvalidOperationException("The object was not stored."));

    private sealed class PoolStorageRig : IAsyncDisposable
    {
        private readonly StorageEndpointRig inner;
        private readonly GatedPoolCaller gated;
        private readonly TaskCompletionSource closeAnswered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private PoolStorageRig(StorageEndpointRig inner)
        {
            this.inner = inner;
            gated = new GatedPoolCaller(inner.Pair.B, inner.Pair.TimeB);
            Calls = new RecordingPoolCaller(gated);
            Calls.OnAnswered(StorageTargets.Close, () => closeAnswered.TrySetResult());
            HostCalls = new HostCalls(new HostCallIdentity(inner.InstanceId, inner.Binding.BindingId, PoolOwners.Instance(inner.InstanceId), false), Calls);
            Storage = new PoolObjectStorage(inner.InstanceId, HostCalls, TimeProvider.System);
        }

        public InMemoryObjectStorage Backend => inner.Storage;

        public PooledHandles Handles => inner.Handles;

        public PooledBinding Binding => inner.Binding;

        public Guid InstanceId => inner.InstanceId;

        public Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock => inner.Clock;

        public RecordingPoolCaller Calls { get; }

        public HostCalls HostCalls { get; }

        public PoolObjectStorage Storage { get; }

        public static async Task<PoolStorageRig> StartAsync(long maxObjectSizeBytes = 50L * 1024 * 1024, int maxBytesPerRead = int.MaxValue, Action<LoopbackPair>? beforeStart = null) =>
            new(await StorageEndpointRig.StartAsync(maxObjectSizeBytes, maxBytesPerRead, beforeStart));

        public Task CloseAnsweredAsync() => closeAnswered.Task.WaitAsync(Guard);

        public async ValueTask DisposeAsync()
        {
            gated.Dispose();
            await inner.DisposeAsync();
        }
    }

    private sealed class TrickleStream(byte[] data, int perRead) : Stream
    {
        private int position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Take(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Take(buffer.Span));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Take(Span<byte> buffer)
        {
            var count = Math.Min(Math.Min(buffer.Length, perRead), data.Length - position);
            data.AsSpan(position, count).CopyTo(buffer);
            position += count;
            return count;
        }
    }

    private sealed class FailingAfterStream(byte[] data, int failAfter, Exception failure) : Stream
    {
        private int position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (position >= failAfter)
            {
                return ValueTask.FromException<int>(failure);
            }

            var count = Math.Min(Math.Min(buffer.Length, failAfter - position), data.Length - position);
            data.AsSpan(position, count).CopyTo(buffer.Span);
            position += count;
            return ValueTask.FromResult(count);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancellingStream(byte[] data, int cancelAfter, CancellationTokenSource cancel) : Stream
    {
        private int position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (position >= cancelAfter)
            {
                cancel.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var count = Math.Min(Math.Min(buffer.Length, cancelAfter - position), data.Length - position);
            data.AsSpan(position, count).CopyTo(buffer.Span);
            position += count;
            return ValueTask.FromResult(count);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HeldStream(Task gate) : Stream
    {
        private readonly TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reading => reading.Task;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reading.TrySetResult();
            await gate.WaitAsync(cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
