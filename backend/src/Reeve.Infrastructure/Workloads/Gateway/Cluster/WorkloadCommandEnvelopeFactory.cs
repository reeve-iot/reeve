using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

internal static class WorkloadCommandEnvelopeFactory
{
    public static string MessageIdFor(Guid commandId) => commandId.ToString();

    public static SessionEnvelope ForRow(WorkloadCommand row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var command = new AdapterCommand(row.Kind, row.CorrelationId, row.PayloadJson);
        return SessionProtocol.CreateCommand(command) with { MessageId = MessageIdFor(row.Id) };
    }
}
