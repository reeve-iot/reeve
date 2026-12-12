using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Configuration;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Observability;

using Reeve.Application.Secrets;
namespace Reeve.Infrastructure.Integrations;

public sealed class IntegrationSettingsStore : IIntegrationSettingsStore, IInstanceConfigReader, IInstanceConfigWriter
{
    private const string SettingsKey = "settings";
    private const string ProtectedPrefix = OidcSettingsResolver.ProtectedPrefix;
    private const string UnreadableSecretSentinel = "***";
    private static readonly ConcurrentDictionary<(Guid InstanceId, string FieldName), byte> WarnedUnreadableFields = new();
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly ReeveDbContext dbContext;
    private readonly IDataProtectionProvider dataProtectionProvider;
    private readonly ILogger<IntegrationSettingsStore> logger;
    private readonly IKnownSecretRegistry knownSecrets;
    private readonly IInstanceConfigWriteCoordinator writeCoordinator;
    private readonly IOidcSettingsPersistence oidcSettingsPersistence;
    private readonly OidcSettingsResolver oidcResolver;

    private IDataProtector? dataProtector;

    public IntegrationSettingsStore(ReeveDbContext dbContext, IDataProtectionProvider dataProtectionProvider,
        ILogger<IntegrationSettingsStore> logger, IKnownSecretRegistry knownSecrets,
        IInstanceConfigWriteCoordinator writeCoordinator, IConfigChangeWriter configWriter)
        : this(dbContext, dataProtectionProvider, logger, knownSecrets, writeCoordinator,
            new EfOidcSettingsPersistence(dbContext, configWriter))
    {
    }

    internal IntegrationSettingsStore(ReeveDbContext dbContext, IDataProtectionProvider dataProtectionProvider,
        ILogger<IntegrationSettingsStore> logger, IKnownSecretRegistry knownSecrets,
        IInstanceConfigWriteCoordinator writeCoordinator,
        IOidcSettingsPersistence oidcSettingsPersistence)
    {
        this.dbContext = dbContext;
        this.logger = logger;
        this.dataProtectionProvider = dataProtectionProvider ?? throw new InvalidOperationException("Data protection must be configured before integration settings can be used.");
        this.knownSecrets = knownSecrets;
        this.writeCoordinator = writeCoordinator ?? throw new ArgumentNullException(nameof(writeCoordinator));
        this.oidcSettingsPersistence = oidcSettingsPersistence;
        oidcResolver = new OidcSettingsResolver(dataProtectionProvider, logger, knownSecrets);
    }

    private IDataProtector DataProtector => dataProtector ??= dataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");

    internal Task ExecuteCoordinatedWriteAsync(
        Guid instanceId,
        Func<IReadOnlyCollection<string>, CancellationToken, Task> write,
        CancellationToken cancellationToken)
        => writeCoordinator.ExecuteAsync(instanceId, write, cancellationToken);

    internal async Task<StoredOidcSettings> GetOidcAsync(CancellationToken cancellationToken = default)
    {
        var value = await oidcSettingsPersistence.GetAsync<StoredOidcSettings>("oidc", SettingsKey, cancellationToken);
        if (value is null)
        {
            return new StoredOidcSettings(false, false, []);
        }

        return oidcResolver.Resolve(value);
    }

    internal async Task<OidcSettingsResponse> GetOidcResponseAsync(CancellationToken cancellationToken = default)
    {
        var value = await GetOidcAsync(cancellationToken);
        return new OidcSettingsResponse(value.Enabled, value.DisableLocalLogin,
            value.Providers.Select(MapProvider).ToArray());
    }

