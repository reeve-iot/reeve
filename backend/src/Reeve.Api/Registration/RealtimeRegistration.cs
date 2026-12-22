using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Api.Services;
using Reeve.Application.Automations;
using Reeve.Application.Devices;

namespace Reeve.Api.Registration;

internal static class RealtimeRegistration
{
    public static void AddReeveRealtime(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSignalR();
        services.AddSingleton(typeof(HubLifetimeManager<>), typeof(RelayHubLifetimeManager<>));
        services.AddHostedService<Reeve.Api.Workloads.WorkloadReauthSweepService>();
        services.AddSingleton<Reeve.Api.Flows.FlowSubmitRouter>();
        services.AddHostedService<Reeve.Api.Flows.FlowSubmitRelayHandlers>();
        services.AddSingleton<IUserIdProvider, NameIdentifierUserIdProvider>();
        services.AddSingleton<IUserConnectionRegistry, UserConnectionRegistry>();
        services.AddSingleton<Reeve.Api.Hubs.CredentialConnectionRegistry>();
        services.AddSingleton<Reeve.Api.Hubs.AdminConnectionRegistry>();
        services.AddAdminPermissionRevalidationOptions(configuration);
        services.AddScoped<Reeve.Api.Hubs.IAdminPermissionLookup, Reeve.Api.Hubs.DatabaseAdminPermissionLookup>();
        services.AddHostedService<Reeve.Api.Hubs.AdminPermissionRevalidationService>();
        services.AddSingleton<Reeve.Application.Authentication.IHubCredentialRevocationNotifier, Reeve.Api.Hubs.HubCredentialRevocationNotifier>();
        services.AddHostedService<Reeve.Api.Hubs.HubCredentialRevocationListener>();
        services.AddOptions<Reeve.Api.Hubs.HubCredentialRevalidationOptions>()
            .Bind(configuration.GetSection("SignalR:CredentialRevalidation"))
            .Validate(options => options.Interval >= TimeSpan.FromSeconds(1) && options.Interval <= TimeSpan.FromDays(30), "SignalR credential revalidation interval must be between one second and thirty days.")
            .ValidateOnStart();
        services.AddScoped<Reeve.Api.Hubs.IHubCredentialStateSource, Reeve.Api.Hubs.DatabaseHubCredentialStateSource>();
        services.AddScoped<Reeve.Api.Hubs.HubCredentialRevalidationService>();
        services.AddHostedService<Reeve.Api.Hubs.HubCredentialRevalidationHostedService>();
        services.AddSingleton<IDeviceRealtimeNotifier, SignalRDeviceRealtimeNotifier>();
        services.AddScoped<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingDeltaNotifier, Reeve.Api.Realtime.DeviceModelFindingDeltaNotifier>();
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, SignalRLogicalDeviceRealtimeNotifier>();
        services.AddSingleton<Reeve.Application.Alerts.IAlertChangeNotifier, Reeve.Api.Realtime.SignalRAlertChangeNotifier>();
        services.AddSingleton<Reeve.Workloads.Abstractions.IWorkloadStatusRealtimeNotifier, Reeve.Api.Realtime.SignalRWorkloadStatusRealtimeNotifier>();
    }

    public static void AddReeveRealtimeNotifiers(this IServiceCollection services)
    {
        services.AddSingleton<IAutomationNotificationService, AutomationNotificationService>();
        services.AddSingleton<Reeve.Api.Realtime.SignalRBabyMonitorMessageSender>();
        services.AddSingleton<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>(sp => sp.GetRequiredService<Reeve.Api.Realtime.SignalRBabyMonitorMessageSender>());
        services.AddSingleton<IWorkflowExecutionNotifier, Reeve.Api.Services.WorkflowExecutionNotifier>();
        services.AddSingleton<Reeve.Application.Automations.IWorkflowDebugNotifier, Reeve.Api.Services.WorkflowDebugNotifier>();
    }

    public static void MapUpdateHubs(this WebApplication app)
    {
        app.MapHub<DeviceUpdatesHub>(DeviceUpdatesHub.Route, options => options.Transports = HttpTransportType.WebSockets)
            .DisableRateLimiting();
        app.MapHub<WorkflowExecutionHub>(WorkflowExecutionHub.Route, options => options.Transports = HttpTransportType.WebSockets)
            .DisableRateLimiting();
        app.MapHub<AdminUpdatesHub>(AdminUpdatesHub.Route, options => options.Transports = HttpTransportType.WebSockets)
            .DisableRateLimiting();
    }

    public static void MapDiagnosticsHubs(this WebApplication app)
    {
        app.MapHub<WorkflowDebugHub>(WorkflowDebugHub.Route, options => options.Transports = HttpTransportType.WebSockets)
            .DisableRateLimiting();
        app.MapHub<WorkloadLogStreamHub>(WorkloadLogStreamHub.Route, options => options.Transports = HttpTransportType.WebSockets)
            .DisableRateLimiting();
    }
}
