using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstanceConfigMerge(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    IInstanceConfigReader rawSettingsReader,
    IInstanceConfigWriter rawSettingsWriter,
    ISecretProviderRegistry secretProviderRegistry,
    ISystemClock clock,
    IInstanceConfigWriteCoordinator configWriteCoordinator,
    PluginRegistry? pluginRegistry,
    IOptionsMonitor<SecretReferenceOptions>? secretReferenceOptions)
{
    public async Task<CommittedPluginGrant> SaveAsync(
        PluginInstallAttempt attempt, Func<CancellationToken, Task<CommittedPluginGrant>> commit, CancellationToken cancellationToken)
    {
        if (attempt.TargetInstance is not { } targetInstance || attempt.Request.Config is not { Count: > 0 } submittedConfig)
        {
            return await commit(cancellationToken);
        }

        IReadOnlyCollection<Reeve.PluginAbstractions.PluginConfigField> targetSchema = pluginRegistry?.Find(targetInstance.PluginTypeId)?.ConfigurationSchema ?? [];
        IReadOnlyDictionary<string, string>? priorConfig = null;
        IReadOnlyDictionary<string, string>? configToStore = null;
        CommittedPluginGrant? committed = null;
        await configWriteCoordinator.ExecuteAsync(targetInstance.Id, async (persistedNames, ct) =>
        {
            priorConfig = await rawSettingsReader.GetRawInstanceConfigAsync(targetInstance.Id, ct);
            configToStore = await MergeAsync(
                attempt.ActorUserId, targetInstance.Id, submittedConfig, priorConfig, targetSchema, persistedNames, ct);
            committed = await commit(ct);
        }, cancellationToken);
        await AuditBindingChangesAsync(attempt.ActorUserId, targetInstance.Id, priorConfig!, configToStore!, CancellationToken.None);
        return committed!;
    }

    private async Task<IReadOnlyDictionary<string, string>> MergeAsync(
        Guid actorUserId, Guid instanceId, IReadOnlyDictionary<string, string> submittedConfig,
        IReadOnlyDictionary<string, string> priorConfig, IReadOnlyCollection<Reeve.PluginAbstractions.PluginConfigField> targetSchema,
        IReadOnlyCollection<string> persistedNames, CancellationToken ct)
    {
        var fields = SecretBearingFields.Of(targetSchema, persistedNames);
        SecretMask.RefuseMixed(submittedConfig, fields.Names);
        var requireReferences = secretReferenceOptions?.CurrentValue.RequireReferences == true;
        IReadOnlyDictionary<string, string> priorReadableConfig = new Dictionary<string, string>();
        if (requireReferences && secretProviderRegistry.Providers.Count > 0)
            priorReadableConfig = (await rawSettingsReader.GetInstanceConfigForEditAsync(instanceId, ct)).Config;
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in submittedConfig)
        {
            priorConfig.TryGetValue(key, out var stored);
            var result = SecretReferenceMerge.Merge(stored, value);
            if (result.StoredValue is not null) merged[key] = result.StoredValue;
        }
        if (SecretReferenceMerge.HasBindingChanges(
                SecretReferenceMerge.WithNullableValues(priorConfig), SecretReferenceMerge.WithNullableValues(merged)))
            await authorizationService.EnsurePermissionAsync(actorUserId, Reeve.Domain.Permissions.PermissionCodes.SecretsBind, ct);
        RequireSecretReferencesPolicy.ValidateSubmittedValues(merged, fields.Names,
            secretReferenceOptions?.CurrentValue.RequireReferences == true, secretProviderRegistry,
            priorConfig, priorReadableConfig);
        foreach (var pair in merged.Where(pair => SecretReferenceParser.IsReference(pair.Value)))
            SecretReferenceBindingPolicy.Validate(pair.Value, pair.Key, targetSchema, secretProviderRegistry,
                fields.Names);
        await db.SaveChangesAsync(ct);
        await rawSettingsWriter.SaveRawInstanceConfigAsync(instanceId, merged,
            fields.Names, clock.UtcNow, ct);
        return merged;
    }

    private async Task AuditBindingChangesAsync(
        Guid actorUserId, Guid instanceId, IReadOnlyDictionary<string, string> priorConfig,
        IReadOnlyDictionary<string, string> configToStore, CancellationToken cancellationToken)
    {
        foreach (var key in priorConfig.Keys.Union(configToStore.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var previous = priorConfig.TryGetValue(key, out var stored) ? stored : null;
            var current = configToStore.TryGetValue(key, out var submitted) ? submitted : null;
            if (string.Equals(previous, current, StringComparison.Ordinal)) continue;
            if (SecretReferenceParser.IsReference(previous))
                await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.unbind", PluginRepositoryService.PluginInstanceEntityType, instanceId, new { field = key, reference = previous }), cancellationToken);
            if (SecretReferenceParser.IsReference(current))
                await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.bind", PluginRepositoryService.PluginInstanceEntityType, instanceId, new { field = key, reference = current }), cancellationToken);
        }
    }
}
