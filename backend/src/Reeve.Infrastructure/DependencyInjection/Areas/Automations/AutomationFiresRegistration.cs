using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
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
        services.AddSingleton<DroppedPayloadKeyNotes>();
        services.AddSingleton<EngineAutomationRunStarts>();
        services.AddSingleton<IAutomationRunStarts>(sp => sp.GetRequiredService<EngineAutomationRunStarts>());
        services.AddHostedService(sp => sp.GetRequiredService<EngineAutomationRunStarts>());
        services.AddSingleton<AutomationFires>();
        services.AddSingleton<IAutomationFires>(sp => sp.GetRequiredService<AutomationFires>());
        services.AddHostedService(sp => sp.GetRequiredService<AutomationFires>());
        return services;
    }
}
