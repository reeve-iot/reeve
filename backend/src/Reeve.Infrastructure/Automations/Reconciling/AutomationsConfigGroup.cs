using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Automations.Reconciling;

public static class AutomationsConfigGroup
{
    public static IServiceCollection AddAutomationsConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<(List<AutomationRow> Automations, List<TriggerRow> Triggers), AutomationState>(
            ConfigGroup.Automations,
            (read, ct) => AutomationStateLoader.LoadAsync(read.Db, ct),
            (rows, _) => AutomationState.Build(rows.Automations, rows.Triggers))
        .AddConfigReaction<AutomationState>(sp =>
        {
            var triggers = sp.GetRequiredService<AutomationTriggerReloader>();
            return (_, _) =>
            {
                triggers.RequestSyncHere();
                return Task.CompletedTask;
            };
        });
}
