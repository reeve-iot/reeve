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

namespace Reeve.Infrastructure.IntegrationTests.Devices;

internal static class SourceSwitchRegistration
{
    public static IServiceCollection AddActiveSourceSwitches(
        this IServiceCollection services,
        InfrastructureTypedDeviceStateFeed? typedFeed = null,
        HelperGraphs? graphs = null,
        IHelperEvaluationRequests? helpers = null)
    {
        services.TryAddScoped(_ => TestSessionLoss.None());
        services.TryAddSingleton<IDeviceDefinitionAnnouncer, DeviceDefinitionAnnouncer>();
        return services.AddSingleton<IActiveSourceSwitches>(provider => new ActiveSourceSwitches(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILiveDeviceStates>(),
            typedFeed ?? new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            provider.GetRequiredService<IDeviceDefinitionAnnouncer>(),
            graphs ?? new HelperGraphTestState().Graphs,
            helpers ?? new NoOpHelperEvaluationRequests(),
            TestHelperMetrics.Create(),
            provider.GetRequiredService<ISystemClock>(),
            Options.Create(new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()),
            NullLogger<ActiveSourceSwitches>.Instance));
    }
}
