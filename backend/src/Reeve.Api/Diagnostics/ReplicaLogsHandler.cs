using Reeve.Api.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Api.Diagnostics;

public sealed class ReplicaLogsHandler(IBackendReplicas replicas, StartupLogBuffer buffer)
    : IReplicaRequestHandler<ReadReplicaLogs, SystemReplicaLogsResponse>
{
    private const int MostLines = 500;

    public Task<SystemReplicaLogsResponse> HandleAsync(ReadReplicaLogs request, CancellationToken ct)
    {
        var lines = buffer.GetRecent(Math.Clamp(request.Count, 0, MostLines), out var truncated)
            .Select(entry => new SystemLogLine(entry.TimestampUtc, entry.Level, entry.Message, entry.Exception))
            .ToArray();
        return Task.FromResult(new SystemReplicaLogsResponse(replicas.Self.ReplicaId, lines, truncated));
    }
}
