using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Analytics;

public static class ChartSeriesSemantics
{
    public static double? WattHoursPerUnit(string? unit) =>
        unit is not null && MeterUnits.TryGet(unit, out var known) && known.Quantity == MeterQuantity.Energy
            ? 1000 / known.PerNormalizedUnit
            : null;

    public static bool IsCounterUnit(string? unit) => WattHoursPerUnit(unit) is not null;

    public static CanonicalCapabilityDescriptor? NumberDescriptor(string key) =>
        CanonicalCapabilityRoles.TryGetDescriptor(key, out var descriptor) && descriptor.Kind == CapabilityKind.Number
            ? descriptor
            : null;

    public static DateTimeOffset? HeldUntil(
        string? unit, DateTimeOffset? lastReportUtc, DateTimeOffset windowEndUtc, bool heldNow, DateTimeOffset? lastStoredUtc)
    {
        if (IsCounterUnit(unit)) return null;
        if ((heldNow ? lastReportUtc : lastStoredUtc) is not { } until) return null;
        return until < windowEndUtc ? until : windowEndUtc;
    }

    public static ChartDataPoint? CarryIn(double value, DateTimeOffset? heldUntilUtc, DateTimeOffset windowStartUtc) =>
        heldUntilUtc is { } held && held >= windowStartUtc ? new ChartDataPoint(windowStartUtc, value) : null;
}
