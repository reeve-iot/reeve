using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class MigrationWriteLockTests
{
    private static (NamespacedObjectStorage Store, InMemoryObjectStorageBackend Backend, TestObjectStorageHelpers.FixedBackendGate Gate) CreateSut()
    {
        var encryptor = new ObjectStorageEncryptor(new EphemeralDataProtectionProvider());
        var backend = new InMemoryObjectStorageBackend(encryptor);
        var gate = new TestObjectStorageHelpers.FixedBackendGate(backend);
        var store = new NamespacedObjectStorage(gate, "test-plugin");
        return (store, backend, gate);
    }

    [Fact]
    public async Task Reads_succeed_during_active_migration()
    {
        var (store, _, gate) = CreateSut();
        var payload = Encoding.UTF8.GetBytes("hello");
        await store.PutBytesAsync("k1", payload);

        gate.MigrationActive = true;

        (await store.GetBytesAsync("k1")).Should().Equal(payload);
        (await store.ExistsAsync("k1")).Should().BeTrue();
        (await store.GetMetadataAsync("k1")).Should().NotBeNull();
        await using (var stream = await store.OpenReadAsync("k1"))
        {
            stream.Should().NotBeNull();
        }

        var keys = new List<string>();
        await foreach (var key in store.ListKeysAsync())
        {
            keys.Add(key);
        }

        keys.Should().Equal("k1");
    }

    [Fact]
    public async Task PutBytes_is_refused_during_active_migration()
    {
        var (store, backend, gate) = CreateSut();
        gate.MigrationActive = true;

        var act = async () => await store.PutBytesAsync("k1", Encoding.UTF8.GetBytes("x"));

        await act.Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        (await backend.GetMetadataAsync("test-plugin", "k1", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task PutStream_is_refused_during_active_migration()
    {
        var (store, backend, gate) = CreateSut();
        gate.MigrationActive = true;

        using var src = new MemoryStream(new byte[] { 1, 2, 3 }, writable: false);
        var act = async () => await store.PutStreamAsync("k1", src, sizeHint: 3);

        await act.Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        (await backend.GetMetadataAsync("test-plugin", "k1", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Delete_is_refused_during_active_migration()
    {
        var (store, backend, gate) = CreateSut();
        await store.PutBytesAsync("k1", Encoding.UTF8.GetBytes("x"));
        gate.MigrationActive = true;

        var act = async () => await store.DeleteAsync("k1");

        await act.Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        (await backend.GetMetadataAsync("test-plugin", "k1", CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Writes_succeed_when_no_migration_runs()
    {
        var (store, backend, _) = CreateSut();

        await store.PutBytesAsync("k1", Encoding.UTF8.GetBytes("x"));

        (await backend.GetMetadataAsync("test-plugin", "k1", CancellationToken.None)).Should().NotBeNull();
    }
}
