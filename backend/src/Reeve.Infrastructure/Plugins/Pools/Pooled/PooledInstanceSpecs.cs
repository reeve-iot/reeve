using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IInstanceSpecSource
{
    Task<InstanceSpecResponse> AssembleAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken);

    Task ReleaseAsync(InstanceReleaseRequest request, PoolReplicaId observer);
}

internal static class InstanceSpecAdmission
{
    public static PoolCallException? Refusal(string pluginTypeId, string? assignedPoolId, string? askingPoolId) =>
        askingPoolId is not null && string.Equals(assignedPoolId, askingPoolId, StringComparison.Ordinal)
            ? null
            : new PoolCallException(InstanceFaults.NotStartable, $"The plugin type '{pluginTypeId}' is not assigned to the pool that asked for the spec.");
}

internal sealed partial class PooledInstanceSpecs(
    Func<PluginInstanceManager> managerOf,
    PooledBindings bindings,
    Func<PoolHostObservers> observersOf,
    Func<IPoolAssignments> assignmentsOf,
    IReplicaIdentity replica,
    ILogger<PooledInstanceSpecs> logger) : IInstanceSpecSource
{
    private PluginInstanceManager manager => managerOf();

    [SingleNodeState("The event sinks of the instance bindings this process issued to its pool observers, kept until the pool releases the binding. A peer replica issues and releases its own, and a restarted process holds none because every binding it issued ended with it.")]
    private readonly ConcurrentDictionary<Guid, IAsyncDisposable> sinks = new();

    public async Task<InstanceSpecResponse> AssembleAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken)
    {
        try
        {
            return await AssembleCoreAsync(request, observer, cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception)
        {
            throw new PoolCallException(exception.Code, exception.Message);
        }
    }

    public async Task ReleaseAsync(InstanceReleaseRequest request, PoolReplicaId observer)
    {
        if (bindings.Find(request.BindingId, observer) is not { } binding || binding.SubjectId != request.InstanceId)
        {
            return;
        }

        bindings.Unbind(binding);
        await DisposeAsync(binding.HostServices, sinks.TryRemove(request.BindingId, out var sink) ? sink : null).ConfigureAwait(false);
    }

    private async Task<InstanceSpecResponse> AssembleCoreAsync(InstanceSpecRequest request, PoolReplicaId observer, CancellationToken cancellationToken)
    {
        var instanceId = request.InstanceId;
        var builtOn = manager.GenerationGuard.BeginBuild();
        var row = await manager.InstanceRows.LoadForStartAsync(instanceId, builtOn, cancellationToken).ConfigureAwait(false);
        if (row is not { IsEnabled: true } enabled || !string.Equals(enabled.PluginTypeId, request.PluginTypeId, StringComparison.Ordinal))
        {
            throw NotStartable($"Plugin instance {instanceId} is not an enabled instance of '{request.PluginTypeId}'.");
        }

        if (InstanceSpecAdmission.Refusal(request.PluginTypeId, assignmentsOf().PoolOf(request.PluginTypeId), observersOf().PoolOf(observer)) is { } foreign)
        {
            throw foreign;
        }

        var factory = FactoryOf(instanceId, request.PluginTypeId);
        var sensitiveFields = factory.ConfigurationSchema
            .Where(field => field.Sensitive)
            .Select(field => field.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var config = await new PluginInstanceConfigReader(manager, instanceId, request.PluginTypeId)
            .ReadAsync(factory, sensitiveFields, cancellationToken).ConfigureAwait(false);
        var issues = manager.CreateIssueRegistry(instanceId, request.PluginTypeId);
        if (await PluginInstanceStartInputs.RefuseUnreadableSecretsAsync(instanceId, config.Read.UnreadableFields, issues, cancellationToken).ConfigureAwait(false) is { } unreadable)
        {
            throw new PoolCallException(InstanceFaults.SecretsUnreadable, unreadable);
        }

        var builtIn = PluginRequestedPermissionsResolver.FromFactory(factory);
        var systemUserId = await manager.SystemUserResolver.GetSystemUserIdAsync(cancellationToken).ConfigureAwait(false);
        var (repositoryId, requested, _) = await manager.ResolveRequestedAsync(builtIn, request.PluginTypeId, logFailure: true, cancellationToken).ConfigureAwait(false);
        using var scope = manager.ScopeFactory.CreateScope();
        var sink = manager.CreateEventSink(instanceId, request.PluginTypeId, scope.ServiceProvider.GetRequiredService<DeviceIngestViewCache>());
        IPluginHostServices? host = null;
        try
        {
            host = await PluginInstanceStartInputs.CreateHostServicesAsync(
                manager, instanceId, request.PluginTypeId, repositoryId, requested, systemUserId, sink, issues, builtOn, config.Config, factory.ConfigurationSchema, cancellationToken).ConfigureAwait(false);
            var assembled = await factory.AssembleSpecAsync(instanceId, config.Config, host, observer, cancellationToken).ConfigureAwait(false);
            sinks[assembled.Binding.BindingId] = sink;
            await PluginInstanceStartInputs.ClearUnreadableSecretsIssueAsync(instanceId, issues, logger).ConfigureAwait(false);
            return new InstanceSpecResponse(assembled.Request, replica.ReplicaId);
        }
        catch
        {
            await DisposeAsync(host, sink).ConfigureAwait(false);
            throw;
        }
    }

    private PooledPluginFactory FactoryOf(Guid instanceId, string pluginTypeId)
    {
        var resolved = manager.ResolveAssemblyPathAndPin(pluginTypeId);
        return resolved switch
        {
            PluginAssemblyPathSelection.Resolved selected => manager.SelectNativeType(instanceId, pluginTypeId, selected.Path) switch
            {
                PooledTypeSelection.Selected { Factory: PooledPluginFactory pooled } => pooled,
                PooledTypeSelection.Refused refused => throw NotStartable(refused.Problem),
                _ => throw NotStartable($"The plugin type '{pluginTypeId}' does not run in a pool."),
            },
            PluginAssemblyPathSelection.Refused refused => throw NotStartable(PluginInstanceManager.DescribeEntryRefusal(refused.Reason).Reason),
            _ => throw NotStartable(manager.NotLoadedText(pluginTypeId)),
        };
    }

    private async Task DisposeAsync(IPluginHostServices? host, IAsyncDisposable? sink)
    {
        foreach (var resource in new object?[] { host, sink })
        {
            try
            {
                if (resource is IAsyncDisposable disposable)
                {
                    await disposable.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogDisposeFailed(logger, exception);
            }
        }
    }

    private static PoolCallException NotStartable(string message) => new(InstanceFaults.NotStartable, message);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Disposing a part of a released instance binding failed.")]
    private static partial void LogDisposeFailed(ILogger logger, Exception exception);
}
