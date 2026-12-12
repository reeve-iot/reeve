using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Application.Generations;
using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed class ViewerNegotiationRecorder(
    IServiceScopeFactory scopes,
    MediaPlaneMetrics metrics,
    ILogger<ViewerNegotiationRecorder> logger) : IViewerNegotiationRecorder
{
    public void Record(ViewerNegotiationRecord record)
    {
        metrics.RecordViewerNegotiation(
            ViewerNegotiationLabels.Result(record.Result),
            ViewerNegotiationLabels.Pair(record.Pair) ?? "none",
            ViewerNegotiationLabels.Network(record.ViewerNetwork),
            record.PlaneSrflx);
        _ = UnflowedStart.Run(() => Task.Run(() => InsertAsync(record)));
    }

    private async Task InsertAsync(ViewerNegotiationRecord record)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IViewerNegotiationStore>()
                .AddAsync(record, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException failure)
        {
            logger.LogDebug(failure, "A media-plane viewer negotiation ended after shutdown and was not recorded.");
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "A media-plane viewer negotiation could not be recorded.");
        }
    }
}
