using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterEgressGuard(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSsrfGuardOptions(configuration);
        services.AddSingleton<Reeve.Infrastructure.Security.EgressAllowlistProvider>();
        services.AddSingleton<Reeve.Infrastructure.Security.IEgressAllowlistProvider>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Security.EgressAllowlistProvider>());
        services.AddSingleton<SsrfGuard>();
        services.AddSingleton<Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider>();
    }

    private static void RegisterGuardedHttpClients(IServiceCollection services)
    {
        services.AddHttpClient("workflow-http-request")
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false, tlsSubsystem: "core:workflow-http");
            })
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>();

        services.AddHttpClient(Reeve.Infrastructure.Security.SsrfGuard.NotificationWebhookClientName)
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, tlsSubsystem: "core:webhook");
            })
            .AddEgressAttribution("core:webhook")
            .ConfigureHttpClient((sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                client.Timeout = opts.RequestTimeout;
            });

        services.AddHttpClient(Reeve.PluginAbstractions.PluginHttpClientNames.GuardedEgress)
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false, tlsSubsystem: "core:guarded-egress");
            })
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>()
            .ConfigureHttpClient((sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                client.Timeout = opts.RequestTimeout;
            });

        services.AddScoped<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder,
            Reeve.Infrastructure.Plugins.WorkflowHttpCallRecorder>();
        services.AddScoped<ReeveWorkflow.Core.Hosting.IWorkflowRunLogContributor>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder>());
    }

    private static void RegisterTlsOptions(IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<Reeve.Infrastructure.Configuration.TlsOptions>,
            Reeve.Infrastructure.Configuration.TlsOptionsValidator>();
        services.AddOptions<Reeve.Infrastructure.Configuration.TlsOptions>().ValidateOnStart();
    }

    internal static IServiceCollection AddSsrfGuardOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<SsrfGuardOptions>()
            .Bind(configuration.GetSection(SsrfGuardOptions.SectionName))
            .ValidateOnStart();
        return services;
    }
}
