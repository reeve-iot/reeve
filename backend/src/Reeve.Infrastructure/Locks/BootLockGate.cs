using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Locks;

public static partial class BootLockGate
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);

    public static async Task RunAsync(
        ISessionLocks locks,
        string name,
        Func<Task> work,
        ILogger logger,
        TimeProvider time,
        CancellationToken cancellationToken = default)
    {
        await using var held = await WaitAsync(locks, name, logger, time, cancellationToken).ConfigureAwait(false);
        await work().ConfigureAwait(false);
    }

    private static async Task<IAsyncDisposable> WaitAsync(
        ISessionLocks locks, string name, ILogger logger, TimeProvider time, CancellationToken cancellationToken)
    {
        long? logged = null;
        while (true)
        {
            if (await locks.TryAcquireAsync(name, cancellationToken).ConfigureAwait(false) is { } held)
            {
                return held;
            }

            if (logged is not { } last || time.GetElapsedTime(last) >= LogInterval)
            {
                LogHeldElsewhere(logger, name);
                logged = time.GetTimestamp();
            }

            await Task.Delay(Interval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Another replica holds the start lock {Name}; waiting until it is free.")]
    private static partial void LogHeldElsewhere(ILogger logger, string name);
}
