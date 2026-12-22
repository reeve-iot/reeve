using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class WebhooksRegistration
{
    public static IServiceCollection AddWebhooks(this IServiceCollection services)
    {
        services.AddSingleton<IWebhookTriggerService, WebhookTriggerService>();
        services.AddScoped<IWebhookManagementService, WebhookManagementService>();
        return services;
    }
}
