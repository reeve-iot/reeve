using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class PoolHosts : IAsyncDisposable
{
    private readonly SuiteServices host;

    public PoolHosts(SuiteServices host, IPluginBuilds builds)
    {
        this.host = host;
        var calls = host.Linked.Instances;
        Instances = new PoolInstanceHost(host, host, builds, new PoolOutputLocators(host, calls), TimeProvider.System, host) { Homes = host.Homes };
        Types = new PoolTypeHost(host, host, builds, Instances, TimeProvider.System, host) { InstanceCalls = calls, Homes = host.Homes };
    }

    public PoolInstanceHost Instances { get; }

    public PoolTypeHost Types { get; }

    public EnvelopeDispatcher Serve(PoolHandlerRegistry handlers, IPoolHandlers instanceSide, IPoolHandlers typeSide)
    {
        PoolHandlerComposition.RegisterInstanceSide(instanceSide, Instances, PoolEndpointSets.All);
        PoolHandlerComposition.RegisterTypeSide(typeSide, Instances, Types, PoolEndpointSets.Types);
        handlers.Seal();
        return new EnvelopeDispatcher(handlers, TimeProvider.System, host.CreateLogger("Reeve"));
    }

    public async ValueTask DisposeAsync()
    {
        await Types.DisposeAsync();
        await Instances.DisposeAsync();
    }
}
