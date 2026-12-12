using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public class PluginSensitiveConfigMigrator(
    ReeveDbContext db,
    IDataProtectionProvider dataProtectionProvider,
    ILogger<PluginSensitiveConfigMigrator> logger)
{
    private const string ProtectedPrefix = "enc:";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task EncryptAsync(string pluginTypeId, IReadOnlyCollection<string> sensitiveFieldNames, CancellationToken ct)
    {
        var ids = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId == pluginTypeId)
            .Select(instance => instance.Id)
            .OrderBy(id => id)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var id in ids)
        {
            try
            {
                await EncryptInstanceAsync(id, pluginTypeId, sensitiveFieldNames, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not protect stored sensitive configuration for plugin instance {InstanceId}; that instance will not start until migration succeeds.", id);
            }
        }
    }

    public virtual async Task EncryptInstanceAsync(Guid instanceId, string pluginTypeId, IReadOnlyCollection<string> sensitiveFieldNames, CancellationToken ct)
    {
        var sensitive = new HashSet<string>(sensitiveFieldNames, StringComparer.OrdinalIgnoreCase);
        if (sensitive.Count == 0)
            return;

        var protector = dataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            var instance = await db.PluginInstances
                .FromSql($"SELECT * FROM integration.plugin_instances WHERE \"Id\" = {instanceId} FOR NO KEY UPDATE")
                .AsNoTracking()
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (instance is null || instance.PluginTypeId != pluginTypeId)
            {
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            var row = await db.IntegrationSettings
                .FromSql($"SELECT * FROM integration.integration_settings WHERE \"IntegrationKey\" = {instanceId.ToString("N")} AND \"SettingKey\" = 'settings' FOR UPDATE")
                .AsNoTracking()
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            var expected = row is not null
                ? await EncryptRowAsync(row, sensitive, protector, ct).ConfigureAwait(false)
                : new List<(string Key, string Value)>();

            var merged = PluginSensitiveFields.Merge(instance.SensitiveFieldNamesJson, sensitive)!;
            if (!string.Equals(merged, instance.SensitiveFieldNamesJson, StringComparison.Ordinal))
            {
                await db.PluginInstances.Where(item => item.Id == instanceId)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(item => item.SensitiveFieldNamesJson, merged)
                        .SetProperty(item => item.UpdatedAtUtc, DateTimeOffset.UtcNow), ct)
                    .ConfigureAwait(false);
            }

            await VerifyEncryptedAsync(expected, row, protector, ct).ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception rollbackError)
            {
                logger.LogWarning(rollbackError, "Rollback failed while protecting configuration for plugin instance {InstanceId}.", instanceId);
            }
            logger.LogError(ex, "Could not protect stored sensitive configuration for plugin instance {InstanceId}; activation must wait for a successful retry.", instanceId);
            if (ex is OperationCanceledException)
                throw;
            throw new InvalidOperationException("Stored sensitive configuration could not be protected.", ex);
        }
    }

    private async Task<List<(string Key, string Value)>> EncryptRowAsync(
        IntegrationSetting row, HashSet<string> sensitive, IDataProtector protector, CancellationToken ct)
    {
        var changed = false;
        var expected = new List<(string Key, string Value)>();
        var config = JsonSerializer.Deserialize<Dictionary<string, string>>(row.ValueJson, JsonOptions)
            ?? new Dictionary<string, string>();
        foreach (var key in config.Keys.Where(sensitive.Contains).ToArray())
        {
            var value = config[key];
            if (string.IsNullOrWhiteSpace(value)
                || value.StartsWith(ProtectedPrefix, StringComparison.Ordinal)
                || Reeve.Infrastructure.Integrations.IntegrationSettingsStore.IsSecretReference(value))
                continue;

            var ciphertext = protector.Protect(value);
            if (!string.Equals(protector.Unprotect(ciphertext), value, StringComparison.Ordinal))
                throw new InvalidOperationException("Sensitive configuration verification failed.");
            expected.Add((key, value));
            config[key] = ProtectedPrefix + ciphertext;
            changed = true;
        }

        if (changed)
        {
            var json = JsonSerializer.Serialize(config, JsonOptions);
            // Encrypts plaintext secrets in place; configuration and revision are unchanged
            await db.IntegrationSettings.Where(item => item.Id == row.Id)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.ValueJson, json)
                    .SetProperty(item => item.UpdatedAtUtc, DateTimeOffset.UtcNow), ct)
                .ConfigureAwait(false);
        }

        return expected;
    }

    private async Task VerifyEncryptedAsync(
        List<(string Key, string Value)> expected, IntegrationSetting? row, IDataProtector protector, CancellationToken ct)
    {
        foreach (var (key, original) in expected)
        {
            var saved = await db.IntegrationSettings.AsNoTracking()
                .Where(item => item.Id == row!.Id)
                .Select(item => item.ValueJson)
                .SingleAsync(ct).ConfigureAwait(false);
            var config = JsonSerializer.Deserialize<Dictionary<string, string>>(saved, JsonOptions)!;
            if (!config.TryGetValue(key, out var stored)
                || !stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal)
                || !string.Equals(protector.Unprotect(stored[ProtectedPrefix.Length..]), original, StringComparison.Ordinal))
                throw new InvalidOperationException("Sensitive configuration database verification failed.");
        }
    }
}
