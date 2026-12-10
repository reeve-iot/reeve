using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost;

internal static class PoolConsoleLogging
{
    private const string UtcTimestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z' ";

    public static ILoggerFactory Create(bool utcTimestamp) => LoggerFactory.Create(logging => logging
        .AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            if (utcTimestamp)
            {
                options.UseUtcTimestamp = true;
                options.TimestampFormat = UtcTimestampFormat;
            }
        })
        .AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace));
}
