using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.BackendCluster.Fleet;

public sealed class ReplicaReportHandler(ReplicaReportBuilder builder) : IReplicaRequestHandler<ReadReplicaReport, ReplicaStatusReport>
{
    public Task<ReplicaStatusReport> HandleAsync(ReadReplicaReport request, CancellationToken ct) => builder.BuildAsync(ct);
}
