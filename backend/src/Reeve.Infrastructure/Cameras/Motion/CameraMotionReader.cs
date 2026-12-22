using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class CameraMotionReader(IBackendCluster cluster) : ICameraMotionReader
{
    public async Task<IReadOnlySet<Guid>> ReadCountedAsync(IReadOnlyCollection<Guid> cameraIds, CancellationToken cancellationToken)
    {
        var reads = cameraIds.Distinct()
            .Select(async id => (Camera: id, Counted: await cluster.Grains.GetGrain<ICameraMotionGrain>(id).IsCountedAsync().ConfigureAwait(false)))
            .ToArray();
        var answers = await Task.WhenAll(reads).WaitAsync(cancellationToken).ConfigureAwait(false);
        return answers.Where(answer => answer.Counted).Select(answer => answer.Camera).ToHashSet();
    }
}
