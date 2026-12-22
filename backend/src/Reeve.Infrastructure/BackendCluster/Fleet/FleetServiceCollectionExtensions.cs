using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.BackendCluster.Link;

namespace Reeve.Infrastructure.BackendCluster.Fleet;

public static class FleetServiceCollectionExtensions
{
    public static IServiceCollection AddFleet(this IServiceCollection services)
    {
        services.AddSingleton<ReplicaReportBuilder>();
        services.AddReplicaRequestHandler<ReplicaReportHandler, ReadReplicaReport, ReplicaStatusReport>();
        services.AddReplicaRequestHandler<StopReplicaHandler, StopReplica, StopAccepted>();
        services.AddSingleton<IFleetReports, FleetReports>();
        return services;
    }
}
