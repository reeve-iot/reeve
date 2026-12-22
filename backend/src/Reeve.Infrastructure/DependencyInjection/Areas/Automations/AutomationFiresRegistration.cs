using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class AutomationFiresRegistration
{
    public static IServiceCollection AddAutomationFires(this IServiceCollection services)
    {
        services.AddSingleton<ITriggerStateCondition, StateChangeStateCondition>();
        services.AddSingleton<TriggerStateConditionRegistry>();
        services.AddSingleton<IWorkflowOwnerDeviceView, WorkflowOwnerDeviceView>();
        services.AddSingleton<AutomationTriggerMatchGate>();
        return services;
    }
}
