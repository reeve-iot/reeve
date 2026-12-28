using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class DatabaseObjectStorageBackendTests
{
    private static (DatabaseObjectStorageBackend Backend, ObjectStorageEncryptor Encryptor, ReeveDbContext Db) CreateSut(
        ReeveDbContext db,
        IDataProtectionProvider provider)
    {
        var encryptor = new ObjectStorageEncryptor(provider);
        var capReader = BackendCapReader.CreateForTests();
        var backend = new DatabaseObjectStorageBackend(db, encryptor, capReader);
        return (backend, encryptor, db);
    }

    [Fact]
    public async Task Migration_creates_object_storage_table()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Migration_creates_object_storage_table));

        var rows = await db.Database.SqlQueryRaw<int>(
                "select 1 as \"Value\" from information_schema.tables where table_schema = 'core' and table_name = 'object_storage'")
            .ToListAsync();

        rows.Should().HaveCount(1);
    }

    [Fact]
    public async Task Round_trip_plain_payload()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Round_trip_plain_payload));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);
        var payload = Encoding.UTF8.GetBytes("hello db");

        await using (var source = new MemoryStream(payload, writable: false))
        {
            await backend.WriteAsync("test-plugin", "k1", source, payload.Length, sensitive: false, CancellationToken.None);
        }

        var meta = await backend.GetMetadataAsync("test-plugin", "k1", CancellationToken.None);
        meta.Should().NotBeNull();
        meta!.SizeBytes.Should().Be(payload.Length);

        await using var read = await backend.OpenReadAsync("test-plugin", "k1", CancellationToken.None);
        read.Should().NotBeNull();
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        ms.ToArray().Should().BeEquivalentTo(payload);
    }

    [Fact]
    public async Task Round_trip_sensitive_payload_stores_ciphertext()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Round_trip_sensitive_payload_stores_ciphertext));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);
        var plaintext = Encoding.UTF8.GetBytes("secret-payload-12345");

        await using (var source = new MemoryStream(plaintext, writable: false))
        {
            await backend.WriteAsync("test-plugin", "secret/k", source, plaintext.Length, sensitive: true, CancellationToken.None);
        }

        using (var freshDb = await TestDbContextFactory.CreateAsync(
            nameof(Round_trip_sensitive_payload_stores_ciphertext),
            ensureFresh: false))
        {
            var entity = await freshDb.Database
                .SqlQueryRaw<RawObjectRow>(
                    "select \"namespace\" as \"Namespace\", \"key\" as \"Key\", data as \"Data\", size_bytes as \"SizeBytes\", sensitive as \"Sensitive\" from core.object_storage where \"namespace\" = 'test-plugin' and \"key\" = 'secret/k'")
                .ToListAsync();

            entity.Should().HaveCount(1);
            entity[0].Sensitive.Should().BeTrue();
            entity[0].SizeBytes.Should().Be(plaintext.Length);
            entity[0].Data.Should().NotBeEquivalentTo(plaintext,
                "with sensitive=true the data column must hold ciphertext.");
            entity[0].Data.Length.Should().BeGreaterThan(plaintext.Length,
                "data-protection wrap adds opaque framing on top of the plaintext.");
        }

        await using var read = await backend.OpenReadAsync("test-plugin", "secret/k", CancellationToken.None);
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        ms.ToArray().Should().BeEquivalentTo(plaintext);
    }

    [Fact]
    public async Task Last_write_wins_overwrites_existing_row()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Last_write_wins_overwrites_existing_row));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);

        await using (var s1 = new MemoryStream(Encoding.UTF8.GetBytes("v1")))
            await backend.WriteAsync("test-plugin", "k", s1, null, false, CancellationToken.None);
        await using (var s2 = new MemoryStream(Encoding.UTF8.GetBytes("v2")))
            await backend.WriteAsync("test-plugin", "k", s2, null, false, CancellationToken.None);

        await using var read = await backend.OpenReadAsync("test-plugin", "k", CancellationToken.None);
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        Encoding.UTF8.GetString(ms.ToArray()).Should().Be("v2");
    }

    [Fact]
    public async Task Delete_removes_row()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Delete_removes_row));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);

        await using (var s = new MemoryStream(new byte[] { 1, 2, 3 }))
            await backend.WriteAsync("test-plugin", "k", s, null, false, CancellationToken.None);

        (await backend.DeleteAsync("test-plugin", "k", CancellationToken.None)).Should().BeTrue();
        (await backend.DeleteAsync("test-plugin", "k", CancellationToken.None)).Should().BeFalse();
        (await backend.GetMetadataAsync("test-plugin", "k", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Enumerate_restricted_to_namespace()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Enumerate_restricted_to_namespace));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);

        await using (var s = new MemoryStream(new byte[] { 1 }))
            await backend.WriteAsync("ns-a", "key1", s, null, false, CancellationToken.None);
        await using (var s = new MemoryStream(new byte[] { 2 }))
            await backend.WriteAsync("ns-a", "key2", s, null, false, CancellationToken.None);
        await using (var s = new MemoryStream(new byte[] { 3 }))
            await backend.WriteAsync("ns-b", "key1", s, null, false, CancellationToken.None);

        var keysA = new List<string>();
        await foreach (var row in backend.EnumerateAsync("ns-a"))
        {
            keysA.Add(row.Key);
        }

        keysA.Should().BeEquivalentTo(new[] { "key1", "key2" });
    }

    [Fact]
    public async Task Enumerate_surfaces_sensitive_flag()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Enumerate_surfaces_sensitive_flag));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);

        await using (var s = new MemoryStream(new byte[] { 1 }))
            await backend.WriteAsync("test-plugin", "plain", s, null, sensitive: false, CancellationToken.None);
        await using (var s = new MemoryStream(new byte[] { 2 }))
            await backend.WriteAsync("test-plugin", "secret", s, null, sensitive: true, CancellationToken.None);

        var rows = new List<(string, string, long, bool)>();
        await foreach (var row in backend.EnumerateAsync("test-plugin"))
        {
            rows.Add(row);
        }

        rows.Should().HaveCount(2);
        rows.Should().ContainSingle(r => r.Item2 == "plain" && !r.Item4);
        rows.Should().ContainSingle(r => r.Item2 == "secret" && r.Item4);
    }

    [Fact]
    public async Task Provider_isolates_namespaces_at_db_layer()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Provider_isolates_namespaces_at_db_layer));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);
        var provider = TestObjectStorageProviderHelpers.CreateProvider(backend);

        var pluginA = provider.ForPluginType("plugin-a");
        var pluginB = provider.ForPluginType("plugin-b");

        await pluginA.PutBytesAsync("shared-key", Encoding.UTF8.GetBytes("a-payload"));

        (await pluginB.GetBytesAsync("shared-key")).Should().BeNull();
        (await pluginA.GetBytesAsync("shared-key")).Should().NotBeNull();
    }

    [Fact]
    public async Task Streaming_round_trip_returns_payload()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Streaming_round_trip_returns_payload));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);
        var payload = new byte[256 * 1024];
        new Random(1234).NextBytes(payload);

        await using (var source = new MemoryStream(payload, writable: false))
        {
            await backend.WriteAsync("test-plugin", "blob/256k", source, payload.Length, sensitive: false, CancellationToken.None);
        }

        await using var read = await backend.OpenReadAsync("test-plugin", "blob/256k", CancellationToken.None);
        using var ms = new MemoryStream();
        await read!.CopyToAsync(ms);
        ms.ToArray().Should().BeEquivalentTo(payload);
    }

    [Fact]
    public async Task CopyTo_writes_a_payload_of_several_megabytes_to_the_destination()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(CopyTo_writes_a_payload_of_several_megabytes_to_the_destination));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);
        var payload = new byte[3 * 1024 * 1024];
        new Random(4321).NextBytes(payload);
        await using (var source = new MemoryStream(payload, writable: false))
        {
            await backend.WriteAsync("test-plugin", "blob/3m", source, payload.Length, sensitive: false, CancellationToken.None);
        }

        using var destination = new MemoryStream();
        var found = await backend.CopyToAsync("test-plugin", "blob/3m", destination, CancellationToken.None);

        found.Should().BeTrue();
        destination.ToArray().Should().Equal(payload);
    }

    [Fact]
    public async Task CopyTo_writes_a_sensitive_object_as_plaintext()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(CopyTo_writes_a_sensitive_object_as_plaintext));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);
        var plaintext = Encoding.UTF8.GetBytes("secret-payload-12345");
        await using (var source = new MemoryStream(plaintext, writable: false))
        {
            await backend.WriteAsync("test-plugin", "secret/k", source, plaintext.Length, sensitive: true, CancellationToken.None);
        }

        using var destination = new MemoryStream();
        await backend.CopyToAsync("test-plugin", "secret/k", destination, CancellationToken.None);

        destination.ToArray().Should().Equal(plaintext);
    }

    [Fact]
    public async Task CopyTo_of_a_missing_key_returns_false_and_writes_nothing()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(CopyTo_of_a_missing_key_returns_false_and_writes_nothing));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);

        using var destination = new MemoryStream();
        var found = await backend.CopyToAsync("test-plugin", "missing", destination, CancellationToken.None);

        found.Should().BeFalse();
        destination.Length.Should().Be(0);
    }

    [Fact]
    public async Task CopyTo_inside_the_callers_transaction_sees_the_uncommitted_object()
    {
        const string database = nameof(CopyTo_inside_the_callers_transaction_sees_the_uncommitted_object);
        using var db = await TestDbContextFactory.CreateAsync(database);
        await using var services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(database, ensureFresh: false))
            .BuildServiceProvider();
        var backend = new DatabaseObjectStorageBackend(
            db,
            services.GetRequiredService<IServiceScopeFactory>(),
            new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider),
            BackendCapReader.CreateForTests());
        await using var transaction = await db.Database.BeginTransactionAsync();
        await using (var source = new MemoryStream(new byte[] { 1, 2, 3 }))
        {
            await backend.WriteAsync("test-plugin", "uncommitted", source, 3, sensitive: false, CancellationToken.None);
        }

        using var destination = new MemoryStream();
        var found = await backend.CopyToAsync("test-plugin", "uncommitted", destination, CancellationToken.None);

        found.Should().BeTrue();
        destination.ToArray().Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task Write_rejects_payload_over_50MB_via_streaming_path()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Write_rejects_payload_over_50MB_via_streaming_path));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);

        var hint = ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes + 1;
        await using var source = new MemoryStream(new byte[1]);

        var action = async () => await backend.WriteAsync("test-plugin", "blob/oversized", source, hint, false, CancellationToken.None);
        await action.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task GetMetadata_returns_null_when_missing()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(GetMetadata_returns_null_when_missing));
        var (backend, _, _) = CreateSut(db, TestDbContextFactory.DataProtectionProvider);

        var meta = await backend.GetMetadataAsync("test-plugin", "missing", CancellationToken.None);
        meta.Should().BeNull();
    }

    private sealed record RawObjectRow(string Namespace, string Key, byte[] Data, long SizeBytes, bool Sensitive);
}
