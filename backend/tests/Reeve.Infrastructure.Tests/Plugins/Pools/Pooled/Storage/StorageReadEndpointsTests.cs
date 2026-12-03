using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Storage;

public sealed class StorageReadEndpointsTests
{
    private static byte[] Pattern(int length) =>
        Enumerable.Range(0, length).Select(index => (byte)((index * 31) + 7)).ToArray();

    [Fact]
    public async Task Exists_metadata_delete_and_limits_answer_what_the_storage_answers()
    {
        await using var rig = await StorageEndpointRig.StartAsync(maxObjectSizeBytes: 1234);
        rig.Storage.Seed("a/b.bin", Pattern(10));
        var expected = await rig.Storage.GetMetadataAsync("a/b.bin");
        var key = (string key) => new StorageKeyRequest(rig.InstanceId, key);
        var keyInfo = PoolStorageJson.Default.StorageKeyRequest;

        var exists = await rig.ExistsAsync("a/b.bin");
        var missing = await rig.ExistsAsync("nope");
        var metadata = await rig.CallAsync(StorageTargets.Metadata, key("a/b.bin"), keyInfo, PoolStorageJson.Default.StorageMetadataResponse);
        var noMetadata = await rig.CallAsync(StorageTargets.Metadata, key("nope"), keyInfo, PoolStorageJson.Default.StorageMetadataResponse);
        var limits = await rig.CallAsync(StorageTargets.Limits, new InstanceRef(rig.InstanceId), PoolPluginJson.Default.InstanceRef, PoolStorageJson.Default.StorageLimitsResponse);
        var deleted = await rig.CallAsync(StorageTargets.Delete, key("a/b.bin"), keyInfo, PoolStorageJson.Default.StorageFlagResponse);
        var deletedAgain = await rig.CallAsync(StorageTargets.Delete, key("a/b.bin"), keyInfo, PoolStorageJson.Default.StorageFlagResponse);

        exists.Value.Should().BeTrue();
        missing.Value.Should().BeFalse();
        metadata.Metadata.Should().Be(new StorageMetadataWire(expected!.Key, expected.SizeBytes, expected.CreatedUtc, expected.UpdatedUtc));
        noMetadata.Metadata.Should().BeNull();
        limits.MaxObjectSizeBytes.Should().Be(1234);
        deleted.Value.Should().BeTrue();
        deletedAgain.Value.Should().BeFalse();
        rig.Storage.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task An_object_that_fits_one_chunk_is_answered_whole_and_no_handle_is_kept()
    {
        await using var rig = await StorageEndpointRig.StartAsync(maxBytesPerRead: 300);
        var data = Pattern(1000);
        rig.Storage.Seed("small", data);

        var answer = await rig.ReadOpenAsync("small");

        answer.Found.Should().BeTrue();
        answer.Data.Should().Equal(data);
        answer.End.Should().BeTrue();
        answer.HandleId.Should().BeNull();
        answer.Length.Should().Be(1000);
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
        rig.Storage.OpenedStreams.Single().Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_larger_object_is_read_chunk_by_chunk_and_the_handle_ends_with_it()
    {
        await using var rig = await StorageEndpointRig.StartAsync(maxBytesPerRead: 1000);
        var data = Pattern((2 * StorageWireLimits.ChunkBytes) + 5000);
        rig.Storage.Seed("large", data);

        var first = await rig.ReadOpenAsync("large");
        var handleId = first.HandleId!.Value;
        var second = await rig.ReadNextAsync(handleId);
        var third = await rig.ReadNextAsync(handleId);

        first.End.Should().BeFalse();
        first.Length.Should().Be(data.Length);
        first.Data.Should().HaveCount(StorageWireLimits.ChunkBytes);
        second.End.Should().BeFalse();
        second.Data.Should().HaveCount(StorageWireLimits.ChunkBytes);
        third.End.Should().BeTrue();
        third.Data.Should().HaveCount(5000);
        first.Data.Concat(second.Data).Concat(third.Data).Should().Equal(data);
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
        rig.Storage.OpenedStreams.Single().Disposed.Should().BeTrue();
        var again = () => rig.ReadNextAsync(handleId);
        (await again.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task An_object_of_exactly_one_chunk_ends_on_an_empty_second_chunk()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var data = Pattern(StorageWireLimits.ChunkBytes);
        rig.Storage.Seed("exact", data);

        var first = await rig.ReadOpenAsync("exact");
        var second = await rig.ReadNextAsync(first.HandleId!.Value);

        first.Data.Should().Equal(data);
        first.End.Should().BeFalse();
        second.Data.Should().BeEmpty();
        second.End.Should().BeTrue();
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task A_missing_object_answers_not_found()
    {
        await using var rig = await StorageEndpointRig.StartAsync();

        var answer = await rig.ReadOpenAsync("missing");

        answer.Found.Should().BeFalse();
        answer.Data.Should().BeEmpty();
        answer.HandleId.Should().BeNull();
        answer.Length.Should().BeNull();
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task A_read_handle_of_another_instance_is_unknown()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        rig.Storage.Seed("large", Pattern(StorageWireLimits.ChunkBytes + 1));
        var other = rig.BindInstance(rig.Storage);
        var handleId = (await rig.ReadOpenAsync("large")).HandleId!.Value;

        var foreignRead = () => rig.ReadNextAsync(handleId, other.InstanceId);
        var foreignClose = await rig.CloseAsync(handleId, other.InstanceId);

        (await foreignRead.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
        foreignClose.Should().NotBeNull();
        (await rig.ReadNextAsync(handleId)).End.Should().BeTrue();
    }

    [Fact]
    public async Task A_listing_of_1200_keys_arrives_in_three_pages_in_order()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var keys = Enumerable.Range(0, 1200).Select(index => $"k/{index:D5}").ToList();
        foreach (var key in keys)
        {
            rig.Storage.Seed(key, [1]);
        }

        rig.Storage.Seed("other/x", [1]);

        var first = await rig.ListOpenAsync("k/");
        var second = await rig.ListNextAsync(first.HandleId!.Value);
        var third = await rig.ListNextAsync(first.HandleId!.Value);

        first.Keys.Should().HaveCount(StorageWireLimits.ListPageKeys);
        first.End.Should().BeFalse();
        second.Keys.Should().HaveCount(StorageWireLimits.ListPageKeys);
        second.End.Should().BeFalse();
        third.Keys.Should().HaveCount(200);
        third.End.Should().BeTrue();
        third.HandleId.Should().BeNull();
        first.Keys.Concat(second.Keys).Concat(third.Keys).Should().Equal(keys);
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
        rig.Storage.OpenListings.Should().Be(0);
    }

    [Fact]
    public async Task A_short_listing_is_answered_whole_and_keeps_no_handle()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        rig.Storage.Seed("a", [1]);
        rig.Storage.Seed("b", [1]);

        var answer = await rig.ListOpenAsync();

        answer.Keys.Should().Equal("a", "b");
        answer.End.Should().BeTrue();
        answer.HandleId.Should().BeNull();
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
        rig.Storage.OpenListings.Should().Be(0);
    }

    [Fact]
    public async Task Closing_a_read_disposes_its_stream()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        rig.Storage.Seed("large", Pattern(StorageWireLimits.ChunkBytes + 1));
        var handleId = (await rig.ReadOpenAsync("large")).HandleId!.Value;
        rig.Storage.OpenedStreams.Single().Disposed.Should().BeFalse();

        await rig.CloseAsync(handleId);
        await rig.CloseAsync(handleId);
        await rig.CloseAsync(Guid.NewGuid());

        rig.Storage.OpenedStreams.Single().Disposed.Should().BeTrue();
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
        var next = () => rig.ReadNextAsync(handleId);
        (await next.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task Closing_a_listing_disposes_its_enumerator()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        for (var index = 0; index < StorageWireLimits.ListPageKeys + 1; index++)
        {
            rig.Storage.Seed($"k{index:D4}", [1]);
        }

        var handleId = (await rig.ListOpenAsync()).HandleId!.Value;
        rig.Storage.OpenListings.Should().Be(1);

        await rig.CloseAsync(handleId);

        rig.Storage.OpenListings.Should().Be(0);
    }

    [Fact]
    public async Task An_instance_without_storage_is_refused_facade_not_granted()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var without = rig.BindInstance(null);

        var exists = () => rig.ExistsAsync("k", without.InstanceId);
        var read = () => rig.ReadOpenAsync("k", without.InstanceId);
        var list = () => rig.ListOpenAsync(null, without.InstanceId);

        (await exists.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        (await read.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        (await list.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
    }

    [Fact]
    public async Task A_migration_in_progress_and_an_unavailable_backend_answer_their_own_codes()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        rig.Storage.Seed("k", [1]);

        rig.Storage.FailNext(new ObjectStorageMigrationInProgressException("migrating"));
        var migrating = () => rig.ReadOpenAsync("k");
        var migration = (await migrating.Should().ThrowAsync<PoolCallException>()).Which;

        rig.Storage.FailNext(new ObjectStorageUnavailableException("backend is down", new IOException("inner secret detail")));
        var unavailable = () => rig.ExistsAsync("k");
        var down = (await unavailable.Should().ThrowAsync<PoolCallException>()).Which;

        migration.Code.Should().Be(StorageFaultCodes.MigrationInProgress);
        migration.Message.Should().Be("migrating");
        down.Code.Should().Be(StorageFaultCodes.Unavailable);
        down.Message.Should().Be("backend is down");
    }

    [Fact]
    public async Task A_listing_that_fails_answers_the_mapped_code_and_keeps_no_handle()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        rig.Storage.FailNext(new ObjectStorageUnavailableException("backend is down", new IOException()));

        var list = () => rig.ListOpenAsync();

        (await list.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(StorageFaultCodes.Unavailable);
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
        rig.Storage.OpenListings.Should().Be(0);
    }

    [Fact]
    public async Task An_invalid_key_answers_argument_invalid()
    {
        await using var rig = await StorageEndpointRig.StartAsync();

        var exists = () => rig.ExistsAsync("not a valid key!");
        var read = () => rig.ReadOpenAsync("has space");

        (await exists.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        (await read.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
    }

    [Fact]
    public async Task A_read_refused_at_the_handle_limit_disposes_its_stream_exactly_once()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        FillHandles(rig);
        rig.Storage.Seed("large", Pattern(StorageWireLimits.ChunkBytes + 1));

        var open = () => rig.ReadOpenAsync("large");

        var refusal = (await open.Should().ThrowAsync<PoolCallException>()).Which;
        refusal.Code.Should().Be(HostFaultCodes.LimitReached);
        refusal.Data[HostFaultData.Resource].Should().Be(HostLimitResources.Handles);
        refusal.Data[HostFaultData.Limit].Should().Be("64");
        var stream = rig.Storage.OpenedStreams.Single();
        await stream.DisposedSignal.WaitAsync(Guard);
        stream.DisposeCalls.Should().Be(1);
        stream.SecondDisposeSignal.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_listing_refused_at_the_handle_limit_disposes_its_enumerator_exactly_once()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        FillHandles(rig);
        for (var index = 0; index < StorageWireLimits.ListPageKeys + 1; index++)
        {
            rig.Storage.Seed($"k{index:D4}", [1]);
        }

        var open = () => rig.ListOpenAsync();

        var refusal = (await open.Should().ThrowAsync<PoolCallException>()).Which;
        refusal.Code.Should().Be(HostFaultCodes.LimitReached);
        refusal.Data[HostFaultData.Resource].Should().Be(HostLimitResources.Handles);
        refusal.Data[HostFaultData.Limit].Should().Be("64");
        await WaitUntilAsync(() => rig.Storage.ListingDisposals >= 1);
        rig.Storage.ListingDisposals.Should().Be(1);
        rig.Storage.SecondListingDisposal.IsCompleted.Should().BeFalse();
        rig.Storage.OpenListings.Should().Be(0);
    }

    [Fact]
    public async Task A_full_chunk_of_the_worst_case_base64_text_fits_a_frame_in_both_directions()
    {
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await StorageEndpointRig.StartAsync(beforeStart: pair => pair.A.Handle("test.chunk", PoolStorageJson.Default.StorageWriteChunkRequest, PoolProtocolJson.Default.PoolEmpty, (request, _, _) =>
        {
            received.TrySetResult(request.Data);
            return Task.FromResult(new PoolEmpty());
        }));
        var worst = Enumerable.Range(0, StorageWireLimits.ChunkBytes).Select(index => new byte[] { 0xFB, 0xEF, 0xBE }[index % 3]).ToArray();
        rig.Storage.Seed("worst", worst);
        var read = await rig.ReadOpenAsync("worst");
        await rig.CallAsync("test.chunk", new StorageWriteChunkRequest(rig.InstanceId, Guid.NewGuid(), worst), PoolStorageJson.Default.StorageWriteChunkRequest, PoolProtocolJson.Default.PoolEmpty);

        read.Data.Should().Equal(worst);
        (await received.Task.WaitAsync(Guard)).Should().Equal(worst);
    }

    [Fact]
    public async Task A_second_read_at_the_same_time_is_refused_busy()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        rig.Storage.Seed("large", Pattern((2 * StorageWireLimits.ChunkBytes) + 1));
        var handleId = (await rig.ReadOpenAsync("large")).HandleId!.Value;
        var stream = rig.Storage.OpenedStreams.Single();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stream.HoldReads(gate);
        Task<StorageChunkResponse>? first = null;
        try
        {
            first = rig.ReadNextAsync(handleId);
            await stream.ReadStarted.WaitAsync(Guard);

            var second = () => rig.ReadNextAsync(handleId);

            (await second.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Busy);
        }
        finally
        {
            gate.TrySetResult();
            if (first is not null)
            {
                await first.WaitAsync(Guard);
            }
        }

        (await first.WaitAsync(Guard)).Data.Should().HaveCount(StorageWireLimits.ChunkBytes);
    }

    [Fact]
    public async Task A_read_that_fails_closes_the_handle_and_disposes_the_stream_before_the_answer()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        rig.Storage.Seed("large", Pattern((2 * StorageWireLimits.ChunkBytes) + 1));
        var handleId = (await rig.ReadOpenAsync("large")).HandleId!.Value;
        var stream = rig.Storage.OpenedStreams.Single();
        stream.FailNextRead(new IOException("disk"));

        var next = () => rig.ReadNextAsync(handleId);

        (await next.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.HostFailed);
        stream.DisposeCalls.Should().Be(1);
        rig.Handles.Count<IAsyncDisposable>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task Cancelling_a_read_closes_the_handle()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        rig.Storage.Seed("large", Pattern((2 * StorageWireLimits.ChunkBytes) + 1));
        var handleId = (await rig.ReadOpenAsync("large")).HandleId!.Value;
        var stream = rig.Storage.OpenedStreams.Single();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stream.HoldReads(gate);
        using var cancel = new CancellationTokenSource();
        try
        {
            var next = rig.CallAsync(
                StorageTargets.ReadNext,
                new StorageHandleRequest(rig.InstanceId, handleId),
                PoolStorageJson.Default.StorageHandleRequest,
                PoolStorageJson.Default.StorageChunkResponse,
                cancel.Token);
            await stream.ReadStarted.WaitAsync(Guard);

            await cancel.CancelAsync();

            await next.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
            await stream.DisposedSignal.WaitAsync(Guard);
            await WaitUntilAsync(() => rig.Handles.Count<IAsyncDisposable>(rig.Binding) == 0);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static void FillHandles(StorageEndpointRig rig)
    {
        for (var index = 0; index < PooledHandleLimits.MaxPerInstance; index++)
        {
            rig.Handles.Open(rig.Binding, new Filler(), closeWhenIdle: false);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var expiry = new CancellationTokenSource(Guard);
        while (!condition())
        {
            await Task.Yield();
            expiry.Token.ThrowIfCancellationRequested();
        }
    }

    private sealed class Filler : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
