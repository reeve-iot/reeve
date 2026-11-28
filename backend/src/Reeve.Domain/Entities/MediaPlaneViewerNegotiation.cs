namespace Reeve.Domain.Entities;

public sealed class MediaPlaneViewerNegotiation
{
    public const string NetworkHome = "home";
    public const string NetworkOutside = "outside";
    public const string NetworkUnknown = "unknown";

    public const string ResultConnected = "connected";
    public const string ResultFellBack = "fell-back";
    public const string ResultNoFallback = "no-fallback";
    public const string ResultUnreported = "unreported";

    public const string PairLan = "lan";
    public const string PairPublicPort = "public-port";
    public const string PairStun = "stun";
    public const string PairRelay = "relay";

    private MediaPlaneViewerNegotiation()
    {
    }

    public MediaPlaneViewerNegotiation(
        Guid id,
        DateTimeOffset startedAt,
        bool answered,
        bool planeSrflx,
        bool planePublicHost,
        bool viewerSrflx,
        string viewerNetwork,
        string result,
        string? pair,
        bool? iceConnected)
    {
        Id = id;
        StartedAt = startedAt;
        Answered = answered;
        PlaneSrflx = planeSrflx;
        PlanePublicHost = planePublicHost;
        ViewerSrflx = viewerSrflx;
        ViewerNetwork = viewerNetwork;
        Result = result;
        Pair = pair;
        IceConnected = iceConnected;
    }

    public Guid Id { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    public bool Answered { get; private set; }

    public bool PlaneSrflx { get; private set; }

    public bool PlanePublicHost { get; private set; }

    public bool ViewerSrflx { get; private set; }

    public string ViewerNetwork { get; private set; } = NetworkUnknown;

    public string Result { get; private set; } = ResultUnreported;

    public string? Pair { get; private set; }

    public bool? IceConnected { get; private set; }
}
