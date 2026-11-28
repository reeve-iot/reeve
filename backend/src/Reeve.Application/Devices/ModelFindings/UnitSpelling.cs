using Reeve.Application.Utility;

namespace Reeve.Application.Devices.ModelFindings;

public static class UnitSpelling
{
    public static bool Differs(string saved, string declared) =>
        MeterUnits.TryGet(saved, out var expected) && MeterUnits.TryGet(declared, out var actual)
            ? expected != actual
            : !string.Equals(saved, declared, StringComparison.Ordinal);
}
