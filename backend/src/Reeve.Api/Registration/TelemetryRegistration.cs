using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Reeve.Api.Diagnostics;
using Reeve.Api.Logging;
using Reeve.Api.Telemetry;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Observability;
using Serilog;

namespace Reeve.Api.Registration;

internal static class TelemetryRegistration
{
    public static void AddReeveLogging(
        this WebApplicationBuilder builder,
        StartupLogBuffer startupLogBuffer,
        DiagnosticsLogBuffer? diagnosticsLogBuffer,
        KnownSecretRegistry knownSecrets)
    {
        var errorReporting = builder.AddReeveErrorReporting();

        builder.Host.UseSerilog((context, services, configuration) =>
        {
            var sinksConfiguration = new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .ReadFrom.Configuration(SerilogConfigurationSplit.ForConfiguredSinks(context.Configuration))
                .ReadFrom.Services(services)
                .WriteTo.Sink(new StartupLogBufferSink(startupLogBuffer, knownSecrets));
            if (diagnosticsLogBuffer is not null)
                sinksConfiguration.WriteTo.Sink(new DiagnosticsLogBufferSink(diagnosticsLogBuffer, knownSecrets));
            if (errorReporting.Backend.Enabled)
                sinksConfiguration.WriteTo.Sentry(sentry =>
                {
                    sentry.MinimumEventLevel = Serilog.Events.LogEventLevel.Error;
                    sentry.MinimumBreadcrumbLevel = Serilog.Events.LogEventLevel.Information;
                });
            var configuredSinks = sinksConfiguration.CreateLogger();

            configuration
                .ReadFrom.Configuration(SerilogConfigurationSplit.ForRoot(context.Configuration))
                .Filter.ByExcluding(ExpectedLogNoiseFilter.IsExpected)
                .Enrich.FromLogContext()
                .WriteTo.Sink(new KnownSecretMaskingSink(configuredSinks, knownSecrets));
        }, preserveStaticLogger: true);
    }

    public static bool AddReeveTelemetry(this IServiceCollection services, IConfiguration configuration, KnownSecretRegistry knownSecrets)
    {
        var otlpMetricsEndpoint = TelemetryConfig.NormalizeOtlpEndpoint(configuration["OpenTelemetry:MetricsEndpoint"]);
        var otlpTracesEndpoint = TelemetryConfig.NormalizeOtlpEndpoint(configuration["OpenTelemetry:TracesEndpoint"]);
        var enableRedisTracing = configuration.GetValue<bool?>("OpenTelemetry:EnableRedisInstrumentation") ?? false;
        var prometheusEnabled = TelemetryConfig.PrometheusEnabled(configuration);
        var metricCardinalityLimit = configuration.GetValue<int?>("OpenTelemetry:MetricCardinalityLimit");

        services.AddSingleton<DomainMetrics>();
        services.AddSingleton<AnalyticsMetrics>();

        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(
                serviceName: "Reeve.Api",
                serviceVersion: typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0"))
            .WithMetrics(metrics =>
            {
                metrics.AddReeveHostMetrics(metricCardinalityLimit);

                metrics.AddReeveOtlpMetricsExporter(otlpMetricsEndpoint);

                if (prometheusEnabled)
                {
                    metrics.AddPrometheusExporter();
                }
            });

        services.AddReeveTracing(otlpTracesEndpoint, enableRedisTracing, knownSecrets);

        return prometheusEnabled;
    }
}
