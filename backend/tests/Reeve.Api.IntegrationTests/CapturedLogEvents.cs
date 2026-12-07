using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Serilog.Core;
using Serilog.Events;

namespace Reeve.Api.IntegrationTests;

public sealed class CapturedLogEvents : ILogEventSink
{
    private readonly ConcurrentQueue<string> lines = new();

    public IReadOnlyList<string> Lines => [.. lines];

    public static CapturedLogEvents Attach(IWebHostBuilder builder)
    {
        var capture = new CapturedLogEvents();
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Serilog:MinimumLevel:Default"] = "Debug",
                ["Serilog:MinimumLevel:Override:Microsoft.AspNetCore"] = "Information",
            }));
        builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(capture));
        return capture;
    }

    public void Emit(LogEvent logEvent)
    {
        var properties = string.Join(", ", logEvent.Properties.Select(property => $"{property.Key}={property.Value}"));
        lines.Enqueue($"{logEvent.Level} {logEvent.RenderMessage()} [{properties}] {logEvent.Exception}");
    }
}
