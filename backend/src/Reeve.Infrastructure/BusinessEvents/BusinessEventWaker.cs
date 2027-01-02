using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.BusinessEvents;

internal sealed partial class BusinessEventWaker(
    IBackendCluster cluster,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<BusinessEventWaker> logger) : IWriterChangeFollower
{
    private static readonly IReadOnlySet<ChangeKind> Followed = new HashSet<ChangeKind> { ChangeKind.BusinessEvent };

    private readonly WorkCycle cycle = new();

    public IReadOnlySet<ChangeKind> Kinds => Followed;

    public Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct)
    {
        if (cycle.Ask())
        {
            _ = UnflowedStart.Run(() => WakeAsync(lifetime.ApplicationStopping));
        }

        return Task.CompletedTask;
    }

    private async Task WakeAsync(CancellationToken stopping)
    {
        try
        {
            do
            {
                await UntilAcceptedAsync(stopping).ConfigureAwait(false);
            }
            while (cycle.Done());
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            cycle.Stop();
        }
    }

    private async Task UntilAcceptedAsync(CancellationToken stopping)
    {
        for (var failures = 0; ; failures++)
        {
            try
            {
                await cluster.Grains.GetGrain<IBusinessEventDispatcher>(0).Wake().WaitAsync(stopping).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (!stopping.IsCancellationRequested)
            {
                LogNotAccepted(logger, exception, RetryPauses.After(failures).TotalSeconds);
            }

            await Task.Delay(RetryPauses.After(failures), time, stopping).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The dispatcher of business events could not be woken and is tried again in {Seconds} s.")]
    private static partial void LogNotAccepted(ILogger logger, Exception exception, double seconds);
}
