using Microsoft.Extensions.Logging;

namespace Reeve.PluginDev.Declare;

internal sealed class RecordingLogger : ILogger
{
    private readonly List<string> entries = [];

    public IReadOnlyList<string> Entries => entries;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            entries.Add(formatter(state, exception));
        }
    }
}
