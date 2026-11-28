using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;
using Npgsql;
using OpenTelemetry.Trace;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Observability;

namespace Reeve.Api.Telemetry;

public static class ReeveTracingRegistration
{
    public static IServiceCollection AddReeveTracing(
        this IServiceCollection services,
        string? endpoint,
        bool enableRedisInstrumentation,
        IKnownSecretRegistry knownSecrets)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return services;
        }

        services.AddSingleton<IHostedService>(_ => new ExceptionListenerActivation(knownSecrets));

        services.AddOpenTelemetry().WithTracing(tracing =>
        {
            tracing
                .AddSource(Reeve.Application.Abstractions.WorkflowTelemetryNames.ActivitySource)
                .AddSource(Reeve.Infrastructure.Plugins.PluginLaneTelemetry.SourceName)
                .AddProcessor(new KnownSecretActivityProcessor(knownSecrets))
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation(ReeveHttpClientTracing.Configure)
                .AddEntityFrameworkCoreInstrumentation()
                .AddNpgsql();

            if (enableRedisInstrumentation)
            {
                tracing.AddRedisInstrumentation();
            }

            tracing.AddOtlpExporter(otlp =>
            {
                otlp.Endpoint = new Uri(endpoint);
                otlp.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.HttpProtobuf;
            });
        });

        return services;
    }

    private sealed class ExceptionListenerActivation : IHostedService, IDisposable
    {
        private readonly ActivityListener listener;

        public ExceptionListenerActivation(IKnownSecretRegistry knownSecrets)
        {
            listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                    options.Parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded)
                        ? ActivitySamplingResult.AllDataAndRecorded
                        : ActivitySamplingResult.PropagationData,
                SampleUsingParentId = (ref ActivityCreationOptions<string> options) =>
                    ActivityContext.TryParse(options.Parent, null, out var parent)
                        && parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded)
                        ? ActivitySamplingResult.AllDataAndRecorded
                        : ActivitySamplingResult.PropagationData,
                ExceptionRecorder = (Activity activity, Exception exception, ref TagList tags) =>
                {
                    tags.Clear();
                    tags.Add("exception.type", exception.GetType().FullName ?? exception.GetType().Name);
                    tags.Add("exception.message", knownSecrets.Mask(exception.Message));
                    tags.Add("exception.stacktrace", knownSecrets.Mask(exception.ToString()));
                }
            };
            ActivitySource.AddActivityListener(listener);
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose() => listener.Dispose();
    }
}
