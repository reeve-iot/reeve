using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.Tests.RuntimeSettings;

public sealed class RuntimeSettingsStoreTests
{
    private static ReeveDbContext CreateInMemoryDb(string testName)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(testName)
            .Options;
        return new ReeveDbContext(options);
    }

    private static (RuntimeSettingsStore Store, RuntimeSettingsEncryptor Encryptor, ReeveDbContext Db, Reeve.Infrastructure.Observability.KnownSecretRegistry KnownSecrets) CreateSut(
        string testName,
        IDataProtectionProvider? provider = null)
    {
        var dp = provider ?? new EphemeralDataProtectionProvider();
        var encryptor = new RuntimeSettingsEncryptor(dp);
        var db = CreateInMemoryDb(testName);
        var knownSecrets = new Reeve.Infrastructure.Observability.KnownSecretRegistry();
        var store = new RuntimeSettingsStore(db, encryptor, knownSecrets);
        return (store, encryptor, db, knownSecrets);
    }

    private static void InsertRaw(ReeveDbContext db, string category, string key, string jsonValue, bool sensitive)
    {
        db.RuntimeSettings.Add(new RuntimeSettingsEntity
        {
            Category = category,
            Key = key,
            Value = jsonValue,
            Sensitive = sensitive,
            UpdatedUtc = DateTimeOffset.UtcNow,
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task GetAsync_returns_null_when_key_does_not_exist()
    {
        var (store, _, _, _) = CreateSut(nameof(GetAsync_returns_null_when_key_does_not_exist));

        var result = await store.GetAsync<string>("category", "missing-key");

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_returns_deserialized_plain_value()
    {
        var (store, _, db, _) = CreateSut(nameof(GetAsync_returns_deserialized_plain_value));

        InsertRaw(db, "test", "greeting", "\"hello world\"", sensitive: false);

        var result = await store.GetAsync<string>("test", "greeting");

        result.Should().Be("hello world");
    }

    [Fact]
    public async Task GetAsync_deserializes_complex_type()
    {
        var (store, _, db, _) = CreateSut(nameof(GetAsync_deserializes_complex_type));
        var json = "{\"maxSize\":52428800}";
        InsertRaw(db, "object_storage", "caps", json, sensitive: false);

        var result = await store.GetAsync<BackendCapsDto>("object_storage", "caps");

        result.Should().NotBeNull();
        result!.MaxSize.Should().Be(52428800L);
    }

    private sealed record BackendCapsDto(long MaxSize);

    [Fact]
    public async Task GetAsync_decrypts_sensitive_value()
    {
        var (store, encryptor, db, knownSecrets) = CreateSut(nameof(GetAsync_decrypts_sensitive_value));

        var plainJson = "\"secret-api-key-12345\"";
        var plaintextBytes = Encoding.UTF8.GetBytes(plainJson);
        var ciphertext = encryptor.Encrypt(plaintextBytes);
        var base64 = Convert.ToBase64String(ciphertext);
        var sentinelJson = $"{{\"$enc\":\"{base64}\"}}";

        InsertRaw(db, "settings", "api-key", sentinelJson, sensitive: true);

        var result = await store.GetAsync<string>("settings", "api-key");

        result.Should().Be("secret-api-key-12345");
        knownSecrets.Mask("secret-api-key-12345").Should().Be("***");
    }

    [Fact]
    public async Task GetCategoryAsync_returns_all_keys_for_category()
    {
        var (store, _, db, _) = CreateSut(nameof(GetCategoryAsync_returns_all_keys_for_category));

        InsertRaw(db, "obj", "a", "\"value-a\"", sensitive: false);
        InsertRaw(db, "obj", "b", "42", sensitive: false);
        InsertRaw(db, "other", "x", "\"ignored\"", sensitive: false);

        var result = await store.GetCategoryAsync("obj");

        result.Should().HaveCount(2);
        result.Should().ContainKey("a");
        result.Should().ContainKey("b");
        result.Should().NotContainKey("x");
        result["a"].GetString().Should().Be("value-a");
        result["b"].GetInt32().Should().Be(42);
    }

    [Fact]
    public async Task GetCategoryAsync_does_not_decrypt_sensitive_values()
    {
        var (store, encryptor, db, _) = CreateSut(nameof(GetCategoryAsync_does_not_decrypt_sensitive_values));

        var plainJson = "\"my-secret\"";
        var ciphertext = encryptor.Encrypt(Encoding.UTF8.GetBytes(plainJson));
        var base64 = Convert.ToBase64String(ciphertext);
        var sentinelJson = $"{{\"$enc\":\"{base64}\"}}";

        InsertRaw(db, "cat", "secret-key", sentinelJson, sensitive: true);
        InsertRaw(db, "cat", "plain-key", "\"plain-value\"", sensitive: false);

        var result = await store.GetCategoryAsync("cat");

        result.Should().ContainKey("secret-key");
        var sensitiveElement = result["secret-key"];
        sensitiveElement.ValueKind.Should().Be(JsonValueKind.Object,
            "sensitive values are returned as the $enc wrapper object, not decrypted.");
        sensitiveElement.TryGetProperty("$enc", out _).Should().BeTrue(
            "the $enc sentinel key must be present in the returned element.");

        result["plain-key"].GetString().Should().Be("plain-value");
    }

    [Fact]
    public async Task GetCategoryAsync_returns_empty_when_no_keys()
    {
        var (store, _, _, _) = CreateSut(nameof(GetCategoryAsync_returns_empty_when_no_keys));

        var result = await store.GetCategoryAsync("nonexistent");

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAsync_throws_when_category_null_or_empty()
    {
        var (store, _, _, _) = CreateSut(nameof(GetAsync_throws_when_category_null_or_empty));

        var action1 = async () => await store.GetAsync<string>(null!, "key");
        var action2 = async () => await store.GetAsync<string>("", "key");

        await action1.Should().ThrowAsync<ArgumentException>();
        await action2.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task GetAsync_throws_when_key_null_or_empty()
    {
        var (store, _, _, _) = CreateSut(nameof(GetAsync_throws_when_key_null_or_empty));

        var action1 = async () => await store.GetAsync<string>("category", null!);
        var action2 = async () => await store.GetAsync<string>("category", "");

        await action1.Should().ThrowAsync<ArgumentException>();
        await action2.Should().ThrowAsync<ArgumentException>();
    }
}
