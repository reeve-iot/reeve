using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

internal abstract record HistoryRow
{
    private HistoryRow()
    {
    }

    public sealed record Reading(TelemetrySeriesKey Series, TelemetrySample Sample) : HistoryRow;

    public sealed record Change(DeviceStateEvent Event) : HistoryRow;
}
