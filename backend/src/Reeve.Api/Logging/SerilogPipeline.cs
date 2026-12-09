using Serilog;
using Serilog.Sinks.Grafana.Loki;

namespace Reeve.Api.Logging;

public static class SerilogPipeline
{
    public static LoggerConfiguration ApplyRootSettings(this LoggerConfiguration configuration, SerilogOptions options)
    {
        configuration.MinimumLevel.Is(options.MinimumLevel.Default);
        foreach (var (source, level) in options.MinimumLevel.Override)
            configuration.MinimumLevel.Override(source, level);

        configuration.Destructure.ToMaximumDepth(options.Destructuring.MaximumDepth)
            .Destructure.ToMaximumStringLength(options.Destructuring.MaximumStringLength)
            .Destructure.ToMaximumCollectionCount(options.Destructuring.MaximumCollectionCount);

        foreach (var (name, value) in options.Properties)
            configuration.Enrich.WithProperty(name, value);
        return configuration;
    }

    public static LoggerConfiguration WriteToConfiguredSinks(this LoggerConfiguration configuration,
        SerilogOptions options, HttpMessageHandler? lokiHandler = null)
    {
        if (options.Console.Enabled)
            configuration.WriteTo.Console(outputTemplate: options.Console.OutputTemplate);

        var loki = options.Loki;
        if (loki.IsEnabled)
        {
            configuration.WriteTo.GrafanaLoki(
                loki.Uri!,
                labels: [.. loki.Labels.Select(label => new LokiLabel { Key = label.Key, Value = label.Value })],
                propertiesAsLabels: [.. loki.PropertiesAsLabels],
                credentials: string.IsNullOrEmpty(loki.Credentials.Login)
                    ? null
                    : new LokiCredentials { Login = loki.Credentials.Login, Password = loki.Credentials.Password! },
                tenant: loki.Tenant,
                httpMessageHandler: lokiHandler,
                restrictedToMinimumLevel: loki.MinimumLevel);
        }

        return configuration;
    }
}
