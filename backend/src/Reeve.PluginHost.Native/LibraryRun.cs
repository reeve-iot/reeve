using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Types;
using Reeve.PluginPackaging;

namespace Reeve.PluginHost.Native;

internal static partial class LibraryRun
{
    private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(2);

    private static ILogger logger = NullLogger.Instance;
    private static int running;
    private static int repeatedReplyLogged;

    public static ILogger Logger => logger;

    public static void Start(PluginTable table)
    {
        if (Interlocked.Exchange(ref running, 1) != 0)
        {
            throw LibraryException.State("The plugin already runs.");
        }

        RunAsync(table, Path.GetDirectoryName(Environment.ProcessPath)!).GetAwaiter().GetResult();
    }

    public static void ReplyRepeated()
    {
        if (Interlocked.Exchange(ref repeatedReplyLogged, 1) == 0)
        {
            LogReplyRepeated(logger);
        }
    }

    private static async Task RunAsync(PluginTable table, string directory)
    {
        var path = Environment.GetEnvironmentVariable(LinkTargets.SocketVariable)
            ?? throw new InvalidOperationException($"{LinkTargets.SocketVariable} is not set. A plugin is started by Reeve, not by hand.");
        using var logs = new LinkedLoggerFactory();
        logger = logs.CreateLogger(LinkTargets.LibraryCategory);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path)).ConfigureAwait(false);
        await using var stream = new NetworkStream(socket);
        var receiver = new LibraryReceiver();
        using var link = new FrameLink(stream, receiver, TimeProvider.System, logger);
        var ended = link.RunAsync(CancellationToken.None);
        NativeType type;
        try
        {
            type = NativeType.Open(table, NativePluginFile.ReadFrom(directory), OperationGroups.All, link);
        }
        catch (Exception refusal) when (refusal is InvalidOperationException or PluginManifestException or IOException)
        {
            await HelloAsync(link, table.PluginTypeId, refusal.Message).ConfigureAwait(false);
            link.Close();
            await ended.ConfigureAwait(false);
            throw;
        }

        await ServeAsync(link, receiver, type, logs, ended).ConfigureAwait(false);
    }

    private static async Task ServeAsync(FrameLink link, LibraryReceiver receiver, NativeType type, LinkedLoggerFactory logs, Task ended)
    {
        var clock = TimeProvider.System;
        var replicas = new LinkedReplicas(link, clock);
        var homes = new LinkedBindingHomes(link);
        var instanceCalls = new LinkedInstanceCalls(link);
        using var refreshing = new CancellationTokenSource();
        Task refresh;
        await using (var instances = new PoolInstanceHost(link, replicas, type, new PoolOutputLocators(new LinkedOutputs(link), instanceCalls), clock, logs) { Homes = homes })
        await using (var types = new PoolTypeHost(link, replicas, type, instances, clock, logs) { InstanceCalls = instanceCalls, Homes = homes })
        {
            var handlers = new PoolHandlerRegistry();
            PoolHandlerComposition.RegisterInstanceSide(handlers, instances, PoolEndpointSets.All);
            PoolHandlerComposition.RegisterTypeSide(handlers, instances, types, PoolEndpointSets.Types);
            handlers.Seal();
            var welcome = await HelloAsync(link, type.PluginTypeId, null).ConfigureAwait(false);
            logs.Use(link, welcome.LogLevel);
            replicas.Take(welcome.Replicas);
            receiver.Open(new EnvelopeDispatcher(handlers, clock, logger), instances);
            refresh = replicas.RefreshAsync(refreshing.Token);
            await Task.WhenAny(ended, receiver.Stopped).ConfigureAwait(false);
            var teardown = new TeardownClock(StopPatience, clock);
            link.GiveUpServed();
            await Task.WhenAll(types.CloseAllAsync(teardown), instances.StopAllAsync(teardown.Fork())).ConfigureAwait(false);
        }

        await refreshing.CancelAsync().ConfigureAwait(false);
        await refresh.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        link.Close();
        await ended.ConfigureAwait(false);
    }

    private static Task<LinkWelcome> HelloAsync(FrameLink link, string pluginTypeId, string? refusal) =>
        link.CallAsync(
            LinkTargets.Hello,
            new LinkHello(PoolBuild.Current, pluginTypeId, refusal),
            LinkJson.Default.LinkHello,
            LinkJson.Default.LinkWelcome,
            new PoolCallOptions(PoolDeadlines.Call),
            CancellationToken.None);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin answered a call a second time or with a reply it never got. Such answers are ignored; this is said once.")]
    private static partial void LogReplyRepeated(ILogger logger);
}
