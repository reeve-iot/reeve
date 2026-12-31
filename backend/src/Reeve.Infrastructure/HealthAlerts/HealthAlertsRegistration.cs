using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.HealthAlerts;

internal static class HealthAlertsRegistration
{
    public static void AddHealthAlerts(this IServiceCollection services)
    {
        services.AddSingleton<ReplicaStatusAlertReconciler>();
        services.AddBackendSiloService<ReplicaStatusAlertReconciler>();
        services.AddSingleton<SafetySensorAlerts>();
        services.AddBackendSiloService<SafetySensorAlerts>();
        services.AddSingleton<HealthAlertPass>();
        services.AddBackendSiloService<HealthAlertPass>();
        services.AddHomeSingleton<IHealthAlertsGrain>();
        services.AddHealthAlertCheck<ReplicaStatusAlertCheck>();
        services.AddHealthAlertCheck<ClusterWorkloadAlertCheck>();
        services.AddHealthAlertCheck<FailedWorkloadAlertCheck>();
        services.AddHealthAlertCheck<DeviceKeptForMetersCheck>();
        services.AddHealthAlertCheck<SafetySensorAlertCheck>();
        services.AddHealthAlertCheck<AlertMaintenanceCheck>();
        services.AddHealthAlertCheck<AlertPurgeCheck>();
        services.AddHealthAlertCheck<GatewayDiagnosticsCheck>();
    }
}
