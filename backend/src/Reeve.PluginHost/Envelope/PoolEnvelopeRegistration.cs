using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

internal static class PoolEnvelopeRegistration
{
    public static ISiloBuilder AddPoolEnvelope(this ISiloBuilder silo, Func<IServiceProvider, PoolEnvelopeRuntime> runtime)
    {
        silo.Configure<SiloMessagingOptions>(options => options.ResponseTimeout = EnvelopeTimeouts.ResponseCeiling);
        silo.Services.TryAddSingleton(TimeProvider.System);
        silo.Services.AddSingleton(runtime);
        return silo;
    }
}
