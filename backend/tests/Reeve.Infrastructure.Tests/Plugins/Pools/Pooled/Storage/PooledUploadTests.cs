using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Storage;

public sealed class PooledUploadTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static PooledUpload StartedUpload(InMemoryObjectStorage storage, string key, long? sizeHint, PutOptions options)
    {
        var upload = PooledUpload.Create(storage, key, sizeHint, options);
        upload.Start();
        return upload;
    }

    private static byte[] Chunk() => new byte[StorageWireLimits.ChunkBytes];

    [Fact]
    public async Task An_upload_not_started_starts_no_put_until_it_is_started()
    {
        var storage = new InMemoryObjectStorage();
        await using var upload = PooledUpload.Create(storage, "unstarted", null, new PutOptions());

        storage.Puts.Should().BeEmpty();

        upload.Start();
        await upload.WriteAsync(new byte[10], CancellationToken.None);
        await upload.CommitAsync(CancellationToken.None).WaitAsync(Guard);

        storage.Puts.Should().ContainSingle();
        storage.Peek("unstarted").Should().HaveCount(10);
    }

    [Fact]
    public async Task An_upload_disposed_before_it_is_started_never_starts_a_put()
    {
        var storage = new InMemoryObjectStorage();
        var upload = PooledUpload.Create(storage, "removed", null, new PutOptions());

        await upload.DisposeAsync();
        upload.Start();
        var chunk = () => upload.WriteAsync(new byte[10], CancellationToken.None);

        (await chunk.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
        storage.Puts.Should().BeEmpty();
        storage.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task An_upload_started_twice_starts_one_put()
    {
        var storage = new InMemoryObjectStorage();
        await using var upload = PooledUpload.Create(storage, "twice", null, new PutOptions());

        upload.Start();
        upload.Start();
        await upload.CommitAsync(CancellationToken.None).WaitAsync(Guard);

        storage.Puts.Should().ContainSingle();
    }

    [Fact]
    public async Task A_write_past_the_pause_threshold_completes_only_when_the_storage_reads()
    {
        var storage = new InMemoryObjectStorage();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.HoldPutReads(gate);
        await using var upload = StartedUpload(storage, "held", null, new PutOptions());
        try
        {
            var before = (PooledUpload.PipePauseBytes / StorageWireLimits.ChunkBytes) - 1;
            for (var index = 0; index < before; index++)
            {
                var written = upload.WriteAsync(Chunk(), CancellationToken.None);
                written.IsCompleted.Should().BeTrue();
                await written;
            }

            var blocked = upload.WriteAsync(Chunk(), CancellationToken.None);

            blocked.IsCompleted.Should().BeFalse();
            gate.TrySetResult();
            await blocked.WaitAsync(Guard);
            await upload.CommitAsync(CancellationToken.None).WaitAsync(Guard);
            storage.Peek("held").Should().HaveCount((before + 1) * StorageWireLimits.ChunkBytes);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_chunk_after_the_commit_is_refused_handle_unknown()
    {
        var storage = new InMemoryObjectStorage();
        await using var upload = StartedUpload(storage, "done", null, new PutOptions());
        await upload.WriteAsync(new byte[10], CancellationToken.None);
        await upload.CommitAsync(CancellationToken.None);

        var chunk = () => upload.WriteAsync(new byte[10], CancellationToken.None);
        var commit = () => upload.CommitAsync(CancellationToken.None);

        (await chunk.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
        (await commit.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
        storage.Peek("done").Should().HaveCount(10);
    }

    [Fact]
    public async Task A_chunk_while_the_commit_is_running_is_refused_handle_unknown()
    {
        var storage = new InMemoryObjectStorage();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.HoldPutStores(gate);
        await using var upload = StartedUpload(storage, "committing", null, new PutOptions());
        try
        {
            await upload.WriteAsync(new byte[10], CancellationToken.None);
            var commit = upload.CommitAsync(CancellationToken.None);
            await storage.Puts.Single().SourceEnded.WaitAsync(Guard);

            var chunk = () => upload.WriteAsync(new byte[10], CancellationToken.None);

            (await chunk.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HandleCodes.Unknown);
            gate.TrySetResult();
            await commit.WaitAsync(Guard);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task An_abort_after_the_commit_started_does_not_fail_a_put_that_succeeds()
    {
        var storage = new InMemoryObjectStorage();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.HoldPutStores(gate);
        await using var upload = StartedUpload(storage, "survives", null, new PutOptions());
        try
        {
            await upload.WriteAsync(new byte[10], CancellationToken.None);
            var commit = upload.CommitAsync(CancellationToken.None);
            await storage.Puts.Single().SourceEnded.WaitAsync(Guard);

            upload.Abort();
            gate.TrySetResult();

            await commit.WaitAsync(Guard);
            storage.Peek("survives").Should().HaveCount(10);
            storage.Puts.Single().Token.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            gate.TrySetResult();
        }
    }
}
