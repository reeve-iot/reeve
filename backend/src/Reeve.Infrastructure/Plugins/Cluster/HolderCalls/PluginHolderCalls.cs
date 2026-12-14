using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

internal sealed class PluginHolderCalls(
    PluginConnectionLeases leases,
    IPluginLeaseHolderLookup holders,
    IReplicaRequestRelay relay,
    PluginHolderCallBudget budget,
    Lazy<IPluginInstanceManager> plugins,
    ILogger<PluginHolderCalls> logger)
{
    public PluginConnectionLeases Leases => leases;

    public static string LeaseKey(string pluginTypeId, Guid instanceId, string resourceId) =>
        $"plugin-conn:{pluginTypeId}:{instanceId:N}:{resourceId}";

    public async Task ForwardAsync(string pluginTypeId, Guid instanceId, string resourceId, PluginHolderCall call, CancellationToken cancellationToken)
    {
        if (ForwardedPluginCall.IsRunning)
            throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.AlreadyForwarded);

        if (await TryRunHereAsync(pluginTypeId, instanceId, resourceId, call, cancellationToken).ConfigureAwait(false))
            return;

        var holder = await FindHolderAsync(LeaseKey(pluginTypeId, instanceId, resourceId), resourceId, cancellationToken).ConfigureAwait(false);
        if (string.Equals(holder, relay.Local.ReplicaId, StringComparison.Ordinal))
            throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.HolderMoved);

        var payload = PluginHolderCallWire.Write(pluginTypeId, instanceId, resourceId, call);
        ReplicaRelayOutcome outcome;
        try
        {
            outcome = await relay.SendToReplicaAsync(holder, PluginHolderCallWire.Kind, payload, budget.Answer, budget.Take, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A {Verb} call of plugin {PluginType} for {ResourceId} to replica {ReplicaId} failed in the relay.",
                call.Verb, pluginTypeId, resourceId, holder);
            throw new PluginHolderCallUnconfirmedException(resourceId);
        }

        if (FailureOf(outcome, resourceId) is { } failure)
            throw failure;
    }

    public async Task<string> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        PluginHolderCallRequest request;
        PluginHolderCall call;
        try
        {
            (request, call) = PluginHolderCallWire.Read(payload);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "A forwarded plugin call could not be read on this replica; it was not run.");
            return PluginHolderCallWire.Unreadable;
        }

        try
        {
            return await TryRunHereAsync(request.PluginTypeId, request.InstanceId, request.ResourceId, call, cancellationToken).ConfigureAwait(false)
                ? PluginHolderCallWire.Ok
                : PluginHolderCallWire.NotHolder;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A forwarded {Verb} call of plugin {PluginType} instance {InstanceId} for {ResourceId} failed.",
                call.Verb, request.PluginTypeId, request.InstanceId, request.ResourceId);
            return PluginHolderCallWire.Failed(ForwardedPluginCall.ReasonOf(ex));
        }
    }

    internal static Exception? FailureOf(ReplicaRelayOutcome outcome, string resourceId) => outcome switch
    {
        ReplicaRelayOutcome.Answered { Reply: PluginHolderCallWire.Ok } => null,
        ReplicaRelayOutcome.Answered { Reply: PluginHolderCallWire.NotHolder } =>
            new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.HolderMoved),
        ReplicaRelayOutcome.Answered { Reply: PluginHolderCallWire.Unreadable } =>
            new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NotTaken),
        ReplicaRelayOutcome.Answered { Reply: var reply } when reply.StartsWith(PluginHolderCallWire.FailedPrefix, StringComparison.Ordinal) =>
            new PluginHolderCallFailedException(resourceId, reply[PluginHolderCallWire.FailedPrefix.Length..]),
        ReplicaRelayOutcome.NotTaken or ReplicaRelayOutcome.TargetGone =>
            new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NotTaken),
        _ => new PluginHolderCallUnconfirmedException(resourceId),
    };

    private async Task<bool> TryRunHereAsync(string pluginTypeId, Guid instanceId, string resourceId, PluginHolderCall call,
        CancellationToken cancellationToken)
    {
        var plugin = plugins.Value.IsInstanceRunning(instanceId) ? plugins.Value.GetInputPlugin(instanceId) : null;
        if (plugin is null || !string.Equals(plugins.Value.GetPluginTypeId(instanceId), pluginTypeId, StringComparison.Ordinal))
            return false;
        if (!await leases.HoldsAsync(LeaseKey(pluginTypeId, instanceId, resourceId), cancellationToken).ConfigureAwait(false))
            return false;

        await ForwardedPluginCall.RunAsync(plugin, call, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<string> FindHolderAsync(string leaseKey, string resourceId, CancellationToken cancellationToken)
    {
        string? holder;
        try
        {
            holder = await holders.FindHolderReplicaAsync(leaseKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The holder of plugin connection lease {LeaseKey} could not be looked up.", leaseKey);
            throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NoHolder);
        }

        return holder ?? throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NoHolder);
    }
}
