using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed record RecordedLog(string Category, LogLevel Level, Exception? Exception, IReadOnlyDictionary<string, object?> Values);

internal sealed class TrustedKeysLogRecorder : ILoggerProvider
{
    private readonly object gate = new();
    private readonly List<RecordedLog> entries = [];

    public IReadOnlyList<RecordedLog> Entries
    {
        get
        {
            lock (gate) return [.. entries];
        }
    }

    public ILogger<T> For<T>() => new Logger<T>(new LoggerFactory([this]));

    public ILogger CreateLogger(string categoryName) => new Recorder(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Recorder(TrustedKeysLogRecorder owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                foreach (var pair in pairs) values[pair.Key] = pair.Value;
            lock (owner.gate) owner.entries.Add(new RecordedLog(category, logLevel, exception, values));
        }
    }
}
