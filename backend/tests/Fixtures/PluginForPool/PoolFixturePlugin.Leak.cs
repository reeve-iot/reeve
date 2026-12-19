using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace PluginForPool;

public sealed partial class PoolFixturePlugin
{
    private IPluginConnectionLease? _heldLease;

    private async Task HoldLeaseAsync()
    {
        if (Setting("hold-lease", "") is not { Length: > 0 } resource)
        {
            return;
        }

        _heldLease = await _host.TryGet<IPluginConnectionOwnership>()!.TryAcquireAsync(resource, CancellationToken.None);
        Probe(_heldLease is null ? "lease-refused" : "lease-held");
        _heldLease?.Lost.Register(() => Probe("lease-lost"));
    }

    private async Task ReleaseOwnedAsync()
    {
        var releases = Setting("release", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (releases.Contains("lease") && _heldLease is { } lease)
        {
            _heldLease = null;
            await lease.DisposeAsync();
            Probe("lease-released");
        }
    }

    private void StartLeakedCalls()
    {
        if (Setting("leak", "") is not { Length: > 0 } gate)
        {
            return;
        }

        var ownership = _host.TryGet<IPluginConnectionOwnership>()!;
        var feed = _host.TryGet<IDeviceReadAccess>()!.StateFeed;
        var cache = _host.TryGet<IPluginDistributedCache>()!;
        _ = Task.Run(async () =>
        {
            WaitForFile(gate);
            await LeakedCallAsync("acquire", async () => await ownership.TryAcquireAsync("leaked-resource", CancellationToken.None));
            await LeakedCallAsync("subscribe", () =>
            {
                feed.Subscribe((_, _) => Task.CompletedTask);
                return Task.CompletedTask;
            });
            await LeakedCallAsync("cache", async () => await cache.GetAsync("leaked-key", CancellationToken.None));
            Probe("leak-done");
        }, CancellationToken.None);
    }

    private async Task LeakedCallAsync(string name, Func<Task> call)
    {
        try
        {
            await call();
            Probe($"leak:{name}:served");
        }
        catch (Exception exception)
        {
            Probe($"leak:{name}:{exception.GetType().Name}");
        }
    }
}
