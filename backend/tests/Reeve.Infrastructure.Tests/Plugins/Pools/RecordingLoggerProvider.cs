using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class RecordingLoggerProvider : ILoggerProvider
{
    private readonly object gate = new();
    private readonly List<(LogLevel Level, string Message)> entries = [];
    private readonly List<(string Category, LogLevel Level, string Message)> categorized = [];

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (gate)
            {
                return [.. entries];
            }
        }
    }

    public IReadOnlyList<(string Category, LogLevel Level, string Message)> Categorized
    {
        get
        {
            lock (gate)
            {
                return [.. categorized];
            }
        }
    }

    public Func<string, bool>? ThrowWhen { get; set; }

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class RecordingLogger(RecordingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (owner.gate)
            {
                owner.entries.Add((logLevel, message));
                owner.categorized.Add((category, logLevel, message));
            }

            if (owner.ThrowWhen?.Invoke(message) == true)
            {
                throw new InvalidOperationException("The logger provider failed.");
            }
        }
    }
}
