using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class ObjectStorageProviderTests
{
    private static (ObjectStorageProvider Provider, InMemoryObjectStorageBackend Backend, ObjectStorageEncryptor Encryptor) CreateSut()
    {
        var encryptor = new ObjectStorageEncryptor(new EphemeralDataProtectionProvider());
        var backend = new InMemoryObjectStorageBackend(encryptor);
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        return (provider, backend, encryptor);
    }

    [Fact]
    public async Task PutBytesAsync_then_GetBytesAsync_round_trip()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");
        var payload = Encoding.UTF8.GetBytes("fabric-blob-1");

        await store.PutBytesAsync("fabric/abc", payload);
        var read = await store.GetBytesAsync("fabric/abc");

        read.Should().NotBeNull();
        read!.Should().BeEquivalentTo(payload);
    }

    [Fact]
    public async Task GetBytesAsync_returns_null_for_missing_key()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");

        var read = await store.GetBytesAsync("missing");

        read.Should().BeNull();
    }

    [Fact]
    public async Task ExistsAsync_reflects_writes()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");

        (await store.ExistsAsync("fabric/abc")).Should().BeFalse();
        await store.PutBytesAsync("fabric/abc", new byte[] { 1, 2, 3 });
        (await store.ExistsAsync("fabric/abc")).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteAsync_returns_true_when_object_exists()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");
        await store.PutBytesAsync("fabric/abc", new byte[] { 1, 2, 3 });

        (await store.DeleteAsync("fabric/abc")).Should().BeTrue();
        (await store.ExistsAsync("fabric/abc")).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteAsync_returns_false_for_missing_key()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");

        (await store.DeleteAsync("never-existed")).Should().BeFalse();
    }

    [Fact]
    public async Task PutBytesAsync_is_last_write_wins()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");

        await store.PutBytesAsync("fabric/abc", Encoding.UTF8.GetBytes("v1"));
        await store.PutBytesAsync("fabric/abc", Encoding.UTF8.GetBytes("v2"));

        var read = await store.GetBytesAsync("fabric/abc");
        read.Should().NotBeNull();
        Encoding.UTF8.GetString(read!).Should().Be("v2");
    }

    [Fact]
    public async Task GetMetadataAsync_returns_size_and_timestamps()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");
        var payload = Encoding.UTF8.GetBytes("twelve bytes");

        var before = DateTimeOffset.UtcNow;
        await store.PutBytesAsync("nodes/index", payload);
        var meta = await store.GetMetadataAsync("nodes/index");
        var after = DateTimeOffset.UtcNow;

        meta.Should().NotBeNull();
        meta!.Key.Should().Be("nodes/index");
        meta.SizeBytes.Should().Be(payload.Length);
        meta.CreatedUtc.Should().BeOnOrAfter(before.AddMilliseconds(-50));
        meta.CreatedUtc.Should().BeOnOrBefore(after.AddMilliseconds(50));
    }

    [Fact]
    public async Task PutStreamAsync_then_OpenReadAsync_round_trip()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");
        var payload = Encoding.UTF8.GetBytes("stream-payload");

        await using (var source = new MemoryStream(payload, writable: false))
        {
            await store.PutStreamAsync("blob/large", source, sizeHint: payload.Length);
        }

        await using var read = await store.OpenReadAsync("blob/large");
        read.Should().NotBeNull();
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        ms.ToArray().Should().BeEquivalentTo(payload);
    }

    [Fact]
    public async Task PutBytesAsync_rejects_over_50MB_payload()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");

        var oversizedHint = ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes + 1;
        await using var fakeStream = new MemoryStream(new byte[1]);

        var action = async () =>
            await store.PutStreamAsync("blob/oversized", fakeStream, sizeHint: oversizedHint);

        await action.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task PutStreamAsync_enforces_cap_when_stream_lies_about_size()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");

        var oversized = new byte[ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes + 16];
        await using var source = new MemoryStream(oversized);

        var action = async () => await store.PutStreamAsync("blob/lying", source);
        await action.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListKeysAsync_returns_only_keys_in_namespace()
    {
        var (provider, _, _) = CreateSut();
        var matter = provider.ForPluginType("example.matter");
        var ble = provider.ForPluginType("example.ble");

        await matter.PutBytesAsync("fabric/abc", new byte[] { 1 });
        await matter.PutBytesAsync("nodes/index", new byte[] { 2 });
        await ble.PutBytesAsync("bindkey/dev1", new byte[] { 3 });

        var matterKeys = new List<string>();
        await foreach (var key in matter.ListKeysAsync())
        {
            matterKeys.Add(key);
        }

        matterKeys.Should().BeEquivalentTo(new[] { "fabric/abc", "nodes/index" });
    }

    [Fact]
    public async Task ListKeysAsync_filters_by_prefix()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");
        await store.PutBytesAsync("fabric/a", new byte[] { 1 });
        await store.PutBytesAsync("fabric/b", new byte[] { 2 });
        await store.PutBytesAsync("nodes/index", new byte[] { 3 });

        var keys = new List<string>();
        await foreach (var key in store.ListKeysAsync("fabric/"))
        {
            keys.Add(key);
        }

        keys.Should().BeEquivalentTo(new[] { "fabric/a", "fabric/b" });
    }

    [Fact]
    public async Task ForPluginType_isolates_namespaces_on_read()
    {
        var (provider, _, _) = CreateSut();
        var pluginA = provider.ForPluginType("plugin-a");
        var pluginB = provider.ForPluginType("plugin-b");

        await pluginA.PutBytesAsync("secret", Encoding.UTF8.GetBytes("only-a-knows"));

        (await pluginB.GetBytesAsync("secret")).Should().BeNull(
            "writes to plugin-a must not be visible to plugin-b via the per-namespace facade.");
        (await pluginB.ExistsAsync("secret")).Should().BeFalse();
        (await pluginA.GetBytesAsync("secret")).Should().NotBeNull();
    }

    [Fact]
    public async Task ForPluginType_isolates_namespaces_on_delete()
    {
        var (provider, _, _) = CreateSut();
        var pluginA = provider.ForPluginType("plugin-a");
        var pluginB = provider.ForPluginType("plugin-b");
        await pluginA.PutBytesAsync("shared-key", Encoding.UTF8.GetBytes("a"));

        (await pluginB.DeleteAsync("shared-key")).Should().BeFalse(
            "plugin-b cannot delete plugin-a's object via the per-namespace facade.");
        (await pluginA.ExistsAsync("shared-key")).Should().BeTrue();
    }

    [Fact]
    public async Task ForPluginType_isolates_namespaces_on_listing()
    {
        var (provider, _, _) = CreateSut();
        var pluginA = provider.ForPluginType("plugin-a");
        var pluginB = provider.ForPluginType("plugin-b");

        await pluginA.PutBytesAsync("a-only", new byte[] { 1 });
        await pluginB.PutBytesAsync("b-only", new byte[] { 2 });

        var aKeys = new List<string>();
        await foreach (var k in pluginA.ListKeysAsync()) aKeys.Add(k);

        var bKeys = new List<string>();
        await foreach (var k in pluginB.ListKeysAsync()) bKeys.Add(k);

        aKeys.Should().BeEquivalentTo(new[] { "a-only" });
        bKeys.Should().BeEquivalentTo(new[] { "b-only" });
    }

    [Fact]
    public async Task ForCore_uses_core_prefix_and_does_not_collide_with_plugin_namespaces()
    {
        var (provider, backend, _) = CreateSut();
        var blueprintCache = provider.ForCore("blueprint-cache");
        var pluginNamedLikeCore = provider.ForPluginType("blueprint-cache");

        await blueprintCache.PutBytesAsync("entry/1", Encoding.UTF8.GetBytes("core"));
        await pluginNamedLikeCore.PutBytesAsync("entry/1", Encoding.UTF8.GetBytes("plugin"));

        backend.GetRawPayload("core:blueprint-cache", "entry/1").Should().NotBeNull();
        backend.GetRawPayload("blueprint-cache", "entry/1").Should().NotBeNull();

        (await blueprintCache.GetBytesAsync("entry/1")).Should().BeEquivalentTo(Encoding.UTF8.GetBytes("core"));
        (await pluginNamedLikeCore.GetBytesAsync("entry/1")).Should().BeEquivalentTo(Encoding.UTF8.GetBytes("plugin"));
    }

    [Fact]
    public async Task PutBytesAsync_with_sensitive_true_stores_ciphertext_and_reads_plaintext()
    {
        var (provider, backend, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");
        var plaintext = Encoding.UTF8.GetBytes("super-secret-fabric-blob");

        await store.PutBytesAsync("fabric/abc", plaintext, new PutOptions(Sensitive: true));

        var raw = backend.GetRawPayload("example.matter", "fabric/abc");
        raw.Should().NotBeNull();
        raw!.Should().NotBeEquivalentTo(plaintext,
            "with sensitive=true the backend payload must be data-protection ciphertext, not plaintext.");
        raw.Length.Should().BeGreaterThan(plaintext.Length);
        backend.GetSensitiveFlag("example.matter", "fabric/abc").Should().BeTrue();

        var read = await store.GetBytesAsync("fabric/abc");
        read.Should().BeEquivalentTo(plaintext);
    }

    [Fact]
    public async Task PutBytesAsync_with_sensitive_false_stores_plaintext()
    {
        var (provider, backend, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");
        var payload = Encoding.UTF8.GetBytes("not-a-secret");

        await store.PutBytesAsync("nodes/index", payload);

        backend.GetRawPayload("example.matter", "nodes/index").Should().BeEquivalentTo(payload);
        backend.GetSensitiveFlag("example.matter", "nodes/index").Should().BeFalse();

        (await store.GetBytesAsync("nodes/index")).Should().BeEquivalentTo(payload);
    }

    [Fact]
    public async Task GetMetadataAsync_reports_plaintext_size_even_when_sensitive()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("example.matter");
        var plaintext = Encoding.UTF8.GetBytes("twenty-bytes-payload");

        await store.PutBytesAsync("fabric/abc", plaintext, new PutOptions(Sensitive: true));

        var meta = await store.GetMetadataAsync("fabric/abc");
        meta.Should().NotBeNull();
        meta!.SizeBytes.Should().Be(plaintext.Length,
            "metadata reports the plaintext size, not the ciphertext envelope size.");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task GetBytesAsync_throws_on_invalid_key(string? key)
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("plugin-a");

        var action = async () => await store.GetBytesAsync(key!);
        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task PutBytesAsync_throws_on_invalid_key_pattern()
    {
        var (provider, _, _) = CreateSut();
        var store = provider.ForPluginType("plugin-a");

        var action = async () => await store.PutBytesAsync("has space", new byte[] { 1 });
        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void ForPluginType_throws_on_empty_pluginTypeId()
    {
        var (provider, _, _) = CreateSut();
        var action = () => provider.ForPluginType("");
        action.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("pluginTypeId");
    }

    [Fact]
    public void ForCore_throws_on_empty_subsystem()
    {
        var (provider, _, _) = CreateSut();
        var action = () => provider.ForCore("");
        action.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("subsystem");
    }

    [Fact]
    public async Task A_running_switch_refuses_writes_and_deletes_and_serves_reads()
    {
        var backend = new InMemoryObjectStorageBackend();
        await TestObjectStorageHelpers.CreateProvider(backend).ForPluginType("example.matter").PutBytesAsync("kept", "v1"u8.ToArray());
        var store = new ObjectStorageProvider(
            TestObjectStorageHelpers.StateOf(switchStatus: "copying"),
            new TestObjectStorageHelpers.FixedBackendResolver(backend)).ForPluginType("example.matter");

        await store.Awaiting(s => s.PutBytesAsync("kept", "v2"u8.ToArray())).Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        await store.Awaiting(s => s.PutStreamAsync("new", new MemoryStream([1]))).Should().ThrowAsync<ObjectStorageMigrationInProgressException>();
        await store.Awaiting(s => s.DeleteAsync("kept")).Should().ThrowAsync<ObjectStorageMigrationInProgressException>();

        (await store.GetBytesAsync("kept")).Should().Equal("v1"u8.ToArray());
        (await store.ListKeysAsync().ToListAsync()).Should().Equal("kept");
    }

    [Fact]
    public async Task The_first_call_and_the_first_limits_already_use_the_stored_active_backend()
    {
        var active = new InMemoryObjectStorageBackend();
        var resolver = new OnlyBackend("cold", active);

        await new ObjectStorageProvider(TestObjectStorageHelpers.StateOf("cold"), resolver)
            .ForPluginType("example.matter").PutBytesAsync("k", new byte[] { 1 });

        active.GetRawPayload("example.matter", "k").Should().Equal(1);
        new ObjectStorageProvider(TestObjectStorageHelpers.StateOf("cold"), resolver)
            .ForPluginType("example.matter").Limits.MaxObjectSizeBytes.Should().Be(active.MaxObjectSizeBytes);
    }

    [Fact]
    public async Task An_active_backend_without_a_definition_is_named()
    {
        var store = new ObjectStorageProvider(
            TestObjectStorageHelpers.StateOf("gone"), new OnlyBackend("cold", new InMemoryObjectStorageBackend())).ForPluginType("example.matter");

        await store.Awaiting(s => s.GetBytesAsync("k")).Should().ThrowAsync<InvalidOperationException>().WithMessage("*'gone'*");
    }

    private sealed class OnlyBackend(string name, IObjectStorageBackend backend) : IObjectStorageBackendResolver
    {
        public IObjectStorageBackend? ResolveByName(string backendName) => backendName == name ? backend : null;
    }
}
