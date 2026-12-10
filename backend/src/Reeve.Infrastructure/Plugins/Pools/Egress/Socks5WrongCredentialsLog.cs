using System.Net;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed partial class Socks5WrongCredentialsLog(TimeProvider timeProvider, ILogger logger, IPEndPoint endPoint)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly LogThrottle throttle = new(timeProvider, Interval);

    private int attempts;

    public void Record()
    {
        Interlocked.Increment(ref attempts);
        if (throttle.Due())
        {
            LogWrongCredentials(logger, endPoint, Interlocked.Exchange(ref attempts, 0));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A SOCKS5 client presented credentials that match no running binding on {EndPoint}; {Count} since the previous line.")]
    private static partial void LogWrongCredentials(ILogger logger, IPEndPoint endPoint, int count);
}
