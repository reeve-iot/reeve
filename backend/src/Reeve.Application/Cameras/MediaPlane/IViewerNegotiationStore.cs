using Reeve.Contracts;

namespace Reeve.Application.Cameras.MediaPlane;

public enum ViewerNegotiationResult
{
    Connected,
    FellBack,
    NoFallback,
    Unreported,
}

public sealed record ViewerNegotiationRecord(
    DateTimeOffset StartedAt,
    bool Answered,
    bool PlaneSrflx,
    bool PlanePublicHost,
    bool ViewerSrflx,
    ViewerNetwork ViewerNetwork,
    ViewerNegotiationResult Result,
    ViewerIcePair? Pair,
    bool? IceConnected);

public interface IViewerNegotiationRecorder
{
    void Record(ViewerNegotiationRecord record);
}

public interface IViewerNegotiationStore
{
    Task AddAsync(ViewerNegotiationRecord record, CancellationToken cancellationToken);

    Task<MediaPlaneViewerStatsResponse> ReadStatsAsync(
        string window, DateTimeOffset since, CancellationToken cancellationToken);

    Task<bool> PlaneHasNoOffLanAddressAsync(DateTimeOffset since, CancellationToken cancellationToken);
}
