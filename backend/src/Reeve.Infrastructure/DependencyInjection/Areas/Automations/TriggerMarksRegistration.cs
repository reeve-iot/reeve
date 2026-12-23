using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations.Marks;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class TriggerMarksRegistration
{
    public static IServiceCollection AddTriggerMarks(this IServiceCollection services)
    {
        services.AddSingleton<ITriggerMarks, TriggerMarks>();
        return services;
    }
}
