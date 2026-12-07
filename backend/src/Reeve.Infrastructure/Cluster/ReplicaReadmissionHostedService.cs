using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster;

public sealed partial class ReplicaReadmissionHostedService(
    ReplicaEligibility eligibility,
    IReplicaPhase phase,
    ILogger<ReplicaReadmissionHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long readmitted = 0;
        try
        {
            while (true)
            {
                await eligibility.WaitForFenceAsync(readmitted, stoppingToken).ConfigureAwait(false);
                readmitted = await ReadmitAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task<long> ReadmitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var fences = eligibility.Fences;
            var seen = phase.Current;
            while (seen != ReplicaPhase.Serving)
            {
                seen = await phase.WaitForChangeAsync(seen, cancellationToken).ConfigureAwait(false);
            }

            if (eligibility.TryReadmit(fences))
            {
                LogReplicaServesAgain(logger, fences);
                return fences;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica serves again after fence {Fences}; its cluster work resumes.")]
    private static partial void LogReplicaServesAgain(ILogger logger, long fences);
}
