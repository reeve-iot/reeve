using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginSensitiveConfigMigrationPass
{
    public static async Task RunFactoryBestEffortAsync(
        IPluginFactory factory,
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string[] sensitiveFields;
        try
        {
            sensitiveFields = factory.ConfigurationSchema
                .Where(field => field.Sensitive)
                .Select(field => field.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(
                "Could not read sensitive configuration fields for plugin type {PluginTypeId} ({FailureType}); continuing activation.",
                factory.PluginTypeId, ex.GetType().Name);
            return;
        }

        if (sensitiveFields.Length == 0)
            return;

        try
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<PluginSensitiveConfigMigrator>()
                .EncryptAsync(factory.PluginTypeId, sensitiveFields, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(
                "Best-effort sensitive configuration migration for plugin type {PluginTypeId} failed ({FailureType}); activation continues and a later activation will retry it.",
                factory.PluginTypeId, ex.GetType().Name);
        }
    }
}
