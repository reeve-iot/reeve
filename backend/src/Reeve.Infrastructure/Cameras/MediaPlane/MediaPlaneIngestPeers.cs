using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public sealed partial class MediaPlaneIngestPeers(
    IClusterStatus status,
    IReplicaIdentity replica,
    TimeProvider time,
    ILogger<MediaPlaneIngestPeers> logger)
{
    public async Task<IReadOnlyList<Uri>> RunningIngestAddressesAsync(CancellationToken cancellationToken)
    {
        ClusterStatusRead roster;
        try
        {
            roster = await ClusterStatusReads.ReadBoundedAsync(status, time, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception failure)
        {
            LogRosterUnread(logger, failure);
            return [];
        }

        return roster.Members
            .Where(member => !string.Equals(member.ReplicaId, replica.ReplicaId, StringComparison.Ordinal)
                && ReplicaRunning.IsRunning(member))
            .Select(MediaPlaneIngestStatusSection.IngestAddressOf)
            .OfType<Uri>()
            .ToArray();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The cluster roster could not be read, so no other replica's media-plane path counts as held; this replica takes the path.")]
    private static partial void LogRosterUnread(ILogger logger, Exception exception);
}
