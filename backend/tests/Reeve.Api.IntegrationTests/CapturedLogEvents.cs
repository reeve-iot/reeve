using System.Collections.Concurrent;
using System.Globalization;
using Serilog.Core;
using Serilog.Events;

namespace Reeve.Api.IntegrationTests;

internal sealed record CapturedEvent(LogEventLevel Level, string Template, string? PoolId, string? OwnerPoolId, string Text);

internal sealed class CapturedLogEvents : ILogEventSink
{
    private readonly ConcurrentQueue<CapturedEvent> events = new();

    internal IReadOnlyList<CapturedEvent> Events => [.. events];

    public void Emit(LogEvent logEvent)
    {
        var text = string.Join('\n', [logEvent.RenderMessage(CultureInfo.InvariantCulture), .. logEvent.Properties.Select(property => property.Value.ToString()), logEvent.Exception?.ToString() ?? string.Empty]);
        events.Enqueue(new CapturedEvent(logEvent.Level, logEvent.MessageTemplate.Text, Scalar(logEvent, "PoolId"), Scalar(logEvent, "OwnerPoolId"), text));
    }

    internal int Count(LogEventLevel level, string template, string poolId, string? ownerPoolId = null) =>
        events.Count(entry => entry.Level == level && entry.Template == template && entry.PoolId == poolId && entry.OwnerPoolId == ownerPoolId);

    private static string? Scalar(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: string text } ? text : null;
}
