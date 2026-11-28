using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public static class SensorReadingPriority
{
    private static readonly Dictionary<string, int> LeafRanks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["soilMoisture"] = 10,
        ["carbonMonoxide"] = 15,
        ["co2"] = 20,
        ["pm25"] = 30,
        ["pm10"] = 40,
        ["pm1"] = 50,
        ["formaldehyde"] = 60,
        ["voc"] = 70,
        ["nitrogenDioxide"] = 72,
        ["ozone"] = 74,
        ["radon"] = 76,
        ["airQualityIndex"] = 80,
        ["uvIndex"] = 90,
        ["temperature"] = 100,
        ["currentTemperature"] = 100,
        ["humidity"] = 110,
        ["pressure"] = 120,
        ["illuminance"] = 130,
        ["flow"] = 135,
        ["noise"] = 140,
        ["power"] = 150,
        ["energy"] = 160,
        ["current"] = 170,
        ["voltage"] = 180,
    };

    private const int UnrankedRank = 500;

    private static readonly Dictionary<string, int> DiagnosticLeafRanks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["battery"] = 900,
        ["batteryLevel"] = 900,
        ["batteryLow"] = 910,
        ["linkQuality"] = 920,
    };

    public static int RankOf(string capabilityKey)
    {
        if (string.IsNullOrWhiteSpace(capabilityKey))
        {
            return UnrankedRank;
        }

        var leaf = capabilityKey[(capabilityKey.LastIndexOf('.') + 1)..];

        if (LeafRanks.TryGetValue(leaf, out var rank))
        {
            return rank;
        }

        return DiagnosticLeafRanks.TryGetValue(leaf, out var diagnostic) ? diagnostic : UnrankedRank;
    }

    public static IReadOnlyList<CapabilityAvailability> Order(IEnumerable<CapabilityAvailability> capabilities) =>
        capabilities.OrderBy(capability => RankOf(capability.Key)).ToArray();
}
