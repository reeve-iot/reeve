namespace Reeve.Application.Utility;

public enum MeterQuantity { Energy, Volume, Power }

public sealed record MeterUnit(MeterQuantity Quantity, string Normalized, double PerNormalizedUnit);

public static class MeterUnits
{
    private static readonly IReadOnlyDictionary<string, MeterUnit> Known = Build();

    public static bool TryGet(string unit, out MeterUnit meterUnit) => Known.TryGetValue(unit, out meterUnit!);

    private static Dictionary<string, MeterUnit> Build()
    {
        var table = new Dictionary<string, MeterUnit>(StringComparer.OrdinalIgnoreCase);
        void Add(MeterUnit unit, params string[] spellings)
        {
            foreach (var spelling in spellings) table[spelling] = unit;
        }

        Add(new(MeterQuantity.Energy, "kWh", 1000), "wh", "watt_hour");
        Add(new(MeterQuantity.Energy, "kWh", 1), "kwh", "kilowatt_hour");
        Add(new(MeterQuantity.Volume, "m3", 1000), "l", "liter", "litre");
        Add(new(MeterQuantity.Volume, "m3", 1), "m3", "cubic_meter");
        Add(new(MeterQuantity.Power, "W", 1), "w", "watt");
        return table;
    }
}
