using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Repairs;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Repairs;

public sealed class RepairFlowHostServicesFactory(
    IServiceScopeFactory scopeFactory,
    IPluginInstanceManager pluginInstanceManager,
    IPluginHostServicesFactory hostServicesFactory,
    IPluginSystemUserResolver systemUserResolver,
    ILoggerFactory loggerFactory,
    ISystemClock systemClock,
    ISystemAlertBus? systemAlertBus = null) : IRepairFlowHostServicesFactory
{
    public async Task<IPluginHostServices> CreateAsync(Guid pluginInstanceId, CancellationToken ct = default)
    {
        var flowLogger = loggerFactory.CreateLogger($"RepairFlow.Plugin.{pluginInstanceId:N}");
        var issueRegistry = new PluginIssueRegistry(
            pluginInstanceId,
            scopeFactory,
            systemClock,
            loggerFactory.CreateLogger($"RepairFlow.Plugin.{pluginInstanceId:N}.IssueRegistry"),
            systemAlertBus);

        var pluginTypeId = await pluginInstanceManager
            .GetPluginTypeIdAsync(pluginInstanceId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Cannot create repair flow services for plugin instance {pluginInstanceId}: " +
                $"PluginTypeId is unrecoverable. The instance row is missing or corrupt.");

        var systemUserId = await systemUserResolver.GetSystemUserIdAsync(ct).ConfigureAwait(false);
        var (repositoryId, requestedPermissions) = await ResolveRequestedAsync(pluginTypeId, ct).ConfigureAwait(false);

        return await hostServicesFactory.CreateAsync(
            new PluginHostServicesContext(
                PluginHostServicesFlow.Repair,
                InstanceId: pluginInstanceId,
                IdIsPluginInstance: true,
                RepositoryId: repositoryId,
                PluginTypeId: pluginTypeId,
                Requested: requestedPermissions,
                SystemUserId: systemUserId,
                Logger: flowLogger,
                IssueRegistry: issueRegistry),
            ct).ConfigureAwait(false);
    }

    private async Task<(Guid RepositoryId, PluginManifestPermissions Requested)> ResolveRequestedAsync(
        string pluginTypeId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<PluginRegistry>();
        var factory = registry.Find(pluginTypeId);
        var builtInFallback = factory is null
            ? PluginManifestPermissions.Empty
            : PluginRequestedPermissionsResolver.FromFactory(factory);
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return await PluginRequestedPermissionsResolver
                .ResolveAsync(db, pluginTypeId, builtInFallback, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            loggerFactory.CreateLogger<RepairFlowHostServicesFactory>().LogWarning(ex,
                "Could not resolve marketplace requested-set for '{PluginTypeId}' in repair flow; using an empty grant.",
                pluginTypeId);
            return (Reeve.Domain.Entities.PluginGrant.BundledRepositoryId, PluginManifestPermissions.Empty);
        }
    }
}
