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
        new(Guid.NewGuid(), new HostCalls(Guid.NewGuid(), caller));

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
    public async Task Too_many_handles_is_an_io_exception_with_the_hosts_message()
    {
        var caller = new ScriptedStorageCaller();
        caller.Script(StorageTargets.ReadOpen, new PoolCallException(HandleCodes.Limit, "The instance has too many uploads open."));

        var failure = await Assert.ThrowsAsync<IOException>(() => StorageOver(caller).GetBytesAsync("k"));

        failure.Message.Should().Be("The instance has too many uploads open.");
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
}