    internal async Task SaveOidcAsync(UpdateOidcSettingsRequest request, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
    {
        var rawExisting = await oidcSettingsPersistence.GetAsync<StoredOidcSettings>("oidc", SettingsKey, cancellationToken);
        var existing = await GetOidcAsync(cancellationToken);
        var submittedProviders = request.Providers.Select(provider => (Provider: provider, Id: provider.Id ?? Guid.NewGuid())).ToArray();
        var existingById = existing.Providers.ToDictionary(entity => entity.Id);
        var rawById = rawExisting?.Providers.ToDictionary(entity => entity.Id) ?? [];
        var providers = submittedProviders
            .Select(submitted =>
            {
                var provider = submitted.Provider;
                var id = submitted.Id;
                existingById.TryGetValue(id, out var current);
                rawById.TryGetValue(id, out var rawCurrent);
                var secret = string.IsNullOrWhiteSpace(provider.ClientSecret) ? current?.ClientSecret : provider.ClientSecret.Trim();
                var preserveCiphertext = rawCurrent?.ClientSecret?.StartsWith(ProtectedPrefix, StringComparison.Ordinal) == true &&
                    string.IsNullOrWhiteSpace(provider.ClientSecret);
                if (!string.IsNullOrWhiteSpace(secret))
                    knownSecrets.Register($"oidc:{id:D}:client-secret", secret);
                return new StoredOidcProvider(
                    id,
                    NormalizeRequired(provider.Name, nameof(provider.Name)),
                    NormalizeRequired(provider.Issuer, nameof(provider.Issuer)),
                    NormalizeMetadataAddress(provider.Issuer, provider.MetadataAddress),
                    NormalizeRequired(provider.AuthorizationEndpoint, nameof(provider.AuthorizationEndpoint)),
                    NormalizeRequired(provider.TokenEndpoint, nameof(provider.TokenEndpoint)),
                    NormalizeRequired(provider.ClientId, nameof(provider.ClientId)),
                    preserveCiphertext ? rawCurrent!.ClientSecret : ProtectOptional(secret, allowReference: false),
                    string.IsNullOrWhiteSpace(provider.Scope) ? "openid profile email" : provider.Scope.Trim(),
                    string.IsNullOrWhiteSpace(provider.CallbackPath) ? "/oidc/callback" : provider.CallbackPath.Trim(),
                    provider.AutoProvisionUsers,
                    provider.UseIdpRoles,
                    NormalizeOptional(provider.RolesClaimName),
                    provider.TrustEmailForLinking,
                    provider.SkipTwoFactor);
            })
            .ToArray();

        var updated = new StoredOidcSettings(request.Enabled, request.DisableLocalLogin, providers);
        if (rawExisting is null || JsonSerializer.Serialize(rawExisting, SerializerOptions) != JsonSerializer.Serialize(updated, SerializerOptions))
            await oidcSettingsPersistence.SaveAsync("oidc", SettingsKey, updated, updatedAtUtc, cancellationToken);
    }

    internal interface IOidcSettingsPersistence
    {
        Task<TValue?> GetAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken);
        Task SaveAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken);
    }

    private sealed class EfOidcSettingsPersistence(ReeveDbContext dbContext, IConfigChangeWriter configWriter) : IOidcSettingsPersistence
    {
        public async Task<TValue?> GetAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken)
        {
            var entity = await dbContext.IntegrationSettings.SingleOrDefaultAsync(
                setting => setting.IntegrationKey == integrationKey && setting.SettingKey == settingKey, cancellationToken);
            return entity is null ? default : JsonSerializer.Deserialize<TValue>(entity.ValueJson, SerializerOptions);
        }

        public async Task SaveAsync<TValue>(string integrationKey, string settingKey, TValue value,
            DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
        {
            var json = JsonSerializer.Serialize(value, SerializerOptions);
            await configWriter.WriteAsync([new ChangeEntry("oidc")], async () =>
            {
                var entity = await dbContext.IntegrationSettings.SingleOrDefaultAsync(
                    setting => setting.IntegrationKey == integrationKey && setting.SettingKey == settingKey, cancellationToken);
                if (entity is null)
                    dbContext.IntegrationSettings.Add(new IntegrationSetting(Guid.NewGuid(), integrationKey, settingKey, json, updatedAtUtc));
                else
                    entity.UpdateValue(json, updatedAtUtc);
                await dbContext.SaveChangesAsync(cancellationToken);
            }, cancellationToken);
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var result = await ReadInstanceConfigAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (result.UnreadableFields.Count > 0)
        {
            throw new InvalidOperationException(
                $"Plugin instance {instanceId} has unreadable secret field(s): {string.Join(", ", result.UnreadableFields)}. Re-enter them or restore the data-protection key ring.");
        }
        return result.Config;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetRawInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var value = await GetValueAsync<Dictionary<string, string>>(instanceId.ToString("N"), SettingsKey, cancellationToken).ConfigureAwait(false);
        return value is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<StoredSecretMatchOutcome> ReplaceStoredSecretWithReferenceAsync(
        Guid instanceId, string fieldName, string reference, string resolvedValue, Guid actorUserId,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
    {
        var key = instanceId.ToString("N");
        var result = StoredSecretMatchOutcome.NotStoredValue;
        await writeCoordinator.ExecuteAsync(instanceId, async (_, ct) =>
        {
            result = await ReplaceStoredSecretCoreAsync(instanceId, key, fieldName, reference, resolvedValue, actorUserId, updatedAtUtc, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<StoredSecretMatchOutcome> ReplaceStoredSecretCoreAsync(
        Guid instanceId, string key, string fieldName, string reference, string resolvedValue, Guid actorUserId,
        DateTimeOffset updatedAtUtc, CancellationToken ct)
    {
        var result = StoredSecretMatchOutcome.NotStoredValue;
        var row = await dbContext.IntegrationSettings.AsNoTracking().SingleOrDefaultAsync(
            setting => setting.IntegrationKey == key && setting.SettingKey == SettingsKey, ct).ConfigureAwait(false);
        if (row is null) return result;

        var storedValues = JsonSerializer.Deserialize<Dictionary<string, string>>(row.ValueJson, SerializerOptions);
        var values = storedValues is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(storedValues, StringComparer.OrdinalIgnoreCase);
        if (!values.TryGetValue(fieldName, out var storedRaw)) return result;
        var normalized = NormalizeOptional(storedRaw);
        var storedValue = normalized is not null && normalized.StartsWith(ProtectedPrefix, StringComparison.Ordinal)
            ? TryUnprotect(normalized[ProtectedPrefix.Length..])
            : normalized;
        if (storedValue is not null)
            knownSecrets.Register($"integration:{instanceId:D}:{fieldName}", storedValue);
        result = StoredSecretMatchGuard.Evaluate(storedValue, resolvedValue);
        if (result != StoredSecretMatchOutcome.Match) return result;

        values[fieldName] = ProtectOptional(reference) ?? reference;
        var json = JsonSerializer.Serialize(values, SerializerOptions);
        // An instance's settings row is read when the instance starts, not by a reconciler.
        var updated = await dbContext.IntegrationSettings
            .Where(setting => setting.Id == row.Id && setting.ValueJson == row.ValueJson)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(setting => setting.ValueJson, json)
                .SetProperty(setting => setting.UpdatedAtUtc, updatedAtUtc), ct).ConfigureAwait(false);
        if (updated != 1)
        {
            result = StoredSecretMatchOutcome.ConcurrentChange;
            return result;
        }
        foreach (var stale in dbContext.ChangeTracker.Entries<IntegrationSetting>().Where(entry => entry.Entity.Id == row.Id).ToList())
            stale.State = EntityState.Detached;

        dbContext.AuditEntries.Add(new Reeve.Domain.Entities.AuditEntry(
            Guid.NewGuid(), actorUserId, "secrets.bind", "PluginInstance",
            $"secrets.bind on PluginInstance ({instanceId})",
            JsonSerializer.Serialize(new { field = fieldName, reference }), updatedAtUtc));
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);

        return result;
    }

    private string? TryUnprotect(string payload)
    {
        try { return string.IsNullOrWhiteSpace(payload) ? string.Empty : DataProtector.Unprotect(payload); }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    public async Task<InstanceConfigReadResult> GetInstanceConfigForEditAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var result = await ReadInstanceConfigAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var config = new Dictionary<string, string>(result.Config, StringComparer.OrdinalIgnoreCase);
        foreach (var fieldName in result.UnreadableFields)
        {
            config[fieldName] = UnreadableSecretSentinel;
        }
        return new InstanceConfigReadResult(config, result.UnreadableFields, result.ProtectedFields);
    }

    internal async Task<(string PluginTypeId, IReadOnlySet<string> RecordedNames)?> GetSecretFieldMetadataAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var row = await dbContext.PluginInstances.AsNoTracking().Where(instance => instance.Id == instanceId)
            .Select(instance => new { instance.PluginTypeId, instance.SensitiveFieldNamesJson })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return row is null ? null : (row.PluginTypeId,
            new HashSet<string>(Reeve.Infrastructure.Plugins.PluginSensitiveFields.Union(null, row.SensitiveFieldNamesJson), StringComparer.OrdinalIgnoreCase));
    }

    public async Task<InstanceConfigReadResult> ReadInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var value = await GetValueAsync<Dictionary<string, string>>(instanceId.ToString("N"), SettingsKey, cancellationToken)
            .ConfigureAwait(false);
        var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var protectedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (value is null)
        {
            return new InstanceConfigReadResult(config, unreadable, protectedFields);
        }

        foreach (var pair in value)
        {
            var normalized = NormalizeOptional(pair.Value);
            if (normalized is null || !normalized.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            {
                config[pair.Key] = normalized ?? string.Empty;
                continue;
            }

            var payload = normalized[ProtectedPrefix.Length..];
            protectedFields.Add(pair.Key);
            try
            {
                config[pair.Key] = string.IsNullOrWhiteSpace(payload) ? string.Empty : DataProtector.Unprotect(payload);
                knownSecrets.Register($"integration:{instanceId:D}:{pair.Key}", config[pair.Key]);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                unreadable.Add(pair.Key);
                if (WarnedUnreadableFields.TryAdd((instanceId, pair.Key.ToUpperInvariant()), 0))
                {
                    logger.LogWarning("Plugin instance {InstanceId} sensitive field {FieldName} cannot be decrypted; re-enter it or restore the data-protection key ring.", instanceId, pair.Key);
                }
            }
        }
        return new InstanceConfigReadResult(config, unreadable, protectedFields);
    }

    public async Task SaveInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
    {
        var sensitiveKeys = sensitiveFieldNames is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(sensitiveFieldNames, StringComparer.OrdinalIgnoreCase);
        await writeCoordinator.ExecuteAsync(instanceId, (persistedSensitiveNames, ct) =>
            SaveInstanceConfigCoreAsync(instanceId, config, sensitiveKeys, persistedSensitiveNames, updatedAtUtc, ct), cancellationToken).ConfigureAwait(false);
        foreach (var warned in WarnedUnreadableFields.Keys.Where(key => key.InstanceId == instanceId))
        {
            WarnedUnreadableFields.TryRemove(warned, out _);
        }
    }

    private async Task SaveInstanceConfigCoreAsync(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        HashSet<string> sensitiveKeys,
        IReadOnlyCollection<string> persistedSensitiveNames,
        DateTimeOffset updatedAtUtc,
        CancellationToken ct)
    {
        sensitiveKeys.UnionWith(persistedSensitiveNames);

        var existing = await dbContext.IntegrationSettings.AsNoTracking().SingleOrDefaultAsync(
            setting => setting.IntegrationKey == instanceId.ToString("N") && setting.SettingKey == SettingsKey,
            ct);
        var prior = existing is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : JsonSerializer.Deserialize<Dictionary<string, string>>(existing.ValueJson, SerializerOptions)
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, priorValue) in prior)
        {
            if (priorValue?.StartsWith(ProtectedPrefix, StringComparison.Ordinal) is true)
            {
                sensitiveKeys.Add(key);
            }
        }
        var readablePrior = sensitiveKeys.Count == 0
            ? null
            : await ReadInstanceConfigAsync(instanceId, ct).ConfigureAwait(false);
        var toStore = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config)
        {
            MergeInstanceConfigField(instanceId, pair, sensitiveKeys, prior, readablePrior, toStore);
        }

        await SaveInstanceConfigValueAsync(existing, instanceId.ToString("N"), toStore, updatedAtUtc, ct);
    }

    private void MergeInstanceConfigField(
        Guid instanceId,
        KeyValuePair<string, string> pair,
        HashSet<string> sensitiveKeys,
        Dictionary<string, string> prior,
        InstanceConfigReadResult? readablePrior,
        Dictionary<string, string> toStore)
    {
        if (!sensitiveKeys.Contains(pair.Key))
        {
            toStore[pair.Key] = pair.Value ?? string.Empty;
            return;
        }

        prior.TryGetValue(pair.Key, out var storedRaw);
        string? currentReadable = null;
        if (readablePrior is not null)
            readablePrior.Config.TryGetValue(pair.Key, out currentReadable);
        var merged = Reeve.Application.Secrets.SecretReferenceMerge.Merge(storedRaw, pair.Value, currentReadable);
        if (merged.PreserveStoredForm)
        {
            if (merged.StoredValue is not null)
                toStore[pair.Key] = merged.StoredValue;
            return;
        }

        var value = merged.StoredValue;
        if (value != UnreadableSecretSentinel && !IsSecretReference(value))
            knownSecrets.Register($"integration:{instanceId:D}:{pair.Key}", value ?? string.Empty);
        toStore[pair.Key] = ProtectOptional(value) ?? string.Empty;
    }

    public Task SaveRawInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config,
        IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
        => SaveInstanceConfigAsync(instanceId, config, sensitiveFieldNames, updatedAtUtc, cancellationToken);

    public async Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var key = instanceId.ToString("N");
        var entity = await dbContext.IntegrationSettings.SingleOrDefaultAsync(
            setting => setting.IntegrationKey == key && setting.SettingKey == SettingsKey,
            cancellationToken);

        if (entity is not null)
        {
            dbContext.IntegrationSettings.Remove(entity);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task SaveInstanceConfigValueAsync(
        IntegrationSetting? persisted,
        string integrationKey,
        IReadOnlyDictionary<string, string> value,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(value, SerializerOptions);
        if (persisted is null)
        {
            dbContext.IntegrationSettings.Add(new IntegrationSetting(Guid.NewGuid(), integrationKey, SettingsKey, json, updatedAtUtc));
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var tracked = dbContext.IntegrationSettings.Local.FirstOrDefault(row => row.Id == persisted.Id);
        if (tracked is not null)
        {
            tracked.UpdateValue(json, updatedAtUtc);
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // An instance's settings row is read when the instance starts, not by a reconciler.
        await dbContext.IntegrationSettings.Where(row => row.Id == persisted.Id)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.ValueJson, json)
                .SetProperty(row => row.UpdatedAtUtc, updatedAtUtc), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(value, SerializerOptions);
        var entity = await dbContext.IntegrationSettings.SingleOrDefaultAsync(
            setting => setting.IntegrationKey == integrationKey && setting.SettingKey == settingKey,
            cancellationToken);

        if (entity is null)
        {
            dbContext.IntegrationSettings.Add(new IntegrationSetting(Guid.NewGuid(), integrationKey, settingKey, json, updatedAtUtc));
        }
        else
        {
            entity.UpdateValue(json, updatedAtUtc);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken)
    {
        var entity = await dbContext.IntegrationSettings.SingleOrDefaultAsync(
            setting => setting.IntegrationKey == integrationKey && setting.SettingKey == settingKey,
            cancellationToken);

        return entity is null ? default : JsonSerializer.Deserialize<TValue>(entity.ValueJson, SerializerOptions);
    }

    private static OidcProviderConfigurationResponse MapProvider(StoredOidcProvider provider)
    {
        return new OidcProviderConfigurationResponse(
            provider.Id,
            provider.Name,
            provider.Issuer,
            provider.MetadataAddress,
            provider.AuthorizationEndpoint,
            provider.TokenEndpoint,
            provider.ClientId,
            provider.Scope,
            provider.CallbackPath,
            provider.AutoProvisionUsers,
            !string.IsNullOrWhiteSpace(provider.ClientSecret),
            provider.UseIdpRoles,
            provider.RolesClaimName)
        {
            TrustEmailForLinking = provider.TrustEmailForLinking,
            SkipTwoFactor = provider.SkipTwoFactor
        };
    }

    internal static bool IsSecretReference(string? value)
        => SecretReferenceParser.IsReference(value);

    private string? ProtectOptional(string? value, bool allowReference = true)
    {
        if (allowReference && IsSecretReference(value))
            return value;
        var normalized = NormalizeOptional(value);
        return normalized is null ? null : $"{ProtectedPrefix}{DataProtector.Protect(normalized)}";
    }

    internal static string NormalizeMetadataAddress(string issuer, string? metadataAddress)
    {
        var normalizedMetadata = NormalizeOptional(metadataAddress);
        if (!string.IsNullOrWhiteSpace(normalizedMetadata))
        {
            return normalizedMetadata;
        }

        var normalizedIssuer = NormalizeRequired(issuer, nameof(issuer)).TrimEnd('/');
        return $"{normalizedIssuer}/.well-known/openid-configuration";
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    internal static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    internal sealed record StoredOidcSettings(bool Enabled, bool DisableLocalLogin, IReadOnlyCollection<StoredOidcProvider> Providers);

    internal sealed record StoredOidcProvider(
        Guid Id,
        string Name,
        string Issuer,
        string MetadataAddress,
        string AuthorizationEndpoint,
        string TokenEndpoint,
        string ClientId,
        string? ClientSecret,
        string Scope,
        string CallbackPath,
        bool AutoProvisionUsers,
        bool UseIdpRoles,
        string? RolesClaimName,
        bool TrustEmailForLinking = false,
        bool SkipTwoFactor = false);
}

public sealed record InstanceConfigReadResult(
    IReadOnlyDictionary<string, string> Config,
    IReadOnlySet<string> UnreadableFields,
    IReadOnlySet<string> ProtectedFields)
{
    public HashSet<string> SensitiveFields(IEnumerable<string>? declared)
    {
        var sensitive = new HashSet<string>(declared ?? [], StringComparer.OrdinalIgnoreCase);
        sensitive.UnionWith(ProtectedFields);
        return sensitive;
    }
}

public interface IInstanceConfigReader
{
    Task<IReadOnlyDictionary<string, string>> GetRawInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default);
    Task<InstanceConfigReadResult> ReadInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default);

    Task<InstanceConfigReadResult> GetInstanceConfigForEditAsync(Guid instanceId, CancellationToken cancellationToken = default);
}

public interface IInstanceConfigWriter
{
    Task SaveRawInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config,
        IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default);
}
