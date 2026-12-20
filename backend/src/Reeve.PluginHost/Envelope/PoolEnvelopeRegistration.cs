using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Reeve.PluginHost.Protocol;

namespace Reeve.PluginHost.Envelope;

internal static class PoolEnvelopeRegistration
{
    public static ISiloBuilder AddPoolEnvelope(this ISiloBuilder silo, Func<IServiceProvider, PoolEnvelopeRuntime> runtime)
    {
        silo.Configure<SiloMessagingOptions>(options =>
        {
            options.WaitForCancellationAcknowledgement = true;
            options.MaxMessageBodySize = PoolPayloadLimits.MaxEnvelopeMessageBytes;
        });
        silo.Services.AddPlacementDirector<SiloKeyPlacement, SiloKeyPlacementDirector>();
        silo.Services.TryAddSingleton(TimeProvider.System);
        silo.Services.AddSingleton(runtime);
        return silo;
    }
}
