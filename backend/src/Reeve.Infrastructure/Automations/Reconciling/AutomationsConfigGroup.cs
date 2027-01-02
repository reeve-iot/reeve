using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Automations.Reconciling;

public static class AutomationsConfigGroup
{
    public static IServiceCollection AddAutomationsConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<AutomationRows, AutomationState>(
            ConfigGroup.Automations,
            AutomationStateLoader.Parts,
            (rows, _) => AutomationState.Build(rows.Automations, rows.Triggers));
}
