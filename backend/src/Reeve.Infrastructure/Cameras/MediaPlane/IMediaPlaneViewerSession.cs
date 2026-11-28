using Reeve.Application.Cameras.MediaPlane;

namespace Reeve.Infrastructure.Cameras.MediaPlane;

public interface IMediaPlaneViewerSession
{
    ViewerNetwork ViewerNetwork { get; }

    bool Answered { get; }

    ViewerIceOutcome? Outcome { get; }

    bool ViewerHasSrflx { get; }

    bool PlaneHasSrflx { get; }

    bool PlaneHasPublicHost { get; }

    int DroppedInvalidViewerCandidates { get; }

    int DroppedNoResourceViewerCandidates { get; }

    int DroppedOverLimitViewerCandidates { get; }

    int FailedViewerCandidatePatches { get; }

    void ConfigureViewerIce(bool configured);

    void ReceiveViewerOutcome(ViewerIceOutcome outcome);
}
