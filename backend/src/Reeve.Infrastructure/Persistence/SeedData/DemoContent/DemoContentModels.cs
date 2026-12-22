using Orleans;

namespace Reeve.Infrastructure.Persistence.SeedData.DemoContent;

[GenerateSerializer, Immutable, Alias("reeve.demoContent.DemoContentTarget")]
public sealed record DemoContentTarget(
    [property: Id(0)] Guid HomeId,
    [property: Id(1)] Guid OwnerUserId,
    [property: Id(2)] Guid WorkflowOwnerUserId,
    [property: Id(3)] bool ManageFavorites);

public enum DemoSeedOutcome
{
    Seeded,

    SimulatorUnavailable,

    PluginNotRunning,

    NoDevicesSynced,

    PluginInstallFailed,

    PreflightFailed,

    WorkloadNotHealthy,
}

public sealed record DemoSeedResult(DemoSeedOutcome Outcome, int DeviceCount, string? Detail = null)
{
    public static DemoSeedResult Seeded(int deviceCount) => new(DemoSeedOutcome.Seeded, deviceCount);
    public static DemoSeedResult SimulatorUnavailable(string detail) => new(DemoSeedOutcome.SimulatorUnavailable, 0, detail);
    public static DemoSeedResult PluginNotRunning(string? detail = null) => new(DemoSeedOutcome.PluginNotRunning, 0, detail);
    public static DemoSeedResult NoDevicesSynced() => new(DemoSeedOutcome.NoDevicesSynced, 0);
    public static DemoSeedResult PluginInstallFailed(string detail) => new(DemoSeedOutcome.PluginInstallFailed, 0, detail);
    public static DemoSeedResult PreflightFailed(string detail) => new(DemoSeedOutcome.PreflightFailed, 0, detail);
    public static DemoSeedResult WorkloadNotHealthy(string detail) => new(DemoSeedOutcome.WorkloadNotHealthy, 0, detail);

    public string Describe() => Detail ?? Outcome switch
    {
        DemoSeedOutcome.Seeded => $"Demo content is ready ({DeviceCount} devices).",
        DemoSeedOutcome.PluginNotRunning => "The virtual-devices plugin instance is not running, so its devices could not be synced.",
        DemoSeedOutcome.NoDevicesSynced => "The simulator answered, but no virtual devices arrived within the wait.",
        _ => $"Demo content could not be set up ({Outcome}).",
    };
}

internal static class DemoContentIds
{
    public static readonly Guid HomeOverviewDashboard = Guid.Parse("da5b0001-0000-4000-a000-000000000001");
    public static readonly Guid ClimateEnergyDashboard = Guid.Parse("da5b0002-0000-4000-a000-000000000002");
    public static readonly Guid SecurityDashboard = Guid.Parse("da5b0003-0000-4000-a000-000000000003");

    public static Guid Scene(string name) => Derived("scene", name);

    public static Guid Automation(string name) => Derived("automation", name);

    private static Guid Derived(string kind, string name)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"reeve-demo/{kind}/{name.ToLowerInvariant()}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
