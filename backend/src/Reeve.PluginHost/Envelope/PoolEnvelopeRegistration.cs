using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost.Envelope;

internal static class PoolEnvelopeRegistration
{
    private static readonly TimeSpan ClientDropTimeout = TimeSpan.FromSeconds(5);

    public static ISiloBuilder AddPoolEnvelope(this ISiloBuilder silo, Func<IServiceProvider, PoolEnvelopeRuntime> runtime)
    {
        silo.Configure<SiloMessagingOptions>(options =>
        {
            options.ClientDropTimeout = ClientDropTimeout;
            options.WaitForCancellationAcknowledgement = true;
            options.MaxMessageBodySize = PoolPayloadLimits.MaxEnvelopeMessageBytes;
        });
#pragma warning disable ORLEANSEXP003
        silo.AddDistributedGrainDirectory();
#pragma warning restore ORLEANSEXP003
        silo.Services.AddPlacementDirector<SiloKeyPlacement, SiloKeyPlacementDirector>();
        silo.Services.TryAddSingleton(TimeProvider.System);
        silo.Services.AddSingleton(runtime);
        silo.Services.AddSingleton<LocalMigrants>();
        silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>, SiloMigration>();
        return silo;
    }
}
