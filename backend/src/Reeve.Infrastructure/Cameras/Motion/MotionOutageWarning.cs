using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class MotionOutageWarning(ILogger logger, string consequence)
{
    private int warned;

    public void Failed(Exception exception)
    {
        if (Interlocked.Exchange(ref warned, 1) == 0)
        {
            logger.LogWarning(exception, "The camera motion grain did not answer; {Consequence}", consequence);
        }
    }

    public void Succeeded() => Volatile.Write(ref warned, 0);
}
