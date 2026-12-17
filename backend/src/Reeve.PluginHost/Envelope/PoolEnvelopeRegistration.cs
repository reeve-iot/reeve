using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;
using Orleans.Hosting;

namespace Reeve.PluginHost.Envelope;

internal static class PoolEnvelopeRegistration
{
    public static ISiloBuilder AddPoolEnvelope(this ISiloBuilder silo, Func<IServiceProvider, PoolEnvelopeRuntime> runtime)
    {
        silo.Services.TryAddSingleton(TimeProvider.System);
        silo.Services.AddSingleton(runtime);
        return silo;
    }
}
