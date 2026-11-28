using Reeve.Domain.Entities;

namespace Reeve.Application.Cameras.MediaPlane;

public static class ViewerNegotiationLabels
{
    public static string Network(ViewerNetwork network) => network switch
    {
        ViewerNetwork.Home => MediaPlaneViewerNegotiation.NetworkHome,
        ViewerNetwork.Outside => MediaPlaneViewerNegotiation.NetworkOutside,
        _ => MediaPlaneViewerNegotiation.NetworkUnknown,
    };

    public static string Result(ViewerNegotiationResult result) => result switch
    {
        ViewerNegotiationResult.Connected => MediaPlaneViewerNegotiation.ResultConnected,
        ViewerNegotiationResult.FellBack => MediaPlaneViewerNegotiation.ResultFellBack,
        ViewerNegotiationResult.NoFallback => MediaPlaneViewerNegotiation.ResultNoFallback,
        _ => MediaPlaneViewerNegotiation.ResultUnreported,
    };

    public static string? Pair(ViewerIcePair? pair) => pair switch
    {
        ViewerIcePair.Lan => MediaPlaneViewerNegotiation.PairLan,
        ViewerIcePair.PublicPort => MediaPlaneViewerNegotiation.PairPublicPort,
        ViewerIcePair.Stun => MediaPlaneViewerNegotiation.PairStun,
        ViewerIcePair.Relay => MediaPlaneViewerNegotiation.PairRelay,
        _ => null,
    };
}
