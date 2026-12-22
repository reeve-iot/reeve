using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed partial class MediaPlaneIngestPeers(IFleetReports fleetReports, ILogger<MediaPlaneIngestPeers> logger)
{
    public async Task<IReadOnlyList<Uri>> RunningIngestAddressesAsync(CancellationToken cancellationToken)
    {
        Fleet fleet;
        try
        {
            fleet = await fleetReports.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            LogFleetUnread(logger, failure);
            return [];
        }

        return fleet.Replicas
            .Where(replica => !replica.IsCurrent)
            .Select(replica => replica.Report?.MediaPlaneIngestAddress)
            .OfType<string>()
            .Select(address => new Uri(address))
            .ToArray();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The replicas could not be read, so no other replica's media-plane path counts as held; this replica takes the path.")]
    private static partial void LogFleetUnread(ILogger logger, Exception exception);
}
