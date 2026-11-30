using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginArtifactStoreTests
{
    private const string Digest = "27cbcaa04a6ca9a0af553eff14a3f20089c819628732bf567b363b7a84c9c7de";

    private const string OtherDigest = "3f2a1b4c5d6e7f80912a3b4c5d6e7f80912a3b4c5d6e7f80912a3b4c5d6e7f80";

    private static readonly byte[] Artifact = [0x1f, 0x8b, 0x08, 0x00, 0x42, 0x13];

    [Fact]
    public void Every_spelling_of_one_digest_produces_the_same_key()
    {
        PluginArtifactStore.KeyFor(Digest).Should().Be("sha256/" + Digest);
        PluginArtifactStore.KeyFor("sha256:" + Digest).Should().Be("sha256/" + Digest);
        PluginArtifactStore.KeyFor(Digest.ToUpperInvariant()).Should().Be("sha256/" + Digest);
        PluginArtifactStore.KeyFor("SHA256:" + Digest.ToUpperInvariant()).Should().Be("sha256/" + Digest);
    }

    [Fact]
    public async Task A_put_under_a_prefixed_digest_is_read_back_under_the_bare_digest()
    {
        var storage = new FakeObjectStorage();
        var store = new PluginArtifactStore(storage);

        await store.PutAsync("sha256:" + Digest, Artifact, CancellationToken.None);
        var read = await store.GetAsync(Digest, CancellationToken.None);

        read.Should().Equal(Artifact, "the two spellings name the same artifact");
        storage.PutKeys.Should().ContainSingle("one digest addresses one object, whichever form it arrives in");
    }

    [Fact]
    public async Task A_put_under_a_bare_digest_is_deleted_under_the_prefixed_digest()
    {
        var storage = new FakeObjectStorage();
        var store = new PluginArtifactStore(storage);
        await store.PutAsync(Digest, Artifact, CancellationToken.None);

        var deleted = await store.DeleteAsync("sha256:" + Digest, CancellationToken.None);

        deleted.Should().BeTrue("the prefixed form must resolve to the object the bare form wrote");
        (await store.GetAsync(Digest, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task An_upper_cased_digest_addresses_the_same_object_as_its_lower_cased_spelling()
    {
        var storage = new FakeObjectStorage();
        var store = new PluginArtifactStore(storage);

        await store.PutAsync(Digest.ToUpperInvariant(), Artifact, CancellationToken.None);
        var read = await store.GetAsync(Digest, CancellationToken.None);

        read.Should().Equal(Artifact, "hex case does not change which artifact a digest names");
        storage.PutKeys.Should().ContainSingle("two keys for one artifact would defeat the deduplication");
    }

    [Fact]
    public async Task A_put_over_the_backend_cap_is_refused_before_any_write_is_attempted()
    {
        var storage = new FakeObjectStorage { Limits = new ObjectStorageLimits(Artifact.Length - 1) };
        var store = new PluginArtifactStore(storage);

        var act = async () => await store.PutAsync(Digest, Artifact, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginArtifactTooLargeException>()).Which;
        thrown.SizeBytes.Should().Be(Artifact.Length);
        thrown.MaxObjectSizeBytes.Should().Be(Artifact.Length - 1);
        thrown.Message.Should().Contain(Artifact.Length.ToString())
            .And.Contain((Artifact.Length - 1).ToString(), "an operator can only act on a message naming both numbers");
        storage.PutKeys.Should().BeEmpty("the refusal must precede the write, not follow a partial one");
    }

    [Fact]
    public async Task The_cap_is_read_from_the_backend_on_every_write()
    {
        var storage = new FakeObjectStorage { Limits = new ObjectStorageLimits(1024) };
        var store = new PluginArtifactStore(storage);
        await store.PutAsync(Digest, Artifact, CancellationToken.None);

        storage.Limits = new ObjectStorageLimits(Artifact.Length - 1);
        var act = async () => await store.PutAsync(Digest, Artifact, CancellationToken.None);

        await act.Should().ThrowAsync<PluginArtifactTooLargeException>();
        storage.PutKeys.Should().ContainSingle("only the write taken under the generous cap may have happened");
    }

    [Fact]
    public async Task A_put_whose_read_back_finds_nothing_is_reported_as_a_failure()
    {
        var storage = new FakeObjectStorage { SwallowWrites = true };
        var store = new PluginArtifactStore(storage);

        var act = async () => await store.PutAsync(Digest, Artifact, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginArtifactNotStoredException>()).Which;
        thrown.Message.Should().Contain(Digest, "the operator needs to know which artifact did not land");
        storage.PutKeys.Should().ContainSingle("the write itself was attempted and reported success");
    }

    [Fact]
    public async Task A_put_whose_content_does_not_hash_to_its_digest_is_refused_before_any_write()
    {
        var storage = new FakeObjectStorage();
        var store = new PluginArtifactStore(storage);

        var act = async () => await store.PutAsync(OtherDigest, Artifact, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginArtifactDigestMismatchException>()).Which;
        thrown.ExpectedDigest.Should().Be(OtherDigest);
        thrown.ActualDigest.Should().Be(Digest);
        thrown.Message.Should().Contain(OtherDigest).And.Contain(Digest,
            "an operator can only tell which of the two is wrong from a message naming both");
        storage.PutKeys.Should().BeEmpty("bytes stored under a key that does not describe them can never be checked again");
    }

    [Fact]
    public async Task The_digest_refusal_does_not_claim_the_backend_kept_the_bytes()
    {
        var storage = new FakeObjectStorage();
        var store = new PluginArtifactStore(storage);

        var act = async () => await store.PutAsync(OtherDigest, Artifact, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginArtifactDigestMismatchException>()).Which;
        thrown.Message.Should().Contain("bytes handed to the store",
            "a message that read as an end-to-end integrity guarantee would be a promise nothing here keeps");
    }

    [Fact]
    public async Task A_put_whose_content_hashes_to_its_digest_is_stored()
    {
        var storage = new FakeObjectStorage();
        var store = new PluginArtifactStore(storage);

        await store.PutAsync(Digest, Artifact, CancellationToken.None);

        (await store.GetAsync(Digest, CancellationToken.None)).Should().Equal(Artifact);
        storage.PutKeys.Should().ContainSingle();
    }

    [Fact]
    public async Task A_put_during_a_backend_migration_names_the_migration_and_says_to_wait()
    {
        var storage = new FakeObjectStorage { MigrationInProgress = true };
        var store = new PluginArtifactStore(storage);

        var act = async () => await store.PutAsync(Digest, Artifact, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<PluginArtifactStoreMigratingException>()).Which;
        thrown.Reason.Should().Be(PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason);
        thrown.Message.Should().Contain("migrating between backends",
            "an operator reading a generic storage failure goes looking for a fault that does not exist");
        thrown.Message.Should().Contain("Wait for the object storage migration to finish",
            "the remedy is to wait, and a refusal that does not say so reads as a broken plugin");
        thrown.InnerException.Should().BeOfType<ObjectStorageMigrationInProgressException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-digest")]
    [InlineData("3f2a1b4c")]
    [InlineData("sha256:")]
    [InlineData("3f2a1b4c5d6e7f80912a3b4c5d6e7f80912a3b4c5d6e7f80912a3b4c5d6e7fzz")]
    public async Task A_value_that_is_not_a_sha256_digest_is_refused_before_any_write(string digest)
    {
        var storage = new FakeObjectStorage();
        var store = new PluginArtifactStore(storage);

        var act = async () => await store.PutAsync(digest, Artifact, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        storage.PutKeys.Should().BeEmpty();
    }

    private sealed class FakeObjectStorage : IObjectStorage
    {
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

        public List<string> PutKeys { get; } = [];

        public bool SwallowWrites { get; init; }

        public bool MigrationInProgress { get; init; }

        public ObjectStorageLimits Limits { get; set; } = new(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
        {
            ObjectStorageKeyValidator.ValidateKey(key);
            return Task.FromResult(_objects.ContainsKey(key));
        }

        public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default)
        {
            ObjectStorageKeyValidator.ValidateKey(key);
            return Task.FromResult<ObjectMetadata?>(_objects.TryGetValue(key, out var payload)
                ? new ObjectMetadata(key, payload.LongLength, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
                : null);
        }

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
        {
            ObjectStorageKeyValidator.ValidateKey(key);
            return Task.FromResult<byte[]?>(_objects.TryGetValue(key, out var payload) ? payload : null);
        }

        public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
        {
            Store(key, data.ToArray());
            return Task.CompletedTask;
        }

        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
        {
            ObjectStorageKeyValidator.ValidateKey(key);
            return Task.FromResult<Stream?>(_objects.TryGetValue(key, out var payload)
                ? new MemoryStream(payload, writable: false)
                : null);
        }

        public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
        {
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, ct);
            Store(key, buffer.ToArray());
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
        {
            ObjectStorageKeyValidator.ValidateKey(key);
            return Task.FromResult(_objects.Remove(key));
        }

        public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            ObjectStorageKeyValidator.ValidateKeyPrefix(keyPrefix);
            await Task.Yield();
            foreach (var key in _objects.Keys)
            {
                if (keyPrefix is null || key.StartsWith(keyPrefix, StringComparison.Ordinal))
                {
                    yield return key;
                }
            }
        }

        private void Store(string key, byte[] payload)
        {
            ObjectStorageKeyValidator.ValidateKey(key);
            if (MigrationInProgress)
            {
                throw new ObjectStorageMigrationInProgressException();
            }

            PutKeys.Add(key);
            if (SwallowWrites)
            {
                return;
            }

            _objects[key] = payload;
        }
    }
}
