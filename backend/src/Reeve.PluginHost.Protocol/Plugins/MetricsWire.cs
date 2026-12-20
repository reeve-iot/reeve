using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class MetricsTargets
{
    public const string Report = "host.metrics.report";
}

public static class MetricsWireLimits
{
    public const string MeterNamePrefix = "Reeve.Plugins.";
    public const string ReservedTagKey = "pool_process";
    public const int MaxMeters = 256;
    public const int MaxInstruments = 1024;
    public const int MaxNameLength = 255;
    public const int MaxUnitLength = 63;
    public const int MaxDescriptionLength = 1024;
    public const int MaxTagsPerSet = 32;
    public const int MaxTagKeyLength = 128;
    public const int MaxTagValueLength = 256;
    public const int MaxBucketBoundaries = 64;
    public const int MaxSeriesPerInstrument = 2000;
    public const int MaxHistogramValues = 8192;
    public const int MaxReportBytes = 768 * 1024;
    public const long MaxExactInteger = 9007199254740992;
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(5);
}

[JsonConverter(typeof(StrictStringEnumConverter<MetricInstrumentKind>))]
public enum MetricInstrumentKind
{
    Counter,
    UpDownCounter,
    Histogram,
    Gauge,
    ObservableCounter,
    ObservableUpDownCounter,
    ObservableGauge,
}

public sealed record MetricTag(string Key, JsonElement Value);

public sealed record MetricMeter(int MeterId, string Name, string? Version, IReadOnlyList<MetricTag> Tags);

public sealed record MetricInstrument(
    int InstrumentId,
    int MeterId,
    string Name,
    MetricInstrumentKind Kind,
    bool Integral,
    string? Unit,
    string? Description,
    IReadOnlyList<MetricTag> Tags,
    IReadOnlyList<double>? BucketBoundaries);

public sealed record MetricPoint(int InstrumentId, IReadOnlyList<MetricTag> Tags, double Value);

public sealed record MetricSample(IReadOnlyList<MetricTag> Tags, double Value);

public sealed record MetricObservation(int InstrumentId, IReadOnlyList<MetricSample> Samples);

public sealed record MetricsReport(
    IReadOnlyList<MetricMeter> Meters,
    IReadOnlyList<MetricInstrument> Instruments,
    IReadOnlyList<MetricPoint> Points,
    IReadOnlyList<MetricObservation> Observations,
    IReadOnlyList<int> Completed,
    long Dropped,
    Guid Incarnation);
