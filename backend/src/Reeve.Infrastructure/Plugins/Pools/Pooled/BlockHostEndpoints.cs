using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class BlockHostEndpoints(HostEndpoints endpoints, PooledHandles handles) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers handlers, PoolReplicaId replicaId)
    {
        var json = PoolPluginJson.Default;
        endpoints.Handle(
            handlers,
            replicaId,
            BlockHostTargets.RevealSecret,
            json.BlockSecretRevealRequest,
            json.BlockSecretRevealResponse,
            request => request.SubjectId,
            RevealAsync,
            BindingKinds.Type,
            FaultOf);
    }

    private async Task<BlockSecretRevealResponse> RevealAsync(PooledBinding binding, BlockSecretRevealRequest request, CancellationToken cancellationToken)
    {
        using var use = handles.Use<IPooledBlockReveal>(binding, request.RevealHandle);
        return new BlockSecretRevealResponse(await use.Resource.RevealAsync(request.Input, cancellationToken).ConfigureAwait(false));
    }

    private static PoolCallException? FaultOf(Exception exception) =>
        exception is IWorkflowCodedException coded && ReadCode(coded) is { } code
            ? new PoolCallException(
                HostFaultCodes.InvalidOperation,
                PoolCallLimits.CutMessage(exception.Message),
                new Dictionary<string, string> { [BlockFaults.WorkflowCodeKey] = code })
            : null;

    private static string? ReadCode(IWorkflowCodedException exception)
    {
        try
        {
            return string.IsNullOrWhiteSpace(exception.Code) ? null : exception.Code;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

internal interface IPooledBlockReveal : IAsyncDisposable
{
    ValueTask<IReadOnlyDictionary<string, string>?> RevealAsync(string input, CancellationToken cancellationToken);
}

internal sealed class PooledBlockReveal(IWorkflowBlockSecrets secrets, IReadOnlyDictionary<string, object?> sent) : IPooledBlockReveal
{
    public async ValueTask<IReadOnlyDictionary<string, string>?> RevealAsync(string input, CancellationToken cancellationToken)
    {
        if (!sent.TryGetValue(input, out var value) || value is null)
        {
            return null;
        }

        if (value is not IReadOnlyDictionary<string, string> map)
        {
            throw new PoolCallException(HostFaultCodes.ArgumentInvalid, $"The input '{PoolCallLimits.CutTo(input, 128)}' holds no map of text values that a reveal can read.");
        }

        return await secrets.RevealAsync(input, map, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
