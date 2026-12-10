using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

internal sealed class RecordingLogger : ILogger<PluginInstanceManager>
{
    private readonly Lock _gate = new();
    private readonly List<(LogLevel Level, Exception? Exception, string Message)> _entries = [];
    private readonly List<(string Message, TaskCompletionSource<(LogLevel Level, Exception? Exception, string Message)> Seen)> _waits = [];

    internal IReadOnlyList<(LogLevel Level, Exception? Exception, string Message)> Entries
    {
        get { lock (_gate) return _entries.ToArray(); }
    }

    internal void Clear()
    {
        lock (_gate) _entries.Clear();
    }

    internal Task<(LogLevel Level, Exception? Exception, string Message)> WaitFor(string message)
    {
        var seen = new TaskCompletionSource<(LogLevel Level, Exception? Exception, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _waits.Add((message, seen));
        return seen.Task;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var entry = (logLevel, exception, formatter(state, exception));
        List<TaskCompletionSource<(LogLevel Level, Exception? Exception, string Message)>> matched;
        lock (_gate)
        {
            _entries.Add(entry);
            matched = _waits.Where(wait => wait.Message == entry.Item3).Select(wait => wait.Seen).ToList();
        }

        foreach (var seen in matched)
            seen.TrySetResult(entry);
    }
}
