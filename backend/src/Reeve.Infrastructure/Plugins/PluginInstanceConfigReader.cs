using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed record PluginInstanceConfig(
    IReadOnlyDictionary<string, string> Config, InstanceConfigReadResult Read, string? SensitiveFieldNamesJson);

internal sealed class PluginInstanceConfigReader(PluginInstanceManager owner, Guid instanceId, string pluginTypeId)
{
    internal async Task<PluginInstanceConfig> ReadAsync(
        IPluginFactory factory, string[] sensitiveFields, CancellationToken cancellationToken)
    {
        if (sensitiveFields.Length > 0)
        {
            using var migrationScope = owner.ScopeFactory.CreateScope();
            await migrationScope.ServiceProvider.GetRequiredService<PluginSensitiveConfigMigrator>()
                .EncryptInstanceAsync(instanceId, pluginTypeId, sensitiveFields, cancellationToken)
                .ConfigureAwait(false);
        }

        InstanceConfigReadResult configRead;
        string? instanceSensitiveFieldNamesJson;
        using (var configScope = owner.ScopeFactory.CreateScope())
        {
            var dbContext = configScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var settingsStore = configScope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>();
            configRead = await settingsStore.ReadInstanceConfigAsync(instanceId, cancellationToken).ConfigureAwait(false);
            instanceSensitiveFieldNamesJson = await dbContext.PluginInstances.AsNoTracking()
                .Where(pi => pi.Id == instanceId)
                .Select(pi => pi.SensitiveFieldNamesJson)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        var config = configRead.Config;
        if (config.Values.Any(value => SecretReferenceParser.IsReference(value)))
        {
            config = await ResolveSecretReferencesAsync(factory, config, instanceSensitiveFieldNamesJson, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            owner.SecretWaits.Clear(instanceId);
        }

        return new PluginInstanceConfig(config, configRead, instanceSensitiveFieldNamesJson);
    }

    private async Task<IReadOnlyDictionary<string, string>> ResolveSecretReferencesAsync(
        IPluginFactory factory, IReadOnlyDictionary<string, string> config, string? instanceSensitiveFieldNamesJson,
        CancellationToken cancellationToken)
    {
        var secretResolver = owner.ScopeFactory.CreateScope();
        try
        {
            var resolver = secretResolver.ServiceProvider.GetRequiredService<ISecretResolver>();
            var sensitive = Reeve.Infrastructure.Secrets.SecretBearingFields.Of(factory.ConfigurationSchema,
                PluginSensitiveFields.Union(null, instanceSensitiveFieldNamesJson)).Names;
            var nonSensitiveReference = config.FirstOrDefault(pair => SecretReferenceParser.IsReference(pair.Value)
                && !sensitive.Contains(pair.Key));
            var failingReference = string.IsNullOrEmpty(nonSensitiveReference.Value)
                ? "ref:unknown" : nonSensitiveReference.Value;
            try
            {
                var resolved = await SecretReferenceMerge.ResolveAsync(
                    config, sensitive,
                    async (reference, ct) =>
                    {
                        if (string.IsNullOrEmpty(nonSensitiveReference.Value))
                            failingReference = "ref:" + reference;
                        return (await resolver.ResolveAsync(reference, ct).ConfigureAwait(false)).Value;
                    },
                    cancellationToken).ConfigureAwait(false);
                owner.SecretWaits.Clear(instanceId);
                return resolved;
            }
            catch (SecretProviderException ex)
            {
                await RecordSecretWaitAsync(secretResolver, failingReference, ex, cancellationToken).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            secretResolver.Dispose();
        }
    }

    private async Task RecordSecretWaitAsync(
        IServiceScope secretResolver, string failingReference, SecretProviderException ex, CancellationToken cancellationToken)
    {
        var failure = owner.SecretWaits.RecordFailure(instanceId, failingReference, ex.Kind, owner.Clock.UtcNow);
        var reason = failure.State.Reason;
        owner.FaultedPlugins[instanceId] = new StandingFault(pluginTypeId, reason);
        if (failure.ReasonChanged)
        {
            var audit = secretResolver.ServiceProvider.GetRequiredService<Reeve.Application.Auditing.IAuditWriter>();
            await audit.WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, "secrets.resolve_failed", PluginInstanceManager.PluginInstanceEntityType, instanceId,
                new { reference = failingReference, failure = ex.Kind.ToString() }), cancellationToken).ConfigureAwait(false);
        }
    }
}
