using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Storage;

public sealed class StorageWriteEndpointsTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static readonly int ChunksBeforeBackPressure = (PooledUpload.PipePauseBytes / StorageWireLimits.ChunkBytes) - 1;

    private static byte[] Pattern(int length, int seed = 0) =>
        Enumerable.Range(0, length).Select(index => (byte)(((index + seed) * 31) + 7)).ToArray();

    [Fact]
    public async Task A_small_object_is_stored_in_one_call_with_its_sensitive_flag()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var data = Pattern(1000);

        await rig.PutAsync("small", data, sensitive: true);
        await rig.PutAsync("plain", data);

        rig.Storage.Peek("small").Should().Equal(data);
        rig.Storage.SensitiveOf("small").Should().BeTrue();
        rig.Storage.SensitiveOf("plain").Should().BeFalse();
    }

    [Fact]
    public async Task Chunks_then_a_commit_store_the_object_intact()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var chunks = new[] { Pattern(StorageWireLimits.ChunkBytes, 1), Pattern(StorageWireLimits.ChunkBytes, 2), Pattern(1000, 3) };
        var handleId = (await rig.WriteOpenAsync("big", sensitive: true)).HandleId;

        foreach (var chunk in chunks)
        {
            await rig.WriteChunkAsync(handleId, chunk);
        }

        rig.Storage.Keys.Should().BeEmpty();
        await rig.WriteCommitAsync(handleId);

        var expected = chunks.SelectMany(chunk => chunk).ToArray();
        SHA256.HashData(rig.Storage.Peek("big")!).Should().Equal(SHA256.HashData(expected));
        rig.Storage.SensitiveOf("big").Should().BeTrue();
        rig.Storage.Puts.Single().Token.IsCancellationRequested.Should().BeFalse();
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
        var again = () => rig.WriteCommitAsync(handleId);
        (await again.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task A_chunk_is_answered_only_when_the_storage_has_taken_the_bytes()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Storage.HoldPutReads(gate);
        try
        {
            var handleId = (await rig.WriteOpenAsync("held")).HandleId;
            await rig.Storage.Puts.Single().ReadHeld.WaitAsync(Guard);
            for (var index = 0; index < ChunksBeforeBackPressure; index++)
            {
                await rig.WriteChunkAsync(handleId, Pattern(StorageWireLimits.ChunkBytes, index)).WaitAsync(Guard);
            }

            var blocked = rig.WriteChunkAsync(handleId, Pattern(StorageWireLimits.ChunkBytes, 99));
            await WaitUntilInUseAsync(rig, handleId);

            blocked.IsCompleted.Should().BeFalse();

            gate.TrySetResult();
            await blocked.WaitAsync(Guard);
            await rig.WriteCommitAsync(handleId).WaitAsync(Guard);
            rig.Storage.Peek("held").Should().HaveCount((ChunksBeforeBackPressure + 1) * StorageWireLimits.ChunkBytes);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task An_upload_that_is_never_committed_stores_nothing()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var handleId = (await rig.WriteOpenAsync("idle")).HandleId;
        await rig.WriteChunkAsync(handleId, Pattern(1000));
        var put = rig.Storage.Puts.Single();

        rig.Clock.Advance(PooledHandleLimits.IdleTimeout);

        await put.Ended.WaitAsync(Guard);
        put.Token.IsCancellationRequested.Should().BeTrue();
        rig.Storage.Keys.Should().BeEmpty();
        var late = () => rig.WriteChunkAsync(handleId, Pattern(10));
        (await late.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task Closing_an_upload_stores_nothing()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var handleId = (await rig.WriteOpenAsync("closed")).HandleId;
        await rig.WriteChunkAsync(handleId, Pattern(1000));
        var put = rig.Storage.Puts.Single();

        await rig.CloseAsync(handleId);

        put.Ended.IsCompleted.Should().BeTrue();
        put.Token.IsCancellationRequested.Should().BeTrue();
        rig.Storage.Keys.Should().BeEmpty();
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task Unbinding_the_instance_in_the_middle_of_an_upload_stores_nothing()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var handleId = (await rig.WriteOpenAsync("unbound")).HandleId;
        await rig.WriteChunkAsync(handleId, Pattern(1000));
        var put = rig.Storage.Puts.Single();

        rig.Instances.Unbind(rig.Binding);

        await put.Ended.WaitAsync(Guard);
        put.Token.IsCancellationRequested.Should().BeTrue();
        rig.Storage.Keys.Should().BeEmpty();
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task Unbinding_the_instance_releases_a_chunk_blocked_on_back_pressure()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Storage.HoldPutReads(gate);
        try
        {
            var (_, blocked) = await BlockAChunkAsync(rig, "unbound-blocked");
            var put = rig.Storage.Puts.Single();

            rig.Instances.Unbind(rig.Binding);

            (await blocked.Invoking(task => task.WaitAsync(Guard)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
            await put.Ended.WaitAsync(Guard);
            put.Token.IsCancellationRequested.Should().BeTrue();
            rig.Storage.Keys.Should().BeEmpty();
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task Closing_an_upload_releases_a_chunk_blocked_on_back_pressure()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Storage.HoldPutReads(gate);
        try
        {
            var (handleId, blocked) = await BlockAChunkAsync(rig, "closed-blocked");
            var put = rig.Storage.Puts.Single();

            await rig.CloseAsync(handleId);

            (await blocked.Invoking(task => task.WaitAsync(Guard)).Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
            await put.Ended.WaitAsync(Guard);
            put.Token.IsCancellationRequested.Should().BeTrue();
            rig.Storage.Keys.Should().BeEmpty();
            rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task Cancelling_a_chunk_blocked_on_back_pressure_closes_the_upload()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Storage.HoldPutReads(gate);
        using var cancel = new CancellationTokenSource();
        try
        {
            var handleId = (await rig.WriteOpenAsync("cancelled")).HandleId;
            await rig.Storage.Puts.Single().ReadHeld.WaitAsync(Guard);
            for (var index = 0; index < ChunksBeforeBackPressure; index++)
            {
                await rig.WriteChunkAsync(handleId, Pattern(StorageWireLimits.ChunkBytes, index)).WaitAsync(Guard);
            }

            var blocked = rig.WriteChunkAsync(handleId, Pattern(StorageWireLimits.ChunkBytes), cancellationToken: cancel.Token);
            await WaitUntilInUseAsync(rig, handleId);

            await cancel.CancelAsync();

            await blocked.Invoking(task => task.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
            var put = rig.Storage.Puts.Single();
            await put.Ended.WaitAsync(Guard);
            put.Token.IsCancellationRequested.Should().BeTrue();
            rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
            rig.Storage.Keys.Should().BeEmpty();
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task Cancelling_a_commit_closes_the_upload_and_cancels_the_put()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Storage.HoldPutStores(gate);
        using var cancel = new CancellationTokenSource();
        try
        {
            var handleId = (await rig.WriteOpenAsync("commit-cancelled")).HandleId;
            var put = rig.Storage.Puts.Single();
            await rig.WriteChunkAsync(handleId, Pattern(1000)).WaitAsync(Guard);

            var commit = rig.WriteCommitAsync(handleId, cancellationToken: cancel.Token);
            await put.SourceEnded.WaitAsync(Guard);
            await cancel.CancelAsync();

            await commit.Invoking(task => task.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
            await put.Ended.WaitAsync(Guard);
            put.Token.IsCancellationRequested.Should().BeTrue();
            rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task The_fifth_concurrent_upload_is_refused_before_any_put_is_started()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var handles = new List<Guid>();
        for (var index = 0; index < PooledHandleLimits.MaxUploadsPerInstance; index++)
        {
            handles.Add((await rig.WriteOpenAsync($"u{index}")).HandleId);
        }

        var fifth = () => rig.WriteOpenAsync("u-fifth");

        var refusal = (await fifth.Should().ThrowAsync<PoolCallException>()).Which;
        refusal.Code.Should().Be(HostFaultCodes.LimitReached);
        refusal.Data[HostFaultData.Resource].Should().Be(HostLimitResources.Uploads);
        refusal.Data[HostFaultData.Limit].Should().Be("4");
        rig.Storage.Puts.Should().NotContain(put => put.Key == "u-fifth");
        rig.Storage.Puts.Should().HaveCount(PooledHandleLimits.MaxUploadsPerInstance);
        rig.Storage.Keys.Should().BeEmpty();
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(PooledHandleLimits.MaxUploadsPerInstance);

        await rig.WriteChunkAsync(handles[0], Pattern(10));
        await rig.WriteCommitAsync(handles[0]);
        var later = await rig.WriteOpenAsync("u-later");
        await rig.WriteCommitAsync(later.HandleId);

        rig.Storage.Keys.Should().BeEquivalentTo(["u0", "u-later"]);
    }

    [Fact]
    public async Task An_upload_fed_one_chunk_before_each_idle_timeout_ends_at_its_lifetime()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var handleId = (await rig.WriteOpenAsync("lifetime")).HandleId;
        var put = rig.Storage.Puts.Single();
        var feedInterval = PooledHandleLimits.IdleTimeout / 2;
        var chunksBeforeTheEnd = (int)(PooledHandleLimits.UploadLifetime / feedInterval) - 1;

        for (var index = 0; index < chunksBeforeTheEnd; index++)
        {
            rig.Clock.Advance(feedInterval);
            await rig.WriteChunkAsync(handleId, Pattern(10, index)).WaitAsync(Guard);
        }

        put.Token.IsCancellationRequested.Should().BeFalse();
        rig.Clock.Advance(feedInterval);

        await put.Ended.WaitAsync(Guard);
        put.Token.IsCancellationRequested.Should().BeTrue();
        var late = () => rig.WriteChunkAsync(handleId, Pattern(10));
        (await late.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
        rig.Storage.Keys.Should().BeEmpty();
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task The_seventeenth_upload_of_a_replica_is_refused_and_one_closing_frees_a_place()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var instances = new List<PooledBinding> { rig.Binding };
        while (instances.Count < PooledHandleLimits.MaxUploadsPerReplica / PooledHandleLimits.MaxUploadsPerInstance)
        {
            instances.Add(rig.BindInstance(rig.Storage));
        }

        var opened = new List<(Guid InstanceId, Guid HandleId)>();
        foreach (var instance in instances)
        {
            for (var index = 0; index < PooledHandleLimits.MaxUploadsPerInstance; index++)
            {
                opened.Add((instance.InstanceId, (await rig.WriteOpenAsync($"u{opened.Count}", instanceId: instance.InstanceId)).HandleId));
            }
        }

        var other = rig.BindInstance(rig.Storage);
        var seventeenth = () => rig.WriteOpenAsync("u-surplus", instanceId: other.InstanceId);

        var refusal = (await seventeenth.Should().ThrowAsync<PoolCallException>()).Which;
        refusal.Code.Should().Be(HostFaultCodes.LimitReached);
        refusal.Data[HostFaultData.Resource].Should().Be(HostLimitResources.ReplicaUploads);
        refusal.Data[HostFaultData.Limit].Should().Be("16");
        rig.Storage.Puts.Should().NotContain(put => put.Key == "u-surplus");
        rig.Storage.Puts.Should().HaveCount(PooledHandleLimits.MaxUploadsPerReplica);

        await rig.CloseAsync(opened[0].HandleId, opened[0].InstanceId);
        var later = await rig.WriteOpenAsync("u-later", instanceId: other.InstanceId);
        await rig.WriteCommitAsync(later.HandleId, other.InstanceId);

        rig.Storage.Keys.Should().BeEquivalentTo(["u-later"]);
    }

    [Fact]
    public async Task Unbinding_an_instance_returns_its_uploads_to_the_replica_budget()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var instances = new List<PooledBinding> { rig.Binding };
        while (instances.Count < PooledHandleLimits.MaxUploadsPerReplica / PooledHandleLimits.MaxUploadsPerInstance)
        {
            instances.Add(rig.BindInstance(rig.Storage));
        }

        var count = 0;
        foreach (var instance in instances)
        {
            for (var index = 0; index < PooledHandleLimits.MaxUploadsPerInstance; index++)
            {
                await rig.WriteOpenAsync($"u{count++}", instanceId: instance.InstanceId);
            }
        }

        rig.Instances.Unbind(instances[0]);
        var other = rig.BindInstance(rig.Storage);
        var unboundKeys = Enumerable.Range(0, PooledHandleLimits.MaxUploadsPerInstance).Select(index => $"u{index}").ToList();
        var unboundPuts = rig.Storage.Puts.Where(put => unboundKeys.Contains(put.Key)).ToList();
        unboundPuts.Should().HaveCount(unboundKeys.Count);
        await Task.WhenAll(unboundPuts.Select(put => put.Ended)).WaitAsync(Guard);

        for (var index = 0; index < PooledHandleLimits.MaxUploadsPerInstance; index++)
        {
            await OpenWhenAPlaceIsFreeAsync(rig, $"r{index}", other.InstanceId);
        }

        var another = rig.BindInstance(rig.Storage);
        var surplus = () => rig.WriteOpenAsync("r-surplus", instanceId: another.InstanceId);
        var refusal = (await surplus.Should().ThrowAsync<PoolCallException>()).Which;
        refusal.Code.Should().Be(HostFaultCodes.LimitReached);
        refusal.Data[HostFaultData.Resource].Should().Be(HostLimitResources.ReplicaUploads);
        refusal.Data[HostFaultData.Limit].Should().Be("16");
    }

    [Fact]
    public async Task A_size_hint_over_the_cap_is_refused_before_a_put_is_started()
    {
        await using var rig = await StorageEndpointRig.StartAsync(maxObjectSizeBytes: 100);

        var open = () => rig.WriteOpenAsync("over", sizeHint: 101);

        (await open.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        rig.Storage.Puts.Should().BeEmpty();
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
    }

    [Fact]
    public async Task A_put_that_fails_late_fails_the_next_chunk_with_its_own_code()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Storage.HoldPutReads(gate);
        try
        {
            var handleId = (await rig.WriteOpenAsync("late")).HandleId;
            var put = rig.Storage.Puts.Single();
            await put.ReadHeld.WaitAsync(Guard);
            await rig.WriteChunkAsync(handleId, Pattern(1000)).WaitAsync(Guard);
            rig.Storage.FailNextPutRead(new ObjectStorageUnavailableException("backend is down", new IOException("inner detail")));
            gate.TrySetResult();
            await put.Ended.WaitAsync(Guard);

            var chunk = () => rig.WriteChunkAsync(handleId, Pattern(10));

            var failure = (await chunk.Should().ThrowAsync<PoolCallException>()).Which;
            failure.Code.Should().Be(StorageFaultCodes.Unavailable);
            failure.Message.Should().Be("backend is down");
            rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
            rig.Storage.Keys.Should().BeEmpty();
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task An_upload_over_the_cap_fails_and_stores_nothing()
    {
        await using var rig = await StorageEndpointRig.StartAsync(maxObjectSizeBytes: 100);
        var handleId = (await rig.WriteOpenAsync("over")).HandleId;

        PoolCallException? failure = null;
        try
        {
            await rig.WriteChunkAsync(handleId, Pattern(300));
            await rig.WriteCommitAsync(handleId);
        }
        catch (PoolCallException exception)
        {
            failure = exception;
        }

        failure.Should().NotBeNull();
        failure!.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        rig.Storage.Keys.Should().BeEmpty();
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
        await rig.Storage.Puts.Single().Ended.WaitAsync(Guard);
    }

    [Fact]
    public async Task A_put_that_fails_at_once_fails_the_first_chunk()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var handleId = (await rig.WriteOpenAsync("not a valid key!")).HandleId;

        var chunk = () => rig.WriteChunkAsync(handleId, Pattern(10));

        (await chunk.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
        var next = () => rig.WriteChunkAsync(handleId, Pattern(10));
        (await next.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task A_commit_answers_the_storages_failure()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Storage.HoldPutReads(gate);
        try
        {
            var handleId = (await rig.WriteOpenAsync("failing")).HandleId;
            await rig.Storage.Puts.Single().ReadHeld.WaitAsync(Guard);
            await rig.WriteChunkAsync(handleId, Pattern(1000)).WaitAsync(Guard);
            rig.Storage.FailNext(new ObjectStorageUnavailableException("backend is down", new IOException("inner detail")));
            gate.TrySetResult();

            var commit = () => rig.WriteCommitAsync(handleId);

            var failure = (await commit.Should().ThrowAsync<PoolCallException>()).Which;
            failure.Code.Should().Be(StorageFaultCodes.Unavailable);
            failure.Message.Should().Be("backend is down");
            rig.Storage.Keys.Should().BeEmpty();
            rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(0);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_chunk_over_the_chunk_size_is_refused_before_the_storage_is_touched()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var handleId = (await rig.WriteOpenAsync("oversized")).HandleId;
        var chunk = () => rig.WriteChunkAsync(handleId, new byte[StorageWireLimits.ChunkBytes + 1]);
        var put = () => rig.PutAsync("oversized-put", new byte[StorageWireLimits.ChunkBytes + 1]);

        (await chunk.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        (await put.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);

        rig.Storage.Puts.Should().HaveCount(1);
        rig.Handles.Count<PooledUpload>(rig.Binding).Should().Be(1);
        await rig.WriteChunkAsync(handleId, Pattern(10));
        await rig.WriteCommitAsync(handleId);
        rig.Storage.Peek("oversized").Should().Equal(Pattern(10));
        rig.Storage.Peek("oversized-put").Should().BeNull();
    }

    [Fact]
    public async Task An_open_refused_at_the_handle_limit_starts_no_put()
    {
        await using var rig = await StorageEndpointRig.StartAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Storage.HoldPutReads(gate);
        try
        {
            for (var index = 0; index < PooledHandleLimits.MaxPerInstance; index++)
            {
                rig.Handles.Open(rig.Binding, new Filler(), closeWhenIdle: false);
            }

            var open = () => rig.WriteOpenAsync("refused");

            var refusal = (await open.Should().ThrowAsync<PoolCallException>()).Which;
            refusal.Code.Should().Be(HostFaultCodes.LimitReached);
            refusal.Data[HostFaultData.Resource].Should().Be(HostLimitResources.Handles);
            refusal.Data[HostFaultData.Limit].Should().Be("64");
            rig.Storage.Puts.Should().BeEmpty();
            rig.Storage.Keys.Should().BeEmpty();
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task An_aborted_upload_leaves_no_object_on_the_filesystem_backend()
    {
        var root = Path.Combine(Path.GetTempPath(), "pool-upload-fs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var backend = new FilesystemObjectStorageBackend(
                new FilesystemBackendConfigReader(root),
                new ObjectStorageEncryptor(new EphemeralDataProtectionProvider()),
                BackendCapReader.CreateForTests(),
                NullLogger<FilesystemObjectStorageBackend>.Instance);
            var storage = new NamespacedObjectStorage(new TestObjectStorageHelpers.FixedBackendGate(backend), "pool-test");
            await using var rig = await StorageEndpointRig.StartAsync();
            var binding = rig.BindInstance(storage);

            var kept = (await rig.WriteOpenAsync("kept", instanceId: binding.InstanceId)).HandleId;
            await rig.WriteChunkAsync(kept, Pattern(StorageWireLimits.ChunkBytes), binding.InstanceId);
            await rig.WriteCommitAsync(kept, binding.InstanceId);
            var aborted = (await rig.WriteOpenAsync("aborted", instanceId: binding.InstanceId)).HandleId;
            await rig.WriteChunkAsync(aborted, Pattern(StorageWireLimits.ChunkBytes), binding.InstanceId);
            await rig.WriteChunkAsync(aborted, Pattern(StorageWireLimits.ChunkBytes, 5), binding.InstanceId);

            await rig.CloseAsync(aborted, binding.InstanceId);

            var (keptPayload, keptSidecar) = backend.BuildPaths("pool-test", "kept");
            var (abortedPayload, abortedSidecar) = backend.BuildPaths("pool-test", "aborted");
            File.Exists(keptPayload).Should().BeTrue();
            File.Exists(keptSidecar).Should().BeTrue();
            File.Exists(abortedPayload).Should().BeFalse();
            File.Exists(abortedSidecar).Should().BeFalse();
            Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Should().BeEquivalentTo([keptPayload, keptSidecar]);
            (await storage.ExistsAsync("aborted")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(Guid HandleId, Task<PoolEmpty> Blocked)> BlockAChunkAsync(StorageEndpointRig rig, string key)
    {
        var handleId = (await rig.WriteOpenAsync(key)).HandleId;
        await rig.Storage.Puts.Single().ReadHeld.WaitAsync(Guard);
        for (var index = 0; index < ChunksBeforeBackPressure; index++)
        {
            await rig.WriteChunkAsync(handleId, Pattern(StorageWireLimits.ChunkBytes, index)).WaitAsync(Guard);
        }

        var blocked = rig.WriteChunkAsync(handleId, Pattern(StorageWireLimits.ChunkBytes, 99));
        await WaitUntilInUseAsync(rig, handleId);
        blocked.IsCompleted.Should().BeFalse();
        return (handleId, blocked);
    }

    private static async Task OpenWhenAPlaceIsFreeAsync(StorageEndpointRig rig, string key, Guid instanceId)
    {
        using var expiry = new CancellationTokenSource(Guard);
        while (true)
        {
            try
            {
                await rig.WriteOpenAsync(key, instanceId: instanceId);
                return;
            }
            catch (PoolCallException exception) when (exception.Code == HostFaultCodes.LimitReached)
            {
                await Task.Yield();
                expiry.Token.ThrowIfCancellationRequested();
            }
        }
    }

    private static async Task WaitUntilInUseAsync(StorageEndpointRig rig, Guid handleId)
    {
        using var expiry = new CancellationTokenSource(Guard);
        while (!rig.Handles.IsInUse(rig.Binding, handleId))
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
