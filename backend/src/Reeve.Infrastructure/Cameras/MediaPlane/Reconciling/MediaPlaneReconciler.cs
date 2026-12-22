using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;

public sealed class MediaPlaneReconciler(ReconcileDbContextFactory contexts) : IReconciler
{
    public const string Type = "media_plane";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        return new ReconcileResult(await MediaPlaneConfigGroup.LoadAsync(db, cancellationToken));
    }
}
