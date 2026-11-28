using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.ClusterHost.Automations;

public sealed class TriggerHostPlacementFactory : ReeveApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        UnitKinds.NeverRebalance(builder);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<ITriggerPluginFactory>(new RecordingTriggerFactory());
            LongBackstopTriggerHost.Install(services);
        });
    }

    internal static RecordingTriggerFactory TriggersOf(IServiceProvider host) =>
        host.GetServices<ITriggerPluginFactory>().OfType<RecordingTriggerFactory>().Single();
}

[CollectionDefinition("TriggerHostPlacement")]
public sealed class TriggerHostPlacementCollection : ICollectionFixture<TriggerHostPlacementFactory>;
