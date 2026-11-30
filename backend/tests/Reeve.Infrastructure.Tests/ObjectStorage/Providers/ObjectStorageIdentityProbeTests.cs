using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Providers;

public sealed class ObjectStorageIdentityProbeTests
{
    [Fact]
    public async Task Two_backends_over_the_same_store_are_found_to_share_storage_and_the_probe_object_is_removed()
    {
        var store = new ConcurrentDictionary<(string, string), byte[]>();
        var writer = new MapBackend(store);
        var reader = new MapBackend(store);

        var shares = await ObjectStorageIdentityProbe.SharesStorageAsync(writer, reader, CancellationToken.None);

        shares.Should().BeTrue();
        store.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_backends_over_different_stores_do_not_share_storage_and_the_probe_object_is_removed()
    {
        var writerStore = new ConcurrentDictionary<(string, string), byte[]>();
        var readerStore = new ConcurrentDictionary<(string, string), byte[]>();

        var shares = await ObjectStorageIdentityProbe.SharesStorageAsync(
            new MapBackend(writerStore), new MapBackend(readerStore), CancellationToken.None);

        shares.Should().BeFalse();
        writerStore.Should().BeEmpty();
        readerStore.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reader_that_fails_surfaces_the_failure_and_still_removes_the_probe_object()
    {
        var store = new ConcurrentDictionary<(string, string), byte[]>();

        var act = () => ObjectStorageIdentityProbe.SharesStorageAsync(
            new MapBackend(store), new MapBackend(new ConcurrentDictionary<(string, string), byte[]>(), failReads: true), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        store.Should().BeEmpty();
    }

    [Fact]
    public async Task A_writer_that_fails_reports_the_failure()
    {
        var act = () => ObjectStorageIdentityProbe.SharesStorageAsync(
            new MapBackend(new ConcurrentDictionary<(string, string), byte[]>(), failWrites: true),
            new MapBackend(new ConcurrentDictionary<(string, string), byte[]>()),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(ObjectStorageProviderKind.Database, ObjectStorageProviderKind.S3, false)]
    [InlineData(ObjectStorageProviderKind.Filesystem, ObjectStorageProviderKind.Database, false)]
    [InlineData(ObjectStorageProviderKind.Filesystem, ObjectStorageProviderKind.S3, true)]
    [InlineData(ObjectStorageProviderKind.S3, ObjectStorageProviderKind.S3, true)]
    public void Only_providers_outside_the_database_are_probed(ObjectStorageProviderKind first, ObjectStorageProviderKind second, bool probed) =>
        ObjectStorageIdentityProbe.IsProbeable(
            new ObjectStorageProviderDefinition { Name = "a", Kind = first },
            new ObjectStorageProviderDefinition { Name = "b", Kind = second }).Should().Be(probed);

    private sealed class MapBackend(
        ConcurrentDictionary<(string, string), byte[]> store, bool failReads = false, bool failWrites = false) : IObjectStorageBackend
    {
        public string Name => "map";

        public long MaxObjectSizeBytes => long.MaxValue;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
        {
            if (failReads)
            {
                throw new InvalidOperationException("read failed");
            }

            return Task.FromResult<Stream?>(store.TryGetValue((ns, key), out var bytes) ? new MemoryStream(bytes) : null);
        }

        public async Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            if (failWrites)
            {
                throw new InvalidOperationException("write failed");
            }

            using var copy = new MemoryStream();
            await data.CopyToAsync(copy, ct);
            store[(ns, key)] = copy.ToArray();
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) =>
            Task.FromResult(store.TryRemove((ns, key), out _));

        public async IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            foreach (var entry in store)
            {
                yield return (entry.Key.Item1, entry.Key.Item2, entry.Value.Length, false);
            }
        }
    }
}
