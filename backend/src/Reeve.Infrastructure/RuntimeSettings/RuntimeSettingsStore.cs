using System.Text;
using System.Text.Json;
using Reeve.Application.Abstractions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.RuntimeSettings;

internal sealed class RuntimeSettingsStore : IRuntimeSettingsStore
{
    internal const string EncSentinelKey = "$enc";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly ReeveDbContext _dbContext;
    private readonly RuntimeSettingsEncryptor _encryptor;
    private readonly TimeProvider _timeProvider;
    private readonly IKnownSecretRegistry _knownSecrets;

    public RuntimeSettingsStore(
        ReeveDbContext dbContext,
        RuntimeSettingsEncryptor encryptor,
        IKnownSecretRegistry knownSecrets,
        TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _encryptor = encryptor ?? throw new ArgumentNullException(nameof(encryptor));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _knownSecrets = knownSecrets ?? throw new ArgumentNullException(nameof(knownSecrets));
    }

    public async Task<T?> GetAsync<T>(string category, string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(category);
        ArgumentException.ThrowIfNullOrEmpty(key);

        var row = await _dbContext.RuntimeSettings
            .AsNoTracking()
            .Where(e => e.Category == category && e.Key == key)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            return default;
        }

        var json = DecodeValue(row.Value, row.Sensitive);
        if (row.Sensitive)
        {
            using var secret = JsonDocument.Parse(json);
            RegisterStrings($"runtime-settings:{category}:{key}", secret.RootElement);
        }
        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    public async Task SetAsync<T>(string category, string key, T value, bool sensitive = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(category);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull((object?)value);

        var jsonValue = EncodeValue(value, sensitive);
        if (sensitive)
        {
            using var secret = JsonDocument.Parse(JsonSerializer.Serialize(value, JsonOptions));
            RegisterStrings($"runtime-settings:{category}:{key}", secret.RootElement);
        }
        var now = _timeProvider.GetUtcNow();

        await _dbContext.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO core.runtime_settings (category, key, value, sensitive, updated_utc, updated_by)
            VALUES ({category}, {key}, {jsonValue}::jsonb, {sensitive}, {now}, NULL)
            ON CONFLICT (category, key) DO UPDATE
            SET value       = EXCLUDED.value,
                sensitive   = EXCLUDED.sensitive,
                updated_utc = EXCLUDED.updated_utc,
                updated_by  = EXCLUDED.updated_by
            """,
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, JsonElement>> GetCategoryAsync(string category, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(category);

        var rows = await _dbContext.RuntimeSettings
            .AsNoTracking()
            .Where(e => e.Category == category)
            .OrderBy(e => e.Key)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new Dictionary<string, JsonElement>(rows.Count, StringComparer.Ordinal);
        foreach (var row in rows)
        {
            result[row.Key] = JsonDocument.Parse(row.Value).RootElement.Clone();
        }

        return result;
    }

    public async Task DeleteAsync(string category, string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(category);
        ArgumentException.ThrowIfNullOrEmpty(key);

        await _dbContext.RuntimeSettings
            .Where(e => e.Category == category && e.Key == key)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
    }

    private string EncodeValue<T>(T value, bool sensitive)
    {
        var json = JsonSerializer.Serialize(value, JsonOptions);

        if (!sensitive)
        {
            return json;
        }

        var plaintextBytes = Encoding.UTF8.GetBytes(json);
        var ciphertext = _encryptor.Encrypt(plaintextBytes);
        var base64 = Convert.ToBase64String(ciphertext);

        return JsonSerializer.Serialize(
            new Dictionary<string, string> { [EncSentinelKey] = base64 },
            JsonOptions);
    }

    private string DecodeValue(string rawJson, bool sensitive)
    {
        if (!sensitive)
        {
            return rawJson;
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(EncSentinelKey, out var encProp) &&
            encProp.ValueKind == JsonValueKind.String)
        {
            var base64 = encProp.GetString()!;
            var ciphertext = Convert.FromBase64String(base64);
            var plaintextBytes = _encryptor.Decrypt(ciphertext);
            return Encoding.UTF8.GetString(plaintextBytes);
        }

        return rawJson;
    }

    private void RegisterStrings(string sourceKey, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                _knownSecrets.Register(sourceKey, element.GetString());
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    RegisterStrings($"{sourceKey}:{property.Name}", property.Value);
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                    RegisterStrings($"{sourceKey}:{index++}", item);
                break;
        }
    }
}
