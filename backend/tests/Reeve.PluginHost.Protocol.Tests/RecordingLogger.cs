using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.Protocol.Tests;

internal sealed class RecordingLogger : ILogger
{
    private readonly Lock gate = new();
    private readonly List<Entry> entries = [];

    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (gate)
            {
                return [.. entries];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (gate)
        {
            entries.Add(new Entry(logLevel, formatter(state, exception), exception));
        }
    }

    internal sealed record Entry(LogLevel Level, string Message, Exception? Exception);
}
