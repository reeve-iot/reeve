using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster.Link;

internal sealed partial class ReplicaRequests(
    BackendReplicas replicas, ReplicaLink link, ReplicaRequestHandlers handlers, ILogger<ReplicaRequests> logger) : IReplicaRequests
{
    public async Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(
        string replicaId, TRequest request, TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var name = ReplicaRequestRoute.NameOf<TRequest>();
        var isSelf = replicaId == replicas.Self.ReplicaId;
        var address = isSelf ? null : replicas.AddressOf(replicaId);
        if (!isSelf && address is null)
        {
            return new ReplicaAnswer<TAnswer>.Gone();
        }

        try
        {
            var json = JsonSerializer.Serialize(request, ClusterBus.JsonOptions);
            var asked = address is null ? handlers.AnswerAsync(name, json) : link.To(address).Ask(name, json);
            if (await asked.WaitAsync(timeout, ct).ConfigureAwait(false) is { } answer)
            {
                return new ReplicaAnswer<TAnswer>.Answered(JsonSerializer.Deserialize<TAnswer>(answer, ClusterBus.JsonOptions)!);
            }

            LogRefused(logger, replicaId, name);
            return new ReplicaAnswer<TAnswer>.NoAnswer();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SiloUnavailableException)
        {
            return new ReplicaAnswer<TAnswer>.Gone();
        }
        catch (Exception exception)
        {
            LogNoAnswer(logger, exception, replicaId, name);
            return new ReplicaAnswer<TAnswer>.NoAnswer();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The replica {ReplicaId} could not answer the request {Request}; its log names the reason.")]
    private static partial void LogRefused(ILogger logger, string replicaId, string request);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The replica {ReplicaId} gave no answer to the request {Request}.")]
    private static partial void LogNoAnswer(ILogger logger, Exception exception, string replicaId, string request);
}
