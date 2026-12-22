using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Workloads.Gateway.Outage;

[Alias("reeve.backend.IAdapterOutageGrain")]
public interface IAdapterOutageGrain : IHomeSingletonGrain;

internal sealed class AdapterOutageGrain(
    ISessionOutagePass pass,
    IApplicationClock clock,
    ILogger<AdapterOutageGrain> logger) : HomeSingletonGrain(clock, logger), IAdapterOutageGrain
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    protected override void Configure()
    {
        pass.Reset();
        Every("offline-marking", Period, pass.RunAsync);
    }
}
