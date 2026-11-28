using Microsoft.Extensions.Hosting;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Cluster.Units;

public static class SafeModeCapability
{
    public const string Name = "safe-mode";

    public static EligibilityFilter Anywhere => EligibilityFilter.Any;

    public static EligibilityFilter NotInSafeMode { get; } = EligibilityFilter.Any.Forbid(Name);
}

public sealed class SafeModeCapabilityAdvertiser(ISafeModeState safeMode, IClusterCapabilities capabilities) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) =>
        capabilities.SetAsync(safeMode.IsActive ? [AppliedSnapshotCapability.Name, SafeModeCapability.Name] : [AppliedSnapshotCapability.Name], cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
