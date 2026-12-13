using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolForwardHost(
    IReplicaRequestRelay relay,
    PoolCalls calls,
    ReplicaEligibility eligibility,
    Lazy<IPluginInstanceManager> plugins,
    IEnumerable<IForwardHostTargets> hostTargets,
    TimeProvider time,
    ILogger<PoolForwardHost> logger)
{
    private readonly Dictionary<string, IForwardHostTargets> hostTargetsByName = ByName(hostTargets);

    public async Task<string> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        PoolForwardRequest request;
        try
        {
            request = PoolForwardWire.ReadRequest(payload);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "A forwarded pool call could not be read on this replica; it was not run.");
            return PoolForwardWire.Of(PoolForwardWire.Unreadable);
        }

        return Refusal(request) ?? Fitting(await ReplayAsync(request, cancellationToken).ConfigureAwait(false));
    }

    private string? Refusal(PoolForwardRequest request)
    {
        if (!string.Equals(request.Build, PoolBuild.Current, StringComparison.Ordinal))
            return PoolForwardWire.Of(PoolForwardCodes.BuildMismatch);
        if (!PoolForwardTargets.IsForwardable(request.Target))
            return PoolForwardWire.Of(PoolForwardWire.Refused);
        if (!calls.IsPublished(new PoolReplicaId(request.PoolReplicaId)))
            return PoolForwardWire.Of(PoolForwardCodes.NotHost);
        if (!eligibility.IsEligible)
            return PoolForwardWire.Of(PoolForwardCodes.HostFenced);
        return Placement(request);
    }

    private string? Placement(PoolForwardRequest request)
    {
        if (!RunsHere(request))
            return PoolForwardWire.Of(PoolForwardCodes.Gone);
        if (!BoundHere(request))
            return PoolForwardWire.Of(PoolForwardCodes.NotHost);
        return Admits(request) ? null : PoolForwardWire.Of(PoolForwardCodes.NotAdmitted);
    }

    private bool BoundHere(PoolForwardRequest request) =>
        plugins.Value.GetPluginIncarnation(request.InstanceId) is { Plugin: IPooledInstance pooled }
        && pooled.BoundReplica == new PoolReplicaId(request.PoolReplicaId);

    private bool RunsHere(PoolForwardRequest request) =>
        plugins.Value.GetPluginIncarnation(request.InstanceId) is { } running && running.Number == request.Incarnation;

    private bool Admits(PoolForwardRequest request) =>
        plugins.Value.GetPlugin(request.InstanceId) is not null
        && (!PoolForwardTargets.NeedsHttpEndpointGrant(request.Target)
            || plugins.Value.IsPermissionGranted(request.InstanceId, PluginPermissions.HttpEndpoints));

    private async Task<string> ReplayAsync(PoolForwardRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await RunAsync(request, cancellationToken).ConfigureAwait(false);
            return response.ValueKind == JsonValueKind.Null
                ? FailedAnswer(request, new PoolCallException(PoolCallCodes.MalformedResponse, "The response payload is empty."))
                : PoolForwardWire.WriteAnswer(new PoolForwardAnswer(PoolForwardWire.Ok, response.Clone(), null, null, null));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return FailedAnswer(request, PoolForwardFailure.Of(exception));
        }
    }

    private Task<JsonElement> RunAsync(PoolForwardRequest request, CancellationToken cancellationToken) =>
        hostTargetsByName.TryGetValue(request.Target, out var hostTarget)
            ? RunHostTargetAsync(hostTarget, request, cancellationToken)
            : calls.CallAsync(
                new PoolReplicaId(request.PoolReplicaId),
                request.Target,
                request.Body,
                PoolForwardJsonContext.Default.JsonElement,
                PoolForwardJsonContext.Default.JsonElement,
                new PoolCallOptions(TimeSpan.FromMilliseconds(request.DeadlineMilliseconds), Owner: PoolOwners.Instance(request.InstanceId)),
                cancellationToken);

    private async Task<JsonElement> RunHostTargetAsync(IForwardHostTargets hostTarget, PoolForwardRequest request, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(request.DeadlineMilliseconds), time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await hostTarget.RunAsync(request, bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The host did not finish the forwarded call within the deadline the caller carried.");
        }
    }

    private static Dictionary<string, IForwardHostTargets> ByName(IEnumerable<IForwardHostTargets> sets)
    {
        var byName = new Dictionary<string, IForwardHostTargets>(StringComparer.Ordinal);
        foreach (var set in sets)
        {
            foreach (var target in set.Targets)
            {
                if (!byName.TryAdd(target, set))
                {
                    throw new InvalidOperationException($"Two sets of host-side forward targets answer '{target}'. Register each host-side target in one set only.");
                }
            }
        }

        return byName;
    }

    private string FailedAnswer(PoolForwardRequest request, PoolCallException ex)
    {
        logger.LogWarning("A forwarded call to pool {PoolId} ended with {Code}.", request.PoolId, ex.Code);
        return PoolForwardWire.WriteAnswer(
            new PoolForwardAnswer(PoolForwardWire.Failed, null, ex.Code, PoolCallLimits.CutMessage(ex.Message), ex.Data));
    }

    private string Fitting(string answer) =>
        relay.AnswerSize(answer) > relay.MaxPayloadBytes ? PoolForwardWire.Of(PoolForwardCodes.TooLarge) : answer;
}
