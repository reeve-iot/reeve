using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

internal static class ObservationStamps
{
    public static readonly Guid Lineage = Guid.Parse("0b5e7a11-0000-4000-8000-000000000001");

    public static ObservationStamp Fixed { get; } = new(Lineage, 1, 0);

    public static ObservationStamp At(long sequence) => new(Lineage, 1, sequence);

    public static ObservationStamp InEpoch(long epoch, long sequence) => new(Lineage, epoch, sequence);
}
