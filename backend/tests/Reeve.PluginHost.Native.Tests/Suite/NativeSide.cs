using System.Text.Json;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Native.Tests.Suite;

internal sealed class NativeSide : Side
{
    private static readonly HashSet<string> Managed = [LifecycleTargets.Create, LifecycleTargets.Dispose, ScopeTargets.Open, ScopeTargets.Close];

    private readonly PoolHosts pool;
    private readonly NativePluginHost plugins;
    private readonly NativeInstanceRuntime instances;
    private readonly NativeScopeHost scopes;
    private readonly EnvelopeDispatcher dispatcher;
    private readonly string digest;
    private NativeUse? running;

    private NativeSide(NativeBuild build, string digest)
    {
        this.digest = digest;
        pool = new PoolHosts(Host, new NoBuilds());
        plugins = new NativePluginHost(build.Settings, build.Homes, build.Files, Host.Linked, TimeProvider.System);
        instances = new NativeInstanceRuntime(plugins, new PoolInstanceRuntime(pool.Instances));
        scopes = new NativeScopeHost(plugins, pool.Types);
        var handlers = new PoolHandlerRegistry();
        Manage(handlers);
        dispatcher = pool.Serve(handlers, Routed(handlers, instances.Find), Routed(handlers, scopes.Find));
    }

    protected override string EntryPath => NativeBuild.PluginName;

    protected override string? FilesDigest => digest;

    public static async Task<NativeSide> StartAsync(NativeBuild build, PluginTypeDescriptor? declared = null, string leftOut = NativeBuild.UsuallyLeftOut)
    {
        var side = new NativeSide(build, await build.OfferAsync(declared, leftOut));
        try
        {
            side.running = await build.AloneAsync(() => side.plugins.UseAsync(PluginTypeId, side.digest, null, CancellationToken.None));
            return side;
        }
        catch
        {
            await side.DisposeAsync();
            throw;
        }
    }

    public override Task<EnvelopeOutcome> SendAsync(string target, ReadOnlyMemory<byte> payload, IReadOnlyDictionary<string, string>? meta, CancellationToken cancellationToken) =>
        dispatcher.RunAsync(new PoolRequestContext(target, meta ?? new Dictionary<string, string>()), payload, null, cancellationToken);

    public override void Feed(FeedFrame frame) => running!.Session.Link.PostFeed(InstanceId, frame);

    public Task<Fault> EndOfInstanceAsync() => instances.EndOf(InstanceId)!;

    public async Task<string> EndAsync()
    {
        await plugins.DisposeAsync();
        return (await running!.Plugin.Ended).Text;
    }

    public override async ValueTask DisposeAsync()
    {
        await plugins.DisposeAsync();
        await pool.DisposeAsync();
    }

    private static RoutedHandlers Routed(PoolHandlerRegistry handlers, Func<PoolRequestContext, NativeUse?> find) =>
        new(new NativeHandlers(handlers, find), new PoolHandlerRegistry(), Managed);

    private void Manage(PoolHandlerRegistry handlers)
    {
        var json = PoolPluginJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;
        handlers.Handle(LifecycleTargets.Create, json.CreateInstanceRequest, json.CreateInstanceResponse, async (request, _, token) =>
            new CreateInstanceResponse(await instances.CreateAsync(request, token)));
        handlers.Handle(LifecycleTargets.Dispose, json.InstanceRef, empty, async (request, _, token) =>
        {
            await instances.DisposeAsync(request.InstanceId, token);
            return new PoolEmpty();
        });
        handlers.Handle(ScopeTargets.Open, json.OpenScopeRequest, empty, async (request, _, token) =>
        {
            await scopes.OpenAsync(JsonSerializer.SerializeToUtf8Bytes(request, json.OpenScopeRequest), describe: false, token);
            return new PoolEmpty();
        });
        handlers.Handle(ScopeTargets.Close, json.ScopeRef, empty, async (request, _, token) =>
        {
            await scopes.CloseAsync(request.BindingId, token);
            return new PoolEmpty();
        });
    }

    private sealed class NoBuilds : IPluginBuilds
    {
        public Task<IPluginBuild> EnsureAsync(string pluginTypeId, string? filesDigest, CancellationToken cancellationToken, string? home = null) =>
            throw new InvalidOperationException("The native side of the suite was asked to load a .NET plugin.");
    }
}
