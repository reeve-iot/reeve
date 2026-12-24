using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.Tests;

internal sealed class RecordingLoggerFactory : ILoggerFactory
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<Entry> entries = [];
    private readonly List<string> categories = [];
    private readonly List<(Func<Entry, bool> Match, int Times, TaskCompletionSource Signal)> waiting = [];

    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (gate)
            {
                return entries.ToList();
            }
        }
    }

    public IReadOnlyList<string> CreatedCategories
    {
        get
        {
            lock (gate)
            {
                return categories.ToList();
            }
        }
    }

    public Task WaitForAsync(Func<Entry, bool> match, int times = 1)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (entries.Count(match) >= times)
            {
                return Task.CompletedTask;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((match, times, signal));
        }

        return signal.Task.WaitAsync(HangGuard);
    }

    public ILogger CreateLogger(string categoryName)
    {
        lock (gate)
        {
            categories.Add(categoryName);
        }

        return new Recorder(this, categoryName);
    }

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private void Record(Entry entry)
    {
        lock (gate)
        {
            entries.Add(entry);
            foreach (var wait in waiting.Where(wait => wait.Match(entry) && entries.Count(wait.Match) >= wait.Times).ToList())
            {
                waiting.Remove(wait);
                wait.Signal.TrySetResult();
            }
        }
    }

    internal sealed record Entry(LogLevel Level, string Category, string Message, Exception? Exception);

    private sealed class Recorder(RecordingLoggerFactory owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Record(new Entry(logLevel, category, formatter(state, exception), exception));
    }
}
