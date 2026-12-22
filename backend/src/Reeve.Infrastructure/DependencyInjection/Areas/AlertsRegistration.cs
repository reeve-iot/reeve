using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reeve.Application.Notifications;
using Reeve.Application.Users;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.Users;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterAlertDelivery(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<Reeve.Infrastructure.Alerts.AlertRetentionOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Alerts.AlertRetentionOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<Reeve.Infrastructure.Alerts.AlertRetentionOptions>, Reeve.Infrastructure.Alerts.AlertRetentionOptionsValidator>();
        Reeve.Infrastructure.Alerts.AlertStoreRegistration.AddAlertStore(services);
        services.AddHostedService<Reeve.Infrastructure.Alerts.AlertRaiseFlushHostedService>();
        services.AddReeveJob<Reeve.Infrastructure.Alerts.AlertMaintenanceJob>(Reeve.Infrastructure.Alerts.AlertMaintenanceJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddScoped<Reeve.Infrastructure.Alerts.Delivery.IAlertDeliveryOutbox, Reeve.Infrastructure.Alerts.Delivery.EfAlertDeliveryOutbox>();
        services.AddScoped<Reeve.Infrastructure.Alerts.Delivery.IAlertDeliveryRecheck, Reeve.Infrastructure.Alerts.Delivery.EfAlertDeliveryRecheck>();
        services.AddSingleton<Reeve.Infrastructure.Alerts.Delivery.IAlertNotificationSinkResolver, Reeve.Infrastructure.Alerts.Delivery.PluginAlertNotificationSinkResolver>();
        services.AddScoped<Reeve.Infrastructure.Alerts.Delivery.AlertDeliveryDispatcher>();
        services.AddSingleton<OutboxKick>();
        services.AddSingleton<IOutboxKick>(sp => sp.GetRequiredService<OutboxKick>());
        services.AddSingleton<NotificationSinkCatalog>();
        services.AddSingleton<INotificationSinkCatalog>(sp => sp.GetRequiredService<NotificationSinkCatalog>());
        services.AddSingleton<IUserNotificationStore, EfUserNotificationStore>();
        services.AddHostedService<OutboxSender>();
        services.AddSingleton<Reeve.Application.Alerts.IOpenAlertReader, Reeve.Infrastructure.Alerts.EfOpenAlertReader>();
        services.AddScoped<Reeve.Application.Alerts.ClusterWorkloadAlertReconciler>();
        services.AddScoped<Reeve.Application.Alerts.FailedWorkloadAlerts>();
        services.AddReeveJob<Reeve.Infrastructure.Cluster.ClusterWorkloadAlertJob>(Reeve.Infrastructure.Cluster.ClusterWorkloadAlertJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<Reeve.Application.ReplicaStatus.IPluginInstanceNames, Reeve.Infrastructure.Plugins.EfPluginInstanceNames>();
    }

    private static void RegisterAlertSources(IServiceCollection services)
    {
        services.AddClusterStatusSection<Reeve.Infrastructure.Cluster.ReplicaStatus.ReeveStatusSection>();
        services.AddSingleton<Reeve.Application.ReplicaStatus.ReplicaStatusAlertReconciler>();
        services.AddReeveJob<Reeve.Infrastructure.Cluster.ReplicaStatus.ReplicaStatusAlertJob>(Reeve.Infrastructure.Cluster.ReplicaStatus.ReplicaStatusAlertJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<Reeve.Infrastructure.Security.ITlsRejectionSink, Reeve.Infrastructure.Security.AlertTlsRejectionSink>();
        services.TryAddSingleton<Reeve.Infrastructure.Security.OpenTlsRejections>();
        services.AddHostedService<Reeve.Infrastructure.Security.TlsRejectionClearService>();
        services.TryAddSingleton<Reeve.Infrastructure.Security.OpenEgressAlerts>();
        services.AddHostedService<Reeve.Infrastructure.Security.EgressAlertClearService>();
        services.AddScoped<Reeve.Infrastructure.Alerts.AlertQueryService>();
        services.AddScoped<Reeve.Application.Alerts.IAlertQuery>(sp => sp.GetRequiredService<Reeve.Infrastructure.Alerts.AlertQueryService>());
        services.AddScoped<Reeve.Application.Alerts.IAlertAudience>(sp => sp.GetRequiredService<Reeve.Infrastructure.Alerts.AlertQueryService>());
        services.AddScoped<Reeve.Application.Alerts.IAlertSignInStateStore, Reeve.Infrastructure.Alerts.EfAlertSignInStateStore>();
        services.AddScoped<Reeve.Application.Alerts.AlertActionService>();
    }

    private static void RegisterPushDevices(IServiceCollection services)
    {
        services.AddScoped<IPushDeviceService, PushDeviceService>();
    }

    private static void RegisterSystemAlertBus(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>();
        services.AddSingleton<Reeve.PluginAbstractions.Alerts.ISystemAlertBus>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.IAlertSubscriberGrants>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberWithdrawal>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>());
    }
}
