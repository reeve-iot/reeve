using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterAdapterGateway(IServiceCollection services)
    {
        services.AddSingleton<IWorkloadHandshakeRateLimiter, WorkloadHandshakeRateLimiter>();

        services.AddSingleton<WorkloadRegistrationFence>();
        services.AddSingleton<IWorkloadRegistrationFence>(sp => sp.GetRequiredService<WorkloadRegistrationFence>());
        services.AddSingleton<IPluginReloadGuard, WorkloadSessionReloadGuard>();

        services.AddSingleton<WorkloadDeviceIngestionResolver>();
        services.AddSingleton<IWorkloadDeviceIngestionResolver>(sp => sp.GetRequiredService<WorkloadDeviceIngestionResolver>());
        services.AddSingleton<LoggingWorkloadSessionSink>();
        services.AddSingleton<IPluginDataFrameRouter, PluginDataFrameRouter>();
        services.AddSingleton<DevicePipelineWorkloadSessionSink>();

        services.AddSingleton<KnownWorkloadInstanceIds>();
        services.AddSingleton<IWorkloadSessionDiagnosticsPruner, WorkloadSessionDiagnosticsPruner>();
        services.AddSingleton<WorkloadSessionDiagnosticsStore>();
        services.AddSingleton<IWorkloadSessionDiagnosticsRecorder>(sp => sp.GetRequiredService<WorkloadSessionDiagnosticsStore>());
        services.AddSingleton<IWorkloadSessionDiagnosticsReader>(sp => sp.GetRequiredService<WorkloadSessionDiagnosticsStore>());
    }
}
