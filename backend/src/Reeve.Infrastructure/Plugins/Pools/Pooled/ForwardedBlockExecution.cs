using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class ForwardedBlockExecution(
    IServiceScopeFactory scopes,
    Func<string, PooledPartsOwner?> ownerOf,
    IReplicaRequestRelay relay,
    ILoggerFactory loggers,
    IKnownSecretRegistry knownSecrets) : IPoolTypeOperation
{
    public string Name => PoolTypeForwardOperations.BlockExecute;

    public async Task<JsonElement> RunAsync(PoolTypeForwardRequest request, CancellationToken cancellationToken)
    {
        var execute = request.Body.Deserialize(PoolPluginJson.Default.BlockExecuteRequest)
            ?? throw new JsonException("A forwarded block execute carried no request.");
        var carried = request.Run?.ToContext()
            ?? throw new PoolCallException(PoolCallCodes.MalformedRequest, "A forwarded block execute names the workflow run it executes in.");
        var owner = ownerOf(request.PluginTypeId)
            ?? throw new PoolCallException(BlockFaults.Unknown, $"This replica holds no workflow blocks of the plugin type '{PoolCallLimits.CutTo(request.PluginTypeId, 128)}'.");
        await using var services = scopes.CreateAsyncScope();
        var facadeScope = services.ServiceProvider.GetRequiredService<WorkflowBlockFacadeScope>();
        var facade = await facadeScope.GetOrBuildAsync(
            owner.PluginTypeId,
            token => PluginExtensionGrantScope.BuildAsync(
                services.ServiceProvider,
                owner.PluginTypeId,
                owner.RequestedFallback,
                loggers.CreateLogger($"WorkflowBlock.{owner.PluginTypeId}"),
                builtOn: null,
                token),
            cancellationToken).ConfigureAwait(false);
        var scope = await facadeScope.PoolScopeAsync(owner, facade, carried, cancellationToken).ConfigureAwait(false);
        return await CallAsync(facadeScope.Runtime, scope, execute, carried, request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> CallAsync(
        PooledBlockRuntime runtime, PooledScope scope, BlockExecuteRequest execute, PooledRunContext run, PoolTypeForwardRequest request, CancellationToken cancellationToken)
    {
        var reveal = execute.RevealHandle is null ? null : OpenReveal(runtime, scope, request, execute);
        try
        {
            var response = await scope.CallAsync(
                BlockTargets.Execute,
                execute with { RevealHandle = reveal?.Handle },
                PoolPluginJson.Default.BlockExecuteRequest,
                PoolPluginJson.Default.BlockExecuteResponse,
                deadline: null,
                cancellationToken,
                PoolWork.Blocks,
                refuseWhenWorkPlacesTaken: !run.TriggerChain.IsEmpty).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(response, PoolPluginJson.Default.BlockExecuteResponse);
        }
        catch (PooledWorkPlacesTakenException)
        {
            throw PooledBlockFailures.ForwardedNestedPlacesTaken(execute.BlockTypeId, scope.PluginTypeId);
        }
        finally
        {
            if (reveal is not null)
            {
                await runtime.Handles.CloseAsync(reveal.Binding, reveal.Handle).ConfigureAwait(false);
            }
        }
    }

    private RevealLease OpenReveal(PooledBlockRuntime runtime, PooledScope scope, PoolTypeForwardRequest request, BlockExecuteRequest execute)
    {
        if (request.Forwarder is not { } forwarder || request.CallId == Guid.Empty)
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, "A forwarded block execute that reveals secrets names the forwarder and the call to ask.");
        }

        var binding = runtime.Bindings.Find(scope.BindingId, scope.ReplicaId) ?? throw new PoolCallException(PoolCallCodes.SessionEnded, "The scope of the forwarded block execute ended before its secret reveal was opened.");
        var sender = new RevealCallbackSender(relay, forwarder, request.CallId, loggers.CreateLogger<RevealCallbackSender>());
        return new RevealLease(binding, runtime.Handles.Open(binding, new CallbackBlockReveal(sender, knownSecrets, $"forward:{request.PluginTypeId}:{execute.BlockTypeId}:{execute.NodeId}"), closeWhenIdle: false));
    }

    private sealed record RevealLease(PooledBinding Binding, Guid Handle);
}
