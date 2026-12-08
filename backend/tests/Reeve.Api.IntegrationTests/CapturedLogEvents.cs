using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Serilog.Core;
using Serilog.Events;

namespace Reeve.Api.IntegrationTests;

internal sealed record CapturedEvent(LogEventLevel Level, string Template, string? PoolId, string? OwnerPoolId, string Text);

public sealed class CapturedLogEvents : ILogEventSink
{
    private readonly ConcurrentQueue<string> lines = new();
    private readonly ConcurrentQueue<CapturedEvent> events = new();

    public IReadOnlyList<string> Lines => [.. lines];

    internal IReadOnlyList<CapturedEvent> Events => [.. events];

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
        var text = string.Join('\n', [logEvent.RenderMessage(CultureInfo.InvariantCulture), .. logEvent.Properties.Select(property => property.Value.ToString()), logEvent.Exception?.ToString() ?? string.Empty]);
        events.Enqueue(new CapturedEvent(logEvent.Level, logEvent.MessageTemplate.Text, Scalar(logEvent, "PoolId"), Scalar(logEvent, "OwnerPoolId"), text));
    }

    internal int Count(LogEventLevel level, string template, string poolId, string? ownerPoolId = null) =>
        events.Count(entry => entry.Level == level && entry.Template == template && entry.PoolId == poolId && entry.OwnerPoolId == ownerPoolId);

    private static string? Scalar(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: string text } ? text : null;
}
