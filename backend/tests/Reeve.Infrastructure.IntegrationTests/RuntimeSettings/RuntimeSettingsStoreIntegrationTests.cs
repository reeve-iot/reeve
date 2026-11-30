using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.RuntimeSettings;

[Collection("InfrastructureIntegration")]
public sealed class RuntimeSettingsStoreIntegrationTests
{
    private static RuntimeSettingsStore CreateStore(ReeveDbContext db, IDataProtectionProvider? provider = null)
    {
        var encryptor = new RuntimeSettingsEncryptor(provider ?? TestDbContextFactory.DataProtectionProvider);
        return new RuntimeSettingsStore(db, encryptor, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
    }

    [Fact]
    public async Task Migration_creates_runtime_settings_table()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Migration_creates_runtime_settings_table));

        var rows = await db.Database.SqlQueryRaw<int>(
                "select 1 as \"Value\" from information_schema.tables where table_schema = 'core' and table_name = 'runtime_settings'")
            .ToListAsync();

        rows.Should().HaveCount(1, "the migration must create core.runtime_settings");
    }

    [Fact]
    public async Task Migration_creates_table_with_correct_schema()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(Migration_creates_table_with_correct_schema));

        var columns = await db.Database.SqlQueryRaw<ColumnInfo>(
                """
                select column_name as "ColumnName", data_type as "DataType", is_nullable as "IsNullable"
                from information_schema.columns
                where table_schema = 'core' and table_name = 'runtime_settings'
                order by ordinal_position
                """)
            .ToListAsync();

        columns.Select(c => c.ColumnName).Should().Contain(
            new[] { "category", "key", "value", "sensitive", "updated_utc", "updated_by" });

        columns.First(c => c.ColumnName == "value").DataType.Should().Be("jsonb");
        columns.First(c => c.ColumnName == "sensitive").DataType.Should().Be("boolean");
        columns.First(c => c.ColumnName == "updated_by").IsNullable.Should().Be("YES",
            "updated_by is nullable (the store always writes null).");
    }

    [Fact]
    public async Task SetAsync_and_GetAsync_round_trip_plain_string_value()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(SetAsync_and_GetAsync_round_trip_plain_string_value));
        var store = CreateStore(db);

        await store.SetAsync("object_storage", "active_backend", "db");

        var result = await store.GetAsync<string>("object_storage", "active_backend");

        result.Should().Be("db");
    }

    [Fact]
    public async Task SetAsync_and_GetAsync_round_trip_complex_value()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(SetAsync_and_GetAsync_round_trip_complex_value));
        var store = CreateStore(db);

        var caps = new { Db = 52428800L, Fs = 5368709120L, S3 = 5368709120L };
        await store.SetAsync("object_storage", "backend_caps", caps);

        var result = await store.GetAsync<JsonElement>("object_storage", "backend_caps");

        result.Should().NotBeNull();
        var element = (JsonElement)result!;
        element.GetProperty("db").GetInt64().Should().Be(52428800L);
        element.GetProperty("fs").GetInt64().Should().Be(5368709120L);
    }

    [Fact]
    public async Task GetAsync_returns_null_when_key_does_not_exist()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(GetAsync_returns_null_when_key_does_not_exist));
        var store = CreateStore(db);

        var result = await store.GetAsync<string>("missing_category", "missing_key");

        result.Should().BeNull();
    }

    [Fact]
    public async Task SetAsync_sensitive_true_stores_ciphertext_not_plaintext()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(SetAsync_sensitive_true_stores_ciphertext_not_plaintext));
        var store = CreateStore(db);

        await store.SetAsync("object_storage", "config", new { SecretKey = "super-secret-s3-key" }, sensitive: true);

        var rawRows = await db.Database.SqlQueryRaw<RawSettingsRow>(
                "select category as \"Category\", key as \"Key\", value::text as \"Value\", sensitive as \"Sensitive\" from core.runtime_settings where category = 'object_storage' and key = 'config'")
            .ToListAsync();

        rawRows.Should().HaveCount(1);
        rawRows[0].Sensitive.Should().BeTrue();

        rawRows[0].Value.Should().Contain("$enc",
            "sensitive values must be stored as the $enc sentinel wrapper.");
        rawRows[0].Value.Should().NotContain("super-secret-s3-key",
            "plaintext must never appear in the persisted column.");

        var result = await store.GetAsync<JsonElement>("object_storage", "config");
        result.Should().NotBeNull();
        ((JsonElement)result!).GetProperty("secretKey").GetString().Should().Be("super-secret-s3-key");
    }

    [Fact]
    public async Task SetAsync_upsert_overwrites_existing_value()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(SetAsync_upsert_overwrites_existing_value));
        var store = CreateStore(db);

        await store.SetAsync("object_storage", "active_backend", "db");
        await store.SetAsync("object_storage", "active_backend", "fs");

        var result = await store.GetAsync<string>("object_storage", "active_backend");

        result.Should().Be("fs", "upsert must overwrite the prior value (last-write-wins).");
    }

    [Fact]
    public async Task SetAsync_upsert_advances_updated_utc()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(SetAsync_upsert_advances_updated_utc));

        var clock = new ControllableTimeProvider(new DateTimeOffset(2026, 5, 26, 12, 0, 0, TimeSpan.Zero));
        var encryptor = new RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider);
        var store = new RuntimeSettingsStore(db, encryptor, new Reeve.Infrastructure.Observability.KnownSecretRegistry(), clock);

        await store.SetAsync("cat", "key", "v1");

        var firstRow = (await db.Database.SqlQueryRaw<UpdatedAtRow>(
                "select updated_utc as \"UpdatedUtc\" from core.runtime_settings where category = 'cat' and key = 'key'")
            .ToListAsync()).Single();

        clock.Advance(TimeSpan.FromMinutes(5));
        await store.SetAsync("cat", "key", "v2");

        var secondRow = (await db.Database.SqlQueryRaw<UpdatedAtRow>(
                "select updated_utc as \"UpdatedUtc\" from core.runtime_settings where category = 'cat' and key = 'key'")
            .ToListAsync()).Single();

        secondRow.UpdatedUtc.Should().BeAfter(firstRow.UpdatedUtc,
            "upsert must advance updated_utc so callers can detect change events.");
        (secondRow.UpdatedUtc - firstRow.UpdatedUtc).Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task SetAsync_upsert_updates_sensitive_flag()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(SetAsync_upsert_updates_sensitive_flag));
        var store = CreateStore(db);

        await store.SetAsync("cat", "key", "initial-plain", sensitive: false);
        await store.SetAsync("cat", "key", "now-sensitive", sensitive: true);

        var result = await store.GetAsync<string>("cat", "key");
        result.Should().Be("now-sensitive");

        var rawRows = await db.Database.SqlQueryRaw<RawSettingsRow>(
                "select category as \"Category\", key as \"Key\", value::text as \"Value\", sensitive as \"Sensitive\" from core.runtime_settings where category = 'cat' and key = 'key'")
            .ToListAsync();
        rawRows[0].Sensitive.Should().BeTrue();
    }

    [Fact]
    public async Task DeleteAsync_removes_entry()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(DeleteAsync_removes_entry));
        var store = CreateStore(db);

        await store.SetAsync("cat", "to-delete", "value");
        await store.SetAsync("cat", "sibling", "kept");
        await store.SetAsync("other", "to-delete", "kept too");
        await store.DeleteAsync("cat", "to-delete");

        var result = await store.GetAsync<string>("cat", "to-delete");

        result.Should().BeNull("deleted key must not be readable.");
        (await store.GetAsync<string>("cat", "sibling")).Should().Be("kept", "only the named key goes");
        (await store.GetAsync<string>("other", "to-delete")).Should().Be("kept too", "the category is part of the key");
    }

    [Fact]
    public async Task DeleteAsync_is_no_op_for_nonexistent_key()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(DeleteAsync_is_no_op_for_nonexistent_key));
        var store = CreateStore(db);

        var action = async () => await store.DeleteAsync("nonexistent_category", "nonexistent_key");
        await action.Should().NotThrowAsync();
    }

    [Fact]
    public async Task GetCategoryAsync_returns_all_keys_for_category()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(GetCategoryAsync_returns_all_keys_for_category));
        var store = CreateStore(db);

        await store.SetAsync("object_storage", "active_backend", "db");
        await store.SetAsync("object_storage", "backend_caps", new { Db = 52428800L });
        await store.SetAsync("discovery", "timeout", 30);

        var result = await store.GetCategoryAsync("object_storage");

        result.Should().HaveCount(2);
        result.Should().ContainKey("active_backend");
        result.Should().ContainKey("backend_caps");
        result.Should().NotContainKey("timeout", "timeout belongs to a different category.");
        result["active_backend"].GetString().Should().Be("db");
    }

    [Fact]
    public async Task GetCategoryAsync_does_not_decrypt_sensitive_values()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(GetCategoryAsync_does_not_decrypt_sensitive_values));
        var store = CreateStore(db);

        await store.SetAsync("object_storage", "config", new { SecretKey = "s3-secret" }, sensitive: true);
        await store.SetAsync("object_storage", "active_backend", "s3", sensitive: false);

        var result = await store.GetCategoryAsync("object_storage");

        result.Should().ContainKey("config");
        var configElement = result["config"];

        configElement.ValueKind.Should().Be(JsonValueKind.Object,
            "GetCategoryAsync must return the raw on-disk sentinel wrapper, not decrypted JSON.");
        configElement.TryGetProperty("$enc", out _).Should().BeTrue(
            "the $enc sentinel must be present in the on-disk representation.");

        result["active_backend"].GetString().Should().Be("s3");
    }

    [Fact]
    public async Task Cross_instance_store_can_read_each_others_writes()
    {
        using var dbA = await TestDbContextFactory.CreateAsync(nameof(Cross_instance_store_can_read_each_others_writes));
        using var dbB = await TestDbContextFactory.CreateAsync(
            nameof(Cross_instance_store_can_read_each_others_writes), ensureFresh: false);

        var provider = TestDbContextFactory.DataProtectionProvider;
        var storeA = CreateStore(dbA, provider);
        var storeB = CreateStore(dbB, provider);

        await storeA.SetAsync("cat", "key", "value-from-A", sensitive: false);

        var result = await storeB.GetAsync<string>("cat", "key");
        result.Should().Be("value-from-A",
            "store B must be able to read what store A wrote to the shared Postgres database.");
    }

    [Fact]
    public async Task Cross_instance_store_can_decrypt_each_others_sensitive_writes()
    {
        using var dbA = await TestDbContextFactory.CreateAsync(
            nameof(Cross_instance_store_can_decrypt_each_others_sensitive_writes));
        using var dbB = await TestDbContextFactory.CreateAsync(
            nameof(Cross_instance_store_can_decrypt_each_others_sensitive_writes), ensureFresh: false);

        var provider = TestDbContextFactory.DataProtectionProvider;
        var storeA = CreateStore(dbA, provider);
        var storeB = CreateStore(dbB, provider);

        await storeA.SetAsync("secrets", "api-key", "super-secret-value", sensitive: true);

        var result = await storeB.GetAsync<string>("secrets", "api-key");
        result.Should().Be("super-secret-value",
            "store B must decrypt a sensitive value written by store A when sharing the data-protection key ring.");
    }

    private sealed record RawSettingsRow(string Category, string Key, string Value, bool Sensitive);

    private sealed record ColumnInfo(string ColumnName, string DataType, string IsNullable);

    private sealed record UpdatedAtRow(DateTime UpdatedUtc);

    private sealed class ControllableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public ControllableTimeProvider(DateTimeOffset start) => _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
