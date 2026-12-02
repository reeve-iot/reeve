using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.Protocol.Tests;

internal sealed class RecordingLogger : ILogger
{
    private readonly Lock gate = new();
    private readonly List<Entry> entries = [];
    private readonly List<(Func<Entry, bool> Match, TaskCompletionSource Signal)> waiting = [];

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

    public Task WaitForAsync(Func<Entry, bool> match, TimeSpan guard)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (entries.Any(match))
            {
                return Task.CompletedTask;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((match, signal));
        }

        return signal.Task.WaitAsync(guard);
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (gate)
        {
            var entry = new Entry(logLevel, formatter(state, exception), exception);
            entries.Add(entry);
            foreach (var wait in waiting.Where(wait => wait.Match(entry)).ToList())
            {
                waiting.Remove(wait);
                wait.Signal.TrySetResult();
            }
        }
    }

    internal sealed record Entry(LogLevel Level, string Message, Exception? Exception);
}
