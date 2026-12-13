using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class InstanceReloadHostTarget(
    IServiceScopeFactory scopes, Lazy<IPluginInstanceManager> plugins, IHostApplicationLifetime lifetime) : IForwardHostTargets
{
    private readonly ConcurrentDictionary<Guid, byte> reloading = new();

    public IReadOnlyCollection<string> Targets { get; } = [PoolForwardTargets.InstanceReload];

    public async Task<JsonElement> RunAsync(PoolForwardRequest request, CancellationToken cancellationToken)
    {
        var reload = request.Body.Deserialize(PoolForwardJsonContext.Default.InstanceReloadRequest)
            ?? throw new JsonException("An instance reload carried no request.");
        if (!plugins.Value.IsInstanceRunning(request.InstanceId))
        {
            throw new PoolCallException(PoolForwardCodes.Gone, "The plugin instance does not run on this replica, so nothing was reloaded.");
        }

        if (!reloading.TryAdd(request.InstanceId, 0))
        {
            throw new PoolCallException(InstanceReloadCodes.Refused, "The plugin instance is already being reloaded on this replica. Wait for that reload to finish.");
        }

        try
        {
            return await ReloadAsync(reload, request.InstanceId).ConfigureAwait(false);
        }
        finally
        {
            reloading.TryRemove(request.InstanceId, out _);
        }
    }

    private async Task<JsonElement> ReloadAsync(InstanceReloadRequest reload, Guid instanceId)
    {
        await using var scope = scopes.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<PluginManagementService>();
        try
        {
            var response = await service.ReloadInstanceHereAsync(reload.ActorUserId, instanceId, lifetime.ApplicationStopping).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(response, PoolForwardJsonContext.Default.PluginReloadResponse);
        }
        catch (PluginInstanceNotFoundException exception)
        {
            throw new PoolCallException(InstanceReloadCodes.NotFound, exception.Message);
        }
        catch (PluginInstanceDeletingException exception)
        {
            throw new PoolCallException(InstanceReloadCodes.Deleting, exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new PoolCallException(InstanceReloadCodes.Forbidden, exception.Message);
        }
        catch (PluginInstanceNotReloadableException exception)
        {
            throw new PoolCallException(InstanceReloadCodes.NotRunning, exception.Message);
        }
        catch (PluginInstanceNotPoolHostException exception)
        {
            throw new PoolCallException(PoolForwardCodes.Gone, exception.Message);
        }
        catch (InvalidOperationException exception) when (!DatabaseContention.IsDatabaseFault(exception))
        {
            throw new PoolCallException(InstanceReloadCodes.Refused, exception.Message);
        }
    }
}
