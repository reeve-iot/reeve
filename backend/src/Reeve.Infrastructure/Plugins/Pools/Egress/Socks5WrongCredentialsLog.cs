using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed partial class Socks5WrongCredentialsLog(TimeProvider timeProvider, ILogger logger)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private const long Never = long.MinValue;

    private long lastLogged = Never;
    private int attempts;

    public void Record()
    {
        Interlocked.Increment(ref attempts);
        while (true)
        {
            var last = Interlocked.Read(ref lastLogged);
            var now = timeProvider.GetTimestamp();
            if (last != Never && timeProvider.GetElapsedTime(last, now) < Interval)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref lastLogged, now, last) == last)
            {
                LogWrongCredentials(logger, Interlocked.Exchange(ref attempts, 0));
                return;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A SOCKS5 client presented credentials that match no running instance ({Count} attempts since the previous line).")]
    private static partial void LogWrongCredentials(ILogger logger, int count);
}
