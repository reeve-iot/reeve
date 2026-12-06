using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolLogger(PoolLogForwarder forwarder, LogLevel minimumLevel) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && Enum.IsDefined(logLevel) && logLevel >= minimumLevel;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        forwarder.Enqueue(new LogEntry((int)logLevel, eventId.Id, eventId.Name, formatter(state, exception), exception?.ToString()));
    }
}
