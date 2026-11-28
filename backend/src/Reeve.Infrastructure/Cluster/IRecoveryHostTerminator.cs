using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Cluster;

public interface IRecoveryHostTerminator
{
    void ScheduleStop(string reason);
}

public sealed class HostLifetimeRecoveryTerminator(
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<HostLifetimeRecoveryTerminator> logger) : IRecoveryHostTerminator
{
    private static readonly TimeSpan FlushDelay = TimeSpan.FromMilliseconds(500);

    public void ScheduleStop(string reason)
    {
        _ = StopAfterFlushAsync(reason);
    }

    internal async Task StopAfterFlushAsync(string reason)
    {
        logger.LogWarning("Recovery plane: stopping this host in {DelayMs}ms. Reason: {Reason}", FlushDelay.TotalMilliseconds, reason);
        await Task.Delay(FlushDelay, time).ConfigureAwait(false);
        lifetime.StopApplication();
    }
}
