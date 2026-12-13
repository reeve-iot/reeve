using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class ForwardedBlockExecution(
    IServiceScopeFactory scopes,
    Func<string, PooledPartsOwner?> ownerOf,
    ILoggerFactory loggers) : IPoolTypeOperation
{
    public string Name => PoolTypeForwardOperations.BlockExecute;

    public async Task<JsonElement> RunAsync(PoolTypeForwardRequest request, CancellationToken cancellationToken)
    {
        var execute = request.Body.Deserialize(PoolPluginJson.Default.BlockExecuteRequest)
            ?? throw new JsonException("A forwarded block execute carried no request.");
        var owner = ownerOf(request.PluginTypeId)
            ?? throw new PoolCallException(BlockFaults.Unknown, $"This replica holds no workflow blocks of the plugin type '{PoolCallLimits.CutTo(request.PluginTypeId, 128)}'.");
        await using var run = scopes.CreateAsyncScope();
        var facadeScope = run.ServiceProvider.GetRequiredService<WorkflowBlockFacadeScope>();
        var facade = await facadeScope.GetOrBuildAsync(
            owner.PluginTypeId,
            token => PluginExtensionGrantScope.BuildAsync(
                run.ServiceProvider,
                owner.PluginTypeId,
                owner.RequestedFallback,
                loggers.CreateLogger($"WorkflowBlock.{owner.PluginTypeId}"),
                builtOn: null,
                token),
            cancellationToken).ConfigureAwait(false);
        var scope = await facadeScope.PoolScopeAsync(owner, facade, cancellationToken).ConfigureAwait(false);
        var response = await scope.CallAsync(
            BlockTargets.Execute,
            execute,
            PoolPluginJson.Default.BlockExecuteRequest,
            PoolPluginJson.Default.BlockExecuteResponse,
            deadline: null,
            cancellationToken,
            PoolWork.Blocks).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(response, PoolPluginJson.Default.BlockExecuteResponse);
    }
}
