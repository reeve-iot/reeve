using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Helpers;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

internal static class SourceSwitchRegistration
{
    public static IServiceCollection AddActiveSourceSwitches(
        this IServiceCollection services,
        InfrastructureTypedDeviceStateFeed? typedFeed = null,
        HelperGraphs? graphs = null,
        IHelperEvaluationRequests? helpers = null)
    {
        services.TryAddSingleton(provider => new DeviceIngestViewCache(
            provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<ISystemClock>(), new FakeDeviceView()));
        return services.AddSingleton<IActiveSourceSwitches>(provider => new ActiveSourceSwitches(
            provider.GetRequiredService<DeviceIngestViewCache>(),
            provider.GetRequiredService<ILiveDeviceStates>(),
            typedFeed ?? new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            graphs ?? new HelperGraphTestState().Graphs,
            helpers ?? new NoOpHelperEvaluationRequests(),
            TestHelperMetrics.Create(),
            provider.GetRequiredService<ISystemClock>(),
            Options.Create(new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()),
            NullLogger<ActiveSourceSwitches>.Instance));
    }
}
