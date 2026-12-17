using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.PluginHost.Cluster;

internal sealed partial class PoolSiloSupervisor(
    Func<CancellationToken, Task<IPoolSiloRun>> launch,
    PoolReadiness readiness,
    Func<ReconnectBackoff> newBackoff,
    TimeProvider timeProvider,
    ILogger logger)
{
    public async Task RunAsync(CancellationToken stop)
    {
        var backoff = newBackoff();
        while (!stop.IsCancellationRequested)
        {
            switch (await AttemptAsync(stop).ConfigureAwait(false))
            {
                case SiloAttempt.Stopped or SiloAttempt.Revoked:
                    return;
                case SiloAttempt.Failed failed:
                    backoff = failed.WasActive ? newBackoff() : backoff;
                    if (!await WaitAsync(failed.Reason, backoff.NextDelay(), stop).ConfigureAwait(false))
                    {
                        return;
                    }

                    break;
            }
        }
    }

    private async Task<SiloAttempt> AttemptAsync(CancellationToken stop)
    {
        var active = false;
        try
        {
            await using var silo = await launch(stop).ConfigureAwait(false);
            using var marked = readiness.SiloActive();
            active = true;
            await silo.Ended.WaitAsync(stop).ConfigureAwait(false);
            return new SiloAttempt.Failed("the silo stopped on its own", active);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return new SiloAttempt.Stopped();
        }
        catch (PoolTokenRevokedException)
        {
            return new SiloAttempt.Revoked();
        }
        catch (Exception exception)
        {
            return new SiloAttempt.Failed($"{exception.GetType().Name}: {exception.Message}", active);
        }
    }

    private async Task<bool> WaitAsync(string reason, TimeSpan delay, CancellationToken stop)
    {
        LogAttemptFailed(logger, reason, (long)delay.TotalMilliseconds);
        try
        {
            await Task.Delay(delay, timeProvider, stop).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool has no Orleans silo: {Reason}. The next attempt is in {DelayMilliseconds} ms. The session of the pool runs on meanwhile.")]
    private static partial void LogAttemptFailed(ILogger logger, string reason, long delayMilliseconds);

    private abstract record SiloAttempt
    {
        private SiloAttempt()
        {
        }

        public sealed record Stopped : SiloAttempt;

        public sealed record Revoked : SiloAttempt;

        public sealed record Failed(string Reason, bool WasActive) : SiloAttempt;
    }
}
