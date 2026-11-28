namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed record MotionStretchEntry(DateTimeOffset Onset, bool Announced);

internal sealed record MotionRunState(Guid? StretchId, TimeSpan Lifetime);

internal interface IMotionStretchLedger
{
    Task<Guid?> GetOpenStretchAsync(Guid cameraId, CancellationToken cancellationToken);

    Task WriteOpeningAsync(Guid cameraId, Guid stretchId, DateTimeOffset onset, DateTimeOffset expectedEnd, CancellationToken cancellationToken);

    Task ExtendExpectedEndAsync(Guid cameraId, Guid stretchId, DateTimeOffset expectedEnd, CancellationToken cancellationToken);

    Task MarkAnnouncedAsync(Guid stretchId, CancellationToken cancellationToken);

    Task<DateTimeOffset?> GetExpectedEndAsync(Guid cameraId, Guid stretchId, CancellationToken cancellationToken);

    Task<MotionStretchEntry?> GetEntryAsync(Guid stretchId, CancellationToken cancellationToken);

    Task<MotionRunState> GetRunStateAsync(Guid cameraId, CancellationToken cancellationToken);

    Task<bool> TryClaimAsync(Guid stretchId, CancellationToken cancellationToken);

    Task CompleteAsync(Guid cameraId, Guid stretchId, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> GetOverdueAsync(DateTimeOffset cutoff, int limit, CancellationToken cancellationToken);
}
