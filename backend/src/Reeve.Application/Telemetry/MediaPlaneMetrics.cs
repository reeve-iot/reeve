using System.Diagnostics.Metrics;

namespace Reeve.Application.Telemetry;

public sealed class MediaPlaneMetrics : IDisposable
{
    public const string MeterName = "Reeve.MediaPlane";

    public const string ViewerNegotiationsCounterName = "reeve_media_plane_viewer_negotiations_total";

    private readonly Meter meter;
    private readonly Counter<long> viewerNegotiations;

    public MediaPlaneMetrics(IMeterFactory meterFactory)
    {
        meter = meterFactory.Create(MeterName);
        viewerNegotiations = meter.CreateCounter<long>(
            ViewerNegotiationsCounterName,
            description: "Finished viewer negotiations through the media plane, counted by the serving replica. "
                + "Labels: result, pair, viewer_network, plane_srflx.");
    }

    public void RecordViewerNegotiation(string result, string pair, string viewerNetwork, bool planeSrflx) =>
        viewerNegotiations.Add(
            1,
            new KeyValuePair<string, object?>("result", result),
            new KeyValuePair<string, object?>("pair", pair),
            new KeyValuePair<string, object?>("viewer_network", viewerNetwork),
            new KeyValuePair<string, object?>("plane_srflx", planeSrflx));

    public void Dispose() => meter.Dispose();
}
