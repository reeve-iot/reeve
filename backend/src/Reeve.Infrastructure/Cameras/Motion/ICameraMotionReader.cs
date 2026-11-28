namespace Reeve.Infrastructure.Cameras.Motion;

public interface ICameraMotionReader
{
    Task<IReadOnlySet<Guid>> ReadCountedAsync(IReadOnlyCollection<Guid> cameraIds, CancellationToken cancellationToken);
}
