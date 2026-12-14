using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolTypeForwardHost(
    IReplicaRequestRelay relay,
    PoolCalls calls,
    ReplicaEligibility eligibility,
    IEnumerable<IPoolTypeOperation> operations,
    TimeProvider time,
    ILogger<PoolTypeForwardHost> logger)
{
    private readonly Dictionary<string, IPoolTypeOperation> operationsByName = operations.ToDictionary(operation => operation.Name, StringComparer.Ordinal);

    public async Task<string> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        PoolTypeForwardRequest request;
        try
        {
            request = PoolTypeForwardWire.ReadRequest(payload);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "A forwarded call of a pooled plugin type could not be read on this replica; it was not run.");
            return PoolForwardWire.Of(PoolForwardWire.Unreadable);
        }

        return Refusal(request) ?? PoolForwardAnswers.Fitting(relay, await ReplayAsync(request, cancellationToken).ConfigureAwait(false));
    }

    private string? Refusal(PoolTypeForwardRequest request)
    {
        if (!string.Equals(request.Build, PoolBuild.Current, StringComparison.Ordinal))
            return PoolForwardWire.Of(PoolForwardCodes.BuildMismatch);
        if (!operationsByName.ContainsKey(request.Operation))
            return PoolForwardWire.Of(PoolForwardWire.Refused);
        if (!calls.IsPublished(new PoolReplicaId(request.PoolReplicaId)))
            return PoolForwardWire.Of(PoolForwardCodes.NotHost);
        return eligibility.IsEligible ? null : PoolForwardWire.Of(PoolForwardCodes.HostFenced);
    }

    private async Task<string> ReplayAsync(PoolTypeForwardRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await RunAsync(operationsByName[request.Operation], request, cancellationToken).ConfigureAwait(false);
            return PoolForwardWire.WriteAnswer(new PoolForwardAnswer(PoolForwardWire.Ok, response.Clone(), null, null, null));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var failure = PoolForwardFailure.Of(exception);
            logger.LogWarning("A forwarded {Operation} for the plugin type {PluginTypeId} ended with {Code}.", request.Operation, request.PluginTypeId, failure.Code);
            return PoolForwardAnswers.Failed(failure);
        }
    }

    private async Task<JsonElement> RunAsync(IPoolTypeOperation operation, PoolTypeForwardRequest request, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(request.DeadlineMilliseconds), time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await operation.RunAsync(request, bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The host did not finish the forwarded call within the deadline the caller carried.");
        }
    }
}
