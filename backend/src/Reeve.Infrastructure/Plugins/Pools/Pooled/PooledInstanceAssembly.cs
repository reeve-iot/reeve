using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record AssembledInstance(IPluginHostServices Services, IDeviceEventSink Sink, IReadOnlyDictionary<string, string> Config);

internal interface IPooledInstanceAssembly
{
    PooledPluginFactory FactoryOf(Guid instanceId, string pluginTypeId);

    Task<AssembledInstance> AssembleAsync(Guid instanceId, InstanceReading reading, PooledPluginFactory? factory, CancellationToken cancellationToken);

    ValueTask ActivateAsync(Guid instanceId);

    ValueTask RetireAsync(Guid instanceId);
}

internal sealed class ManagerInstanceAssembly(Func<PluginInstanceManager> managerOf, ILogger<ManagerInstanceAssembly> logger) : IPooledInstanceAssembly
{
    public PooledPluginFactory FactoryOf(Guid instanceId, string pluginTypeId)
    {
        var manager = managerOf();
        return manager.ResolveAssemblyPathAndPin(pluginTypeId) switch
        {
            PluginAssemblyPathSelection.Resolved selected => manager.SelectNativeType(instanceId, pluginTypeId, selected.Path) switch
            {
                PooledTypeSelection.Selected { Factory: PooledPluginFactory pooled } => pooled,
                PooledTypeSelection.Refused refused => throw InstanceSpecAdmission.Unavailable(refused.Problem),
                _ => throw InstanceSpecAdmission.Unavailable($"The plugin type '{pluginTypeId}' does not run in a pool."),
            },
            PluginAssemblyPathSelection.Refused refused => throw InstanceSpecAdmission.Unavailable(PluginInstanceManager.DescribeEntryRefusal(refused.Reason).Reason),
            _ => throw InstanceSpecAdmission.Unavailable(manager.NotLoadedText(pluginTypeId)),
        };
    }

    public async Task<AssembledInstance> AssembleAsync(
        Guid instanceId, InstanceReading reading, PooledPluginFactory? verified, CancellationToken cancellationToken)
    {
        var manager = managerOf();
        var pluginTypeId = reading.Facts!.PluginTypeId;
        var factory = verified ?? FactoryOf(instanceId, pluginTypeId);
        var sensitiveFields = factory.ConfigurationSchema
            .Where(field => field.Sensitive)
            .Select(field => field.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var config = await new PluginInstanceConfigReader(manager, instanceId, pluginTypeId)
            .ReadAsync(factory, sensitiveFields, cancellationToken).ConfigureAwait(false);
        var issues = manager.CreateIssueRegistry(instanceId, pluginTypeId);
        if (await PluginInstanceStartInputs.RefuseUnreadableSecretsAsync(instanceId, config.Read.UnreadableFields, issues, cancellationToken).ConfigureAwait(false) is { } unreadable)
        {
            throw new PoolCallException(InstanceFaults.SecretsUnreadable, unreadable);
        }

        var systemUserId = await manager.SystemUserResolver.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);
        using var scope = manager.ScopeFactory.CreateScope();
        var (repositoryId, requested) = await PluginRequestedPermissionsResolver
            .ResolveAsync(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), pluginTypeId, PluginRequestedPermissionsResolver.FromFactory(factory), cancellationToken)
            .ConfigureAwait(false);
        var sink = manager.CreateEventSink(instanceId, pluginTypeId, scope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>());
        try
        {
            var services = await PluginInstanceStartInputs.CreateHostServicesAsync(
                manager, instanceId, pluginTypeId, repositoryId, requested, systemUserId, sink, issues, reading.BuiltOn, config.Config, factory.ConfigurationSchema, cancellationToken).ConfigureAwait(false);
            await PluginInstanceStartInputs.ClearUnreadableSecretsIssueAsync(instanceId, issues, logger).ConfigureAwait(false);
            return new AssembledInstance(services, sink, config.Config);
        }
        catch
        {
            await sink.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask ActivateAsync(Guid instanceId) => managerOf().WorkloadIngestion.ActivateAsync(instanceId);

    public ValueTask RetireAsync(Guid instanceId) => managerOf().WorkloadIngestion.RetireAsync(instanceId, blockFutureResolutions: false);
}
