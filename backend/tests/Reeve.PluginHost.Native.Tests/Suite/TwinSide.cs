using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginPackaging.Loading;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class TwinSide : Side
{
    private readonly PoolHosts pool;
    private readonly EnvelopeDispatcher dispatcher;

    public TwinSide()
    {
        pool = new PoolHosts(Host, new TwinBuilds());
        var handlers = new PoolHandlerRegistry();
        dispatcher = pool.Serve(handlers, handlers, handlers);
    }

    public static PluginTypeDescriptor Description { get; } = new PluginTypeDescriber().Describe(NativeBuild.TwinPath, PluginTypeId);

    protected override string EntryPath => NativeBuild.TwinPath;

    public override Task<EnvelopeOutcome> SendAsync(string target, ReadOnlyMemory<byte> payload, IReadOnlyDictionary<string, string>? meta, CancellationToken cancellationToken) =>
        dispatcher.RunAsync(new PoolRequestContext(target, meta ?? new Dictionary<string, string>()), payload, null, cancellationToken);

    public override void Feed(FeedFrame frame) =>
        pool.Instances.HostServicesOf(InstanceId)?.Facades.TryGetCreated<PoolStateFeeds>()?.Deliver(frame);

    public override ValueTask DisposeAsync() => pool.DisposeAsync();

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
