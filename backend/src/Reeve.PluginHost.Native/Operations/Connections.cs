using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol;
using Reeve.PluginNative;

namespace Reeve.PluginHost.Native;

internal sealed class ConnectionOperations : OperationGroup
{
    public override void Register(OperationRegistry operations)
    {
        operations.Answered(NativeOperations.ConnectionLost);
        operations.Handle(NativeOperations.ConnectionAcquire, async (host, request, token) =>
            new ConnectionHeldResponse(await Held(host).AcquireAsync(Ownership(host), request.ResourceId, host.Plugin!.TellConnectionLost, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.ConnectionIsOwned, async (host, request, token) =>
            new ConnectionHeldResponse(await Held(host).IsOwnedAsync(request.ResourceId, token).ConfigureAwait(false)));
        operations.Handle(NativeOperations.ConnectionRelease, (host, request, _) => Held(host).ReleaseAsync(request.ResourceId));
        operations.Handle(NativeOperations.ConnectionCommand, (host, request, token) => CommandAsync(Ownership(host), request, token));
        operations.Handle(NativeOperations.ConnectionResync, (host, request, token) => Ownership(host).TriggerResyncOnHolderAsync(request.ResourceId, token));
    }

    private static HeldConnections Held(NativeHost host) => host.Holder.State.Of<HeldConnections>();

    private static IPluginConnectionOwnership Ownership(NativeHost host) =>
        host.Holder.Service<IPluginConnectionOwnership>(NativeServices.ConnectionOwnership);

    private static Task CommandAsync(IPluginConnectionOwnership ownership, ConnectionCommandRequest request, CancellationToken cancellationToken) => request switch
    {
        { Command: { } command, CommandName: null, PayloadJson: null } =>
            ownership.SendDeviceCommandToHolderAsync(request.ResourceId, request.SourceId, command, cancellationToken),
        { Command: null, CommandName: { } name, PayloadJson: { } payload } =>
            ownership.SendDeviceCommandToHolderAsync(request.ResourceId, request.SourceId, name, payload, cancellationToken),
        _ => throw new ArgumentException("A command needs either 'command' or 'commandName' with 'payloadJson'."),
    };
}

internal sealed class HeldConnections
{
    private readonly ConcurrentDictionary<string, IPluginConnectionLease> held = new(StringComparer.Ordinal);

    public async Task<bool> AcquireAsync(IPluginConnectionOwnership ownership, string resourceId, Action<string> lost, CancellationToken cancellationToken)
    {
        if (await ownership.TryAcquireAsync(resourceId, cancellationToken).ConfigureAwait(false) is not { } lease)
        {
            return false;
        }

        held[resourceId] = lease;
        lease.Lost.UnsafeRegister(
            _ =>
            {
                if (held.TryRemove(KeyValuePair.Create(resourceId, lease)))
                {
                    lost(resourceId);
                }
            },
            null);
        return true;
    }

    public async Task<bool> IsOwnedAsync(string resourceId, CancellationToken cancellationToken) =>
        held.TryGetValue(resourceId, out var lease) && await lease.IsStillOwnedAsync(cancellationToken).ConfigureAwait(false);

    public async Task ReleaseAsync(string resourceId)
    {
        if (held.TryRemove(resourceId, out var lease))
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal sealed partial class NativePlugin
{
    public void TellConnectionLost(string resourceId)
    {
        if (!Host.IsGivenUp && type.Answers(NativeOperations.ConnectionLost))
        {
            _ = PluginCalls.Observed(
                AskWithinAsync(NativeOperations.ConnectionLost, new ConnectionResourceRequest(resourceId), PoolDeadlines.Call),
                exception => LogConnectionLostFailed(Host.Logger, exception, resourceId));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin failed to close the connection {ResourceId}, which it no longer holds.")]
    private static partial void LogConnectionLostFailed(ILogger logger, Exception exception, string resourceId);
}
