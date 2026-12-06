using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

    public bool ThrowOnEveryLevel { get; init; }

    private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _logged = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries => _entries.ToArray();

    public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Logged => _logged.ToArray();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (ThrowOnEveryLevel)
            throw new InvalidOperationException("sink failed");
        var message = formatter(state, exception);
        _entries.Enqueue((logLevel, message));
        _logged.Enqueue((logLevel, message, exception));
    }

    public async Task<(LogLevel Level, string Message)?> WaitForAsync(string fragment, TimeSpan within)
    {
        (LogLevel Level, string Message)? Find()
        {
            foreach (var entry in Entries)
                if (entry.Message.Contains(fragment, StringComparison.Ordinal))
                    return entry;
            return null;
        }

        try { await Spin.UntilAsync(() => Find() is not null, within); }
        catch (TimeoutException) { }
        return Find();
    }
}
