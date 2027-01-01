using Reeve.Application.Utility;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility.Hours;

internal readonly record struct MeterScale(string NormalizedUnit, double PerNormalizedUnit, bool Supported, bool Measures)
{
    private const double WattHoursPerKilowattHour = 1000;

    public static MeterScale Of(MeasurementKind kind, string unit)
    {
        var known = MeterUnits.TryGet(unit, out var meterUnit) ? meterUnit : null;
        return kind switch
        {
            MeasurementKind.InstantaneousPower => Power(known?.Quantity == MeterQuantity.Power),
            MeasurementKind.CumulativeCounter or MeasurementKind.DeltaUsage =>
                known is { Quantity: not MeterQuantity.Power }
                    ? new(known.Normalized, known.PerNormalizedUnit, Supported: true, Measures: true)
                    : new(unit, 1, Supported: false, Measures: true),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
    }

    private static MeterScale Power(bool supported) =>
        new("kWh", WattHoursPerKilowattHour, supported, Measures: supported);

    public double Use(double raw) => raw / PerNormalizedUnit;

    public double Energy(double watts, TimeSpan span) => Supported ? watts * span.TotalHours / PerNormalizedUnit : 0;
}
