using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Units;

public static class SafeModeCapability
{
    public const string Name = "safe-mode";

    public static EligibilityFilter Anywhere => EligibilityFilter.Any;

    public static EligibilityFilter NotInSafeMode { get; } = EligibilityFilter.Any.Forbid(Name);
}
