using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.ProviderSwitch;

namespace Reeve.Infrastructure.Workloads.ManagedState;

public static class WorkloadManagedStateServiceCollectionExtensions
{
    public static IServiceCollection AddWorkloadManagedState(this IServiceCollection services)
    {
        services.AddScoped<IWorkloadProviderSwitchGate, WorkloadProviderSwitchGate>();
        services.AddScoped<IWorkloadManagedStateReader, WorkloadManagedStateReader>();
        return services;
    }
}
