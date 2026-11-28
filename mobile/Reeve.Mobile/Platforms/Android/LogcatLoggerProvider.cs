using Microsoft.Extensions.Logging;
using AndroidLog = Android.Util.Log;

namespace Reeve.Mobile.Platforms.Android;

public sealed class LogcatLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new LogcatLogger(TagFor(categoryName));

    public void Dispose()
    {
    }

    private static string TagFor(string categoryName)
    {
        var dot = categoryName.LastIndexOf('.');
        return dot >= 0 && dot < categoryName.Length - 1 ? categoryName[(dot + 1)..] : categoryName;
    }

    private sealed class LogcatLogger(string tag) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            if (exception is not null)
            {
                message = $"{message}: {exception}";
            }

            switch (logLevel)
            {
                case LogLevel.Trace:
                    AndroidLog.Verbose(tag, message);
                    break;
                case LogLevel.Debug:
                    AndroidLog.Debug(tag, message);
                    break;
                case LogLevel.Information:
                    AndroidLog.Info(tag, message);
                    break;
                case LogLevel.Warning:
                    AndroidLog.Warn(tag, message);
                    break;
                default:
                    AndroidLog.Error(tag, message);
                    break;
            }
        }
    }
}
