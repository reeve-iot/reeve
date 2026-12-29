using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHostObjectStorageTests
{
    private static IServiceScopeFactory BuildScopeFactory(IObjectStorageBackend backend)
    {
        var services = new ServiceCollection();
        services.AddScoped<IObjectStorageProvider>(_ => TestObjectStorageHelpers.CreateProvider(backend));
        var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    public async Task Copying_an_object_goes_to_the_backends_own_copy_without_opening_a_read()
    {
        var scopeFactory = BuildScopeFactory(new CopyOnlyBackend());
        var adapter = new ScopedObjectStorageAdapter(scopeFactory, "example.test.alpha");
        using var destination = new MemoryStream();

        var found = await adapter.CopyToAsync("fabric/001", destination, CancellationToken.None);

        found.Should().BeTrue();
        Encoding.UTF8.GetString(destination.ToArray()).Should().Be("example.test.alpha:fabric/001");
    }

    [Fact]
    public async Task Plugin_receives_namespaced_store_for_its_PluginTypeId()
    {
        const string pluginTypeId = "example.test.alpha";
        const string key = "fabric/001";
        var payload = Encoding.UTF8.GetBytes("hello from alpha");

        var backend = new InMemoryObjectStorageBackend();
        var scopeFactory = BuildScopeFactory(backend);

        var adapter = new ScopedObjectStorageAdapter(scopeFactory, pluginTypeId);

        await adapter.PutBytesAsync(key, payload);

        var raw = backend.GetRawPayload(pluginTypeId, key);
        raw.Should().NotBeNull("the backend must persist the object");
        raw.Should().Equal(payload, "the stored payload must match the written bytes");
    }

    [Fact]
    public async Task Plugin_can_read_back_written_bytes_through_adapter()
    {
        const string pluginTypeId = "example.test.alpha";
        const string key = "node/001";
        var payload = Encoding.UTF8.GetBytes("credentials-blob-placeholder");

        var backend = new InMemoryObjectStorageBackend();
        var scopeFactory = BuildScopeFactory(backend);
        var adapter = new ScopedObjectStorageAdapter(scopeFactory, pluginTypeId);

        await adapter.PutBytesAsync(key, payload);
        var result = await adapter.GetBytesAsync(key);

        result.Should().Equal(payload);
    }

    [Fact]
    public async Task Cross_plugin_isolation_alpha_write_invisible_to_beta()
    {
        const string alphaTypeId = "example.test.alpha";
        const string betaTypeId = "example.test.beta";
        const string key = "shared-key-name";
        var alphaPayload = Encoding.UTF8.GetBytes("alpha data");

        var backend = new InMemoryObjectStorageBackend();
        var scopeFactory = BuildScopeFactory(backend);

        var alphaAdapter = new ScopedObjectStorageAdapter(scopeFactory, alphaTypeId);
        var betaAdapter = new ScopedObjectStorageAdapter(scopeFactory, betaTypeId);

        await alphaAdapter.PutBytesAsync(key, alphaPayload);
        var betaResult = await betaAdapter.GetBytesAsync(key);
        var betaExists = await betaAdapter.ExistsAsync(key);

        betaResult.Should().BeNull("beta must not see alpha's write");
        betaExists.Should().BeFalse("key must not appear in beta's namespace");
    }

    [Fact]
    public async Task Cross_plugin_isolation_alpha_keys_absent_from_beta_listing()
    {
        const string alphaTypeId = "example.test.alpha";
        const string betaTypeId = "example.test.beta";
        var backend = new InMemoryObjectStorageBackend();
        var scopeFactory = BuildScopeFactory(backend);

        var alphaAdapter = new ScopedObjectStorageAdapter(scopeFactory, alphaTypeId);
        var betaAdapter = new ScopedObjectStorageAdapter(scopeFactory, betaTypeId);

        await alphaAdapter.PutBytesAsync("alpha/key1", Encoding.UTF8.GetBytes("a1"));
        await alphaAdapter.PutBytesAsync("alpha/key2", Encoding.UTF8.GetBytes("a2"));
        await betaAdapter.PutBytesAsync("beta/key1", Encoding.UTF8.GetBytes("b1"));

        var betaKeys = new List<string>();
        await foreach (var k in betaAdapter.ListKeysAsync())
        {
            betaKeys.Add(k);
        }

        betaKeys.Should().ContainSingle("beta must list exactly its own key")
            .Which.Should().Be("beta/key1");
    }

    [Fact]
    public async Task Delete_in_one_namespace_does_not_affect_another_namespace()
    {
        const string alphaTypeId = "example.test.alpha";
        const string betaTypeId = "example.test.beta";
        const string sharedKeyName = "credentials";
        var backend = new InMemoryObjectStorageBackend();
        var scopeFactory = BuildScopeFactory(backend);

        var alphaAdapter = new ScopedObjectStorageAdapter(scopeFactory, alphaTypeId);
        var betaAdapter = new ScopedObjectStorageAdapter(scopeFactory, betaTypeId);

        await alphaAdapter.PutBytesAsync(sharedKeyName, Encoding.UTF8.GetBytes("alpha creds"));
        await betaAdapter.PutBytesAsync(sharedKeyName, Encoding.UTF8.GetBytes("beta creds"));

        var deleted = await alphaAdapter.DeleteAsync(sharedKeyName);

        deleted.Should().BeTrue("alpha's delete must succeed");
        (await alphaAdapter.ExistsAsync(sharedKeyName)).Should().BeFalse("alpha's key was deleted");
        (await betaAdapter.ExistsAsync(sharedKeyName)).Should().BeTrue("beta's key must be unaffected");
    }

    [Fact]
    public async Task Adapter_is_reusable_across_multiple_calls()
    {
        const string pluginTypeId = "example.test.alpha";
        var backend = new InMemoryObjectStorageBackend();
        var scopeFactory = BuildScopeFactory(backend);
        var adapter = new ScopedObjectStorageAdapter(scopeFactory, pluginTypeId);

        await adapter.PutBytesAsync("key/1", Encoding.UTF8.GetBytes("first"));
        await adapter.PutBytesAsync("key/2", Encoding.UTF8.GetBytes("second"));
        var v1 = await adapter.GetBytesAsync("key/1");
        var v2 = await adapter.GetBytesAsync("key/2");
        await adapter.DeleteAsync("key/1");
        var afterDelete = await adapter.GetBytesAsync("key/1");

        v1.Should().Equal(Encoding.UTF8.GetBytes("first"));
        v2.Should().Equal(Encoding.UTF8.GetBytes("second"));
        afterDelete.Should().BeNull("key/1 was deleted");
    }

    [Fact]
    public async Task Same_PluginTypeId_different_adapter_instance_shares_namespace()
    {
        const string pluginTypeId = "example.test.epsilon";
        const string key = "fabric/001";
        var payload = Encoding.UTF8.GetBytes("fabric-crypto-blob-data");

        var backend = new InMemoryObjectStorageBackend();
        var scopeFactory = BuildScopeFactory(backend);

        var adapterA = new ScopedObjectStorageAdapter(scopeFactory, pluginTypeId);
        var adapterB = new ScopedObjectStorageAdapter(scopeFactory, pluginTypeId);

        await adapterA.PutBytesAsync(key, payload);

        var result = await adapterB.GetBytesAsync(key);
        result.Should().NotBeNull("data written by the old instance must survive in the shared namespace");
        result.Should().Equal(payload, "the retrieved bytes must match what the old instance wrote");

        var exists = await adapterB.ExistsAsync(key);
        exists.Should().BeTrue("the key must be visible to any adapter sharing the same PluginTypeId");
    }

    [Fact]
    public async Task Streaming_round_trip_PutStreamAsync_then_OpenReadAsync_1MB()
    {
        const int payloadSize = 1 * 1024 * 1024;
        const string pluginTypeId = "example.test.zeta";
        const string key = "firmware/v1.bin";

        var random = new Random(42);
        var originalBytes = new byte[payloadSize];
        random.NextBytes(originalBytes);

        var backend = new InMemoryObjectStorageBackend();
        var scopeFactory = BuildScopeFactory(backend);
        var adapter = new ScopedObjectStorageAdapter(scopeFactory, pluginTypeId);

        using var writeStream = new MemoryStream(originalBytes);
        await adapter.PutStreamAsync(key, writeStream, sizeHint: payloadSize);

        var readStream = await adapter.OpenReadAsync(key);

        readStream.Should().NotBeNull("PutStreamAsync must have persisted the object");

        readStream!.Position.Should().Be(0, "OpenReadAsync must rewind the stream before returning");

        using var ms = new MemoryStream();
        await readStream.CopyToAsync(ms);
        ms.ToArray().Should().Equal(originalBytes, "the round-tripped bytes must be identical to the written bytes");
    }

    private sealed class CopyOnlyBackend : IObjectStorageBackend
    {
        public string Name => "copy-only";

        public long MaxObjectSizeBytes => ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes;

        public async Task<bool> CopyToAsync(string ns, string key, Stream destination, CancellationToken ct)
        {
            await destination.WriteAsync(Encoding.UTF8.GetBytes($"{ns}:{key}"), ct);
            return true;
        }

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) => throw new NotSupportedException();

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) => throw new NotSupportedException();

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(string? ns = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
