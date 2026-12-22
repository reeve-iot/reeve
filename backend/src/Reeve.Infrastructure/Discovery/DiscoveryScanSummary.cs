using System.Globalization;

namespace Reeve.Infrastructure.Discovery;

public sealed record DiscoveryScanSummary(int DevicesSeen)
{
    public static DiscoveryScanSummary Parse(string? detail) =>
        new(int.Parse(detail?.Split(' ')[0] ?? string.Empty, CultureInfo.InvariantCulture));

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{DevicesSeen} {(DevicesSeen == 1 ? "device" : "devices")} seen");
}
