using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Security;
using Sentry;
using Sentry.AspNetCore;

namespace Reeve.Api.Telemetry;

public static class ErrorReportingRegistration
{
    public const string EgressSubsystem = "core:error-reporting";

    public static ErrorReportingOptions AddReeveErrorReporting(this WebApplicationBuilder builder)
    {
        var options = ErrorReportingOptions.Read(builder.Configuration);
        builder.Services.AddSingleton(options);
        if (!options.Backend.Enabled) return options;

        builder.WebHost.UseSentry();
        builder.Services.AddSingleton<IConfigureOptions<SentryAspNetCoreOptions>>(sp =>
            new ConfigureOptions<SentryAspNetCoreOptions>(sentry => ConfigureBackend(
                sentry, options, sp.GetRequiredService<IAppVersionProvider>().InformationalVersion,
                () => CreateTransport(sp))));
        return options;
    }

    public static void ConfigureBackend(SentryOptions sentry, ErrorReportingOptions options, string release,
        Func<HttpMessageHandler> transport)
    {
        sentry.Dsn = options.Backend.Dsn;
        sentry.Environment = options.Environment;
        sentry.Release = release;
        sentry.SendDefaultPii = false;
        sentry.AutoSessionTracking = false;
        sentry.CaptureFailedRequests = false;
        sentry.DisableSentryHttpMessageHandler = true;
        sentry.TracePropagationTargets = new List<StringOrRegex>();
        sentry.CreateHttpMessageHandler = transport;
    }

    public static HttpMessageHandler CreateTransport(IServiceProvider services)
    {
        var guard = services.GetRequiredService<SsrfGuard>();
        var guardOptions = services.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
        return new EgressAttributionHandler(EgressSubsystem, services.GetRequiredService<IBlockedEgressRecorder>(),
            services.GetRequiredService<OpenEgressAlerts>())
        {
            InnerHandler = guard.CreateGuardedHandler(guardOptions.ConnectTimeout, guardOptions.RequestTimeout,
                allowAutoRedirect: false, tlsSubsystem: EgressSubsystem),
        };
    }
}
