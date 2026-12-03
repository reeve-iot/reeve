using AwesomeAssertions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Storage;
using Xunit;

namespace Reeve.PluginHost.Tests.Storage;

public sealed class PoolStorageFaultsTests
{
    private static PoolObjectStorage StorageOver(ScriptedStorageCaller caller) =>
        new(Guid.NewGuid(), new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), caller), TimeProvider.System);

    [Fact]
    public async Task A_migration_in_progress_keeps_its_message_and_type()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.Exists, new PoolCallException(StorageFaultCodes.MigrationInProgress, "Writes are blocked."));

        var failure = await Assert.ThrowsAsync<ObjectStorageMigrationInProgressException>(() => StorageOver(caller).ExistsAsync("k"));

        failure.Message.Should().Be("Writes are blocked.");
    }

    [Fact]
    public async Task An_unavailable_backend_keeps_its_message_and_type_and_carries_the_call_failure_inside()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.Delete, new PoolCallException(StorageFaultCodes.Unavailable, "The store is down."));

        var failure = await Assert.ThrowsAsync<ObjectStorageUnavailableException>(() => StorageOver(caller).DeleteAsync("k"));

        failure.Message.Should().Be("The store is down.");
        failure.InnerException.Should().BeOfType<HostCallFailedException>();
    }

    [Fact]
    public async Task A_reached_upload_limit_is_an_io_exception_from_storage()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.WriteOpen, HostLimitRefusal.Reached(HostLimitResources.Uploads, 4));

        var failure = await Assert.ThrowsAsync<IOException>(() => StorageOver(caller).PutStreamAsync("k", new MemoryStream([1, 2, 3])));

        failure.Message.Should().Contain(HostLimitResources.Uploads).And.Contain("4");
        failure.InnerException.Should().BeAssignableTo<InvalidOperationException>();
    }

    [Fact]
    public async Task A_reached_replica_upload_limit_is_an_io_exception_naming_the_resource_and_the_limit()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.WriteOpen, HostLimitRefusal.Reached(HostLimitResources.ReplicaUploads, 16));

        var failure = await Assert.ThrowsAsync<IOException>(() => StorageOver(caller).PutStreamAsync("k", new MemoryStream([1, 2, 3])));

        failure.Message.Should().Contain(HostLimitResources.ReplicaUploads).And.Contain("16");
        failure.InnerException.Should().BeAssignableTo<InvalidOperationException>()
            .Which.Message.Should().Contain(HostLimitResources.ReplicaUploads).And.Contain("16");
    }

    [Fact]
    public async Task A_reached_handle_limit_is_an_io_exception_from_a_read()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ReadOpen, HostLimitRefusal.Reached(HostLimitResources.Handles, 64));

        var failure = await Assert.ThrowsAsync<IOException>(() => StorageOver(caller).GetBytesAsync("k"));

        failure.Message.Should().Contain(HostLimitResources.Handles).And.Contain("64");
    }

    [Fact]
    public async Task A_busy_handle_is_an_invalid_operation()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ListOpen, new PoolCallException(HandleCodes.Busy, "The handle is in use by another call."));

        var enumerate = async () =>
        {
            await foreach (var _ in StorageOver(caller).ListKeysAsync())
            {
            }
        };

        await enumerate.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_failed_listing_page_is_mapped_and_sends_no_close()
    {
        var caller = new ScriptedStorageCaller();
        var handle = Guid.NewGuid();
        caller.Script(StorageTargets.ListOpen, new StorageListResponse(handle, ["a"], false));
        caller.Script(StorageTargets.ListNext, new PoolCallException(HandleCodes.Unknown, "The instance holds no such handle."));

        var keys = new List<string>();
        var enumerate = async () =>
        {
            await foreach (var key in StorageOver(caller).ListKeysAsync())
            {
                keys.Add(key);
            }
        };

        (await enumerate.Should().ThrowAsync<IOException>()).Which.Message.Should().Be(PoolStorageFaults.ClosedStreamMessage);
        keys.Should().Equal("a");
        caller.CountOf(StorageTargets.Close).Should().Be(0);
    }

    [Fact]
    public async Task Metadata_travels_back_as_the_sdk_record()
    {
        var caller = new ScriptedStorageCaller();
        var created = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var updated = created.AddHours(1);
        caller.Script(StorageTargets.Metadata, new StorageMetadataResponse(new StorageMetadataWire("k", 12, created, updated)), new StorageMetadataResponse(null));
        var storage = StorageOver(caller);

        (await storage.GetMetadataAsync("k")).Should().Be(new ObjectMetadata("k", 12, created, updated));
        (await storage.GetMetadataAsync("k")).Should().BeNull();
    }

    [Fact]
    public async Task A_listing_page_that_fails_for_another_reason_closes_the_handle()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ListOpen, new StorageListResponse(Guid.NewGuid(), ["a"], false));
        caller.Script(StorageTargets.ListNext, new PoolCallException("boom", "The host failed."));
        caller.Script(StorageTargets.Close, new PoolEmpty());

        var enumerate = async () =>
        {
            await foreach (var _ in StorageOver(caller).ListKeysAsync())
            {
            }
        };

        await enumerate.Should().ThrowAsync<HostCallFailedException>();
        await caller.CloseSeen.WaitAsync(TimeSpan.FromSeconds(30));
        caller.CountOf(StorageTargets.Close).Should().Be(1);
    }

    [Fact]
    public async Task A_cancelled_read_of_a_whole_object_closes_the_handle()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ReadOpen, new StorageReadOpenResponse(true, Guid.NewGuid(), 600_000, new byte[10], false));
        caller.Script(StorageTargets.ReadNext, new OperationCanceledException());
        caller.Script(StorageTargets.Close, new PoolEmpty());

        var read = () => StorageOver(caller).GetBytesAsync("k");

        await Assert.ThrowsAsync<OperationCanceledException>(read);
        await caller.CloseSeen.WaitAsync(TimeSpan.FromSeconds(30));
        caller.CountOf(StorageTargets.Close).Should().Be(1);
    }

    [Fact]
    public async Task An_object_longer_than_an_array_closes_the_handle_and_is_refused()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ReadOpen, new StorageReadOpenResponse(true, Guid.NewGuid(), (long)Array.MaxLength + 1, new byte[10], false));
        caller.Script(StorageTargets.Close, new PoolEmpty());

        var read = () => StorageOver(caller).GetBytesAsync("k");

        await Assert.ThrowsAsync<IOException>(read);
        await caller.CloseSeen.WaitAsync(TimeSpan.FromSeconds(30));
        caller.CountOf(StorageTargets.ReadNext).Should().Be(0);
    }

    public static TheoryData<string> NullArgumentMembers => ["exists", "metadata", "delete", "get", "open", "put", "putstream-key", "putstream-source"];

    [Theory]
    [MemberData(nameof(NullArgumentMembers))]
    public async Task A_null_argument_is_refused_before_any_call(string member)
    {
        var caller = new ScriptedStorageCaller();
        var storage = StorageOver(caller);
        Func<Task> act = member switch
        {
            "exists" => () => storage.ExistsAsync(null!),
            "metadata" => () => storage.GetMetadataAsync(null!),
            "delete" => () => storage.DeleteAsync(null!),
            "get" => () => storage.GetBytesAsync(null!),
            "open" => () => storage.OpenReadAsync(null!),
            "put" => () => storage.PutBytesAsync(null!, new byte[] { 1 }),
            "putstream-key" => () => storage.PutStreamAsync(null!, new MemoryStream()),
            _ => () => storage.PutStreamAsync("k", null!),
        };

        await Assert.ThrowsAnyAsync<ArgumentException>(act);
        caller.Targets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_chunk_call_surfaces_as_its_sdk_exception_and_closes_the_upload()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.WriteOpen, new StorageWriteOpenResponse(Guid.NewGuid()));
        caller.Script(StorageTargets.WriteChunk, new PoolCallException(StorageFaultCodes.Unavailable, "The store is down."));
        caller.Script(StorageTargets.Close, new PoolEmpty());

        var put = () => StorageOver(caller).PutStreamAsync("k", new MemoryStream(new byte[100]));

        await Assert.ThrowsAsync<ObjectStorageUnavailableException>(put);
        await caller.CloseSeen.WaitAsync(TimeSpan.FromSeconds(30));
        caller.CountOf(StorageTargets.WriteCommit).Should().Be(0);
    }

    [Fact]
    public async Task Cancelling_while_a_chunk_is_in_flight_throws_the_callers_cancellation_and_closes_the_upload()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.WriteOpen, new StorageWriteOpenResponse(Guid.NewGuid()));
        caller.Script(StorageTargets.WriteChunk, new TaskCompletionSource<PoolEmpty>());
        caller.Script(StorageTargets.Close, new PoolEmpty());
        using var cancel = new CancellationTokenSource();

        var put = StorageOver(caller).PutStreamAsync("k", new MemoryStream(new byte[100]), ct: cancel.Token);
        await caller.WaitForCallAsync(StorageTargets.WriteChunk);
        await cancel.CancelAsync();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => put);
        failure.CancellationToken.Should().Be(cancel.Token);
        await caller.CloseSeen.WaitAsync(TimeSpan.FromSeconds(30));
        caller.CountOf(StorageTargets.WriteCommit).Should().Be(0);
    }
}
