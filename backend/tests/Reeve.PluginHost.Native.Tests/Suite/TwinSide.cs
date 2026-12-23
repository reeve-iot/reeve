using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Loading;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class TwinSide : Side
{
    private readonly PoolInstanceHost instances;
    private readonly PoolTypeHost types;
    private readonly EnvelopeDispatcher dispatcher;

    public TwinSide()
    {
        var linked = Host.Linked;
        var builds = new TwinBuilds();
        instances = new PoolInstanceHost(Host, Host, builds, new PoolOutputLocators(Host, linked.Instances), TimeProvider.System, Host) { Homes = Host.Homes };
        types = new PoolTypeHost(Host, Host, builds, instances, TimeProvider.System, Host) { InstanceCalls = linked.Instances, Homes = Host.Homes };
        var handlers = new PoolHandlerRegistry();
        PoolHandlerComposition.RegisterInstanceSide(handlers, instances, PoolEndpointSets.All);
        PoolHandlerComposition.RegisterTypeSide(handlers, instances, types, PoolEndpointSets.Types);
        handlers.Seal();
        dispatcher = new EnvelopeDispatcher(handlers, TimeProvider.System, Host.CreateLogger("Reeve"));
    }

    public static PluginTypeDescriptor Description { get; } = new PluginTypeDescriber().Describe(NativeBuild.TwinPath, PluginTypeId);

    protected override string EntryPath => NativeBuild.TwinPath;

    public override Task<EnvelopeOutcome> SendAsync(string target, ReadOnlyMemory<byte> payload, IReadOnlyDictionary<string, string>? meta, CancellationToken cancellationToken) =>
        dispatcher.RunAsync(new PoolRequestContext(target, meta ?? new Dictionary<string, string>()), payload, null, cancellationToken);

    public override void Feed(FeedFrame frame) =>
        instances.HostServicesOf(InstanceId)?.Facades.TryGetCreated<PoolStateFeeds>()?.Deliver(frame);

    public override async ValueTask DisposeAsync()
    {
        await types.DisposeAsync();
        await instances.DisposeAsync();
    }

    private sealed class TwinBuilds : IPluginBuilds, IPluginBuild
    {
        public Task<IPluginBuild> EnsureAsync(string pluginTypeId, string? filesDigest, CancellationToken cancellationToken, string? home = null) =>
            Task.FromResult<IPluginBuild>(this);

        public PluginTypeDescriptor Describe(string entryPath, string pluginTypeId) => Description;

        public IPluginCode Open(string entryPath, string name, ILogger logger)
        {
            var context = PoolFactoryScan.Open(entryPath, name);
            return new AssemblyCode(PoolFactoryScan.LoadAssembly(context, entryPath), context);
        }
    }
}
