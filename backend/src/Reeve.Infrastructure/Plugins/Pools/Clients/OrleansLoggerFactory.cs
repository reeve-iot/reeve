using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

internal sealed class OrleansLoggerFactory(ILoggerFactory inner, LogLevel orleansFloor = LogLevel.Error) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => new FlooredLogger(inner.CreateLogger(categoryName), FloorOf(categoryName));

    private LogLevel FloorOf(string categoryName) => categoryName switch
    {
        "Orleans.Messaging.GatewayManager" => LogLevel.Critical,
        _ when categoryName.StartsWith("Orleans", StringComparison.Ordinal) => orleansFloor,
        _ => LogLevel.Trace,
    };

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose()
    {
    }

    private sealed class FlooredLogger(ILogger inner, LogLevel floor) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel >= floor && inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
        }
    }
}
