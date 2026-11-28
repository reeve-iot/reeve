using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

internal sealed class BabyMonitorTestLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> entries = [];
    public IReadOnlyList<string> Informations { get { lock (entries) return entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToArray(); } }
    public IReadOnlyList<string> Warnings { get { lock (entries) return entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToArray(); } }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (entries) entries.Add((logLevel, formatter(state, exception)));
    }
}
