using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.Devices;

internal sealed class DeviceSilenceGrain(
    DeviceSilenceWatch watch, IApplicationClock clock, ILogger<DeviceSilenceGrain> logger)
    : HomeSingletonGrain(clock, logger), IDeviceSilenceGrain
{
    public static readonly TimeSpan Period = TimeSpan.FromMinutes(1);

    protected override void Configure()
    {
        watch.Reset();
        Every("device silence", Period, watch.RunAsync);
    }
}
