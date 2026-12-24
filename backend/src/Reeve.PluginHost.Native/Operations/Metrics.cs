using System.Text.Json;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Measured = Reeve.PluginNative.MetricInstrument;
using MetricInstrument = Reeve.PluginHost.Protocol.Plugins.MetricInstrument;
using MetricInstrumentKind = Reeve.PluginHost.Protocol.Plugins.MetricInstrumentKind;
using MetricMeter = Reeve.PluginHost.Protocol.Plugins.MetricMeter;
using MetricPoint = Reeve.PluginHost.Protocol.Plugins.MetricPoint;

namespace Reeve.PluginHost.Native;

internal sealed class MetricOperations : OperationGroup
{
    public override void Register(OperationRegistry operations) =>
        operations.Handle(NativeOperations.MetricsReport, (host, request, token) => ReportAsync(host.Pool, request, token));

    private static async Task ReportAsync(IPoolCaller pool, MetricsReportRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await pool.CallAsync(
                LinkTargets.Measurements,
                ReportOf(request),
                PoolPluginJson.Default.MetricsReport,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(PoolDeadlines.Call),
                cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException refused)
        {
            throw HostCalls.ToPluginException(refused, LinkTargets.Measurements);
        }
    }

    private static MetricsReport ReportOf(MetricsReportRequest request)
    {
        var meters = request.Meters.Select((meter, id) => new MetricMeter(id, meter.Name, meter.Version, Tags(meter.Tags))).ToList();
        var measured = request.Meters.SelectMany((meter, meterId) => meter.Instruments.Select(instrument => (MeterId: meterId, Instrument: instrument))).ToList();
        var instruments = measured.Select((entry, id) => InstrumentOf(id, entry.MeterId, entry.Instrument)).ToList();
        var points = new List<MetricPoint>();
        var observations = new List<MetricObservation>();
        foreach (var (id, (_, instrument)) in measured.Index())
        {
            if (IsObserved(instruments[id].Kind))
            {
                observations.Add(new MetricObservation(id, [.. instrument.Points.Select(point => new MetricSample(Tags(point.Tags), point.Value))]));
            }
            else
            {
                points.AddRange(instrument.Points.Select(point => new MetricPoint(id, Tags(point.Tags), point.Value)));
            }
        }

        return new MetricsReport(meters, instruments, points, observations, [], 0, Guid.Empty);
    }

    private static MetricInstrument InstrumentOf(int id, int meterId, Measured instrument) =>
        new(
            id,
            meterId,
            instrument.Name,
            Enum.Parse<MetricInstrumentKind>(instrument.Kind.ToString()),
            instrument.Integral,
            instrument.Unit,
            instrument.Description,
            Tags(instrument.Tags),
            instrument.BucketBoundaries);

    private static bool IsObserved(MetricInstrumentKind kind) =>
        kind is MetricInstrumentKind.ObservableCounter or MetricInstrumentKind.ObservableUpDownCounter or MetricInstrumentKind.ObservableGauge;

    private static IReadOnlyList<MetricTag> Tags(IReadOnlyDictionary<string, JsonElement>? tags) =>
        tags is null ? [] : [.. tags.Select(tag => new MetricTag(tag.Key, tag.Value))];
}
