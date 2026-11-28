using Reeve.Application.Secrets;
using Reeve.Application.Auditing;
using Reeve.Infrastructure.Secrets;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations;

public sealed class ResolvedIntegrationSettingsStore(IntegrationSettingsStore inner, ISecretResolver resolver, IAuditWriter auditWriter, Reeve.Infrastructure.Plugins.PluginRegistry pluginRegistry) : IIntegrationSettingsStore
{
    public async Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        var config = await inner.GetInstanceConfigAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var metadata = await inner.GetSecretFieldMetadataAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var factory = metadata is null ? null : pluginRegistry.Find(metadata.Value.PluginTypeId);
        return await ResolvePluginConfigAsync(instanceId, config, factory?.ConfigurationSchema,
                metadata?.RecordedNames, resolver, auditWriter, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyDictionary<string, string>> ResolvePluginConfigAsync(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        IReadOnlyCollection<PluginConfigField>? schema,
        IEnumerable<string>? recordedFields,
        ISecretResolver resolver,
        IAuditWriter auditWriter,
        CancellationToken cancellationToken)
    {
        var sensitiveFields = Reeve.Infrastructure.Secrets.SecretBearingFields.Of(schema, recordedFields).Names;
        var result = new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config.Where(pair => SecretReferenceParser.IsReference(pair.Value)))
        {
            try
            {
                if (!sensitiveFields.Contains(pair.Key))
                    throw new SecretProviderException(SecretProviderFailureKind.InvalidReference,
                        $"Secret reference '{pair.Value}' is not allowed in field '{pair.Key}'.");
                result[pair.Key] = (await resolver.ResolveAsync(pair.Value[4..], cancellationToken).ConfigureAwait(false)).Value;
            }
            catch (SecretProviderException ex)
            {
                await auditWriter.WriteAsync(new AuditEntry(null, "secrets.resolve_failed", "PluginInstance", instanceId,
                    new { reference = pair.Value, failure = ex.Kind.ToString() }), cancellationToken).ConfigureAwait(false);
                throw;
            }
        }
        return result;
    }

    public Task SaveInstanceConfigAsync(Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
    {
        return SaveInstanceConfigCoreAsync(instanceId, config, sensitiveFieldNames, updatedAtUtc, cancellationToken);
    }

    private async Task SaveInstanceConfigCoreAsync(Guid instanceId, IReadOnlyDictionary<string, string> config,
        IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        await inner.ExecuteCoordinatedWriteAsync(instanceId, async (_, ct) =>
        {
            var prior = await inner.GetRawInstanceConfigAsync(instanceId, ct).ConfigureAwait(false);
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in config)
            {
                string? readable = null;
                if (prior.TryGetValue(pair.Key, out var stored) && SecretReferenceParser.IsReference(stored)
                    && resolver is CachedSecretResolver cached && cached.TryGetCachedValue(stored[4..], out var resolved))
                    readable = resolved.Value;
                var merge = SecretReferenceMerge.Merge(prior.GetValueOrDefault(pair.Key), pair.Value, readable);
                if (merge.StoredValue is not null) merged[pair.Key] = merge.StoredValue;
            }
            if (!PluginWriteAuthority.CanWriteInstanceReferences(prior, merged))
                throw new InvalidOperationException("Secret references can only be changed through the authorized plugin management path.");
            await inner.SaveInstanceConfigAsync(instanceId, merged, sensitiveFieldNames, updatedAtUtc, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }
    public Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
        => inner.ExecuteCoordinatedWriteAsync(instanceId, async (_, ct) =>
        {
            var prior = await inner.GetRawInstanceConfigAsync(instanceId, ct).ConfigureAwait(false);
            if (!PluginWriteAuthority.CanDeleteInstanceConfig(prior))
                throw new InvalidOperationException("Secret references can only be unbound through the authorized plugin management path.");
            await inner.DeleteInstanceConfigAsync(instanceId, ct).ConfigureAwait(false);
        }, cancellationToken);
    public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
        => PluginWriteAuthority.IsInstanceSettingsValueKey(integrationKey, settingKey)
            ? Task.FromException(new InvalidOperationException("Plugin code cannot write instance settings through the raw value API."))
            : inner.SaveValueAsync(integrationKey, settingKey, value, updatedAtUtc, cancellationToken);
    public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken)
        => PluginWriteAuthority.IsInstanceSettingsValueKey(integrationKey, settingKey)
            ? Task.FromException<TValue?>(new InvalidOperationException("Plugin code must read instance settings through the resolved config API."))
            : inner.GetValueAsync<TValue>(integrationKey, settingKey, cancellationToken);

}
