using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class RedisOutageWarning(ILogger logger, string consequence)
{
    private int warned;

    public void Failed(Exception exception)
    {
        if (Interlocked.Exchange(ref warned, 1) == 0)
        {
            logger.LogWarning(exception, "Redis did not answer the camera motion gate; {Consequence}", consequence);
        }
    }

    public void Succeeded() => Volatile.Write(ref warned, 0);
}
