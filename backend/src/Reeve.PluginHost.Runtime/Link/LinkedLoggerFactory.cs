using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Link;

internal sealed class LinkedLoggerFactory : ILoggerFactory
{
    private volatile Sink sink = new(null, LogLevel.Warning);

    public void Use(FrameLink link, LogLevel level) => sink = new Sink(link, level);

    public ILogger CreateLogger(string categoryName) => new LinkedLogger(this, categoryName);

    public void AddProvider(ILoggerProvider provider) =>
        throw new NotSupportedException("The log of a native plugin goes to the pool.");

    public void Dispose()
    {
    }

    private sealed record Sink(FrameLink? Link, LogLevel Level);

    private sealed class LinkedLogger(LinkedLoggerFactory factory, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        private static string Cut(string text) => PoolCallLimits.CutTo(text, LogWindow.TextLength);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= factory.sink.Level;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel) && factory.sink.Link is { } link)
            {
                var line = new LinkLogLine(category, logLevel, Cut(formatter(state, exception)), exception is null ? null : Cut(exception.ToString()));
                link.PostUnlessBusy(LinkTargets.Log, JsonSerializer.SerializeToUtf8Bytes(line, LinkJson.Default.LinkLogLine));
            }
        }
    }
}
