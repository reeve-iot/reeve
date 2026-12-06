using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingLogger : ILogger
{
    private readonly object gate = new();
    private readonly List<LoggedEntry> entries = [];

    public IReadOnlyList<LoggedEntry> Entries
    {
        get
        {
            lock (gate)
            {
                return entries.ToList();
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
            entries.Add(new LoggedEntry(logLevel, eventId, formatter(state, exception)));
        }
    }

    internal sealed record LoggedEntry(LogLevel Level, EventId EventId, string Message);
}
