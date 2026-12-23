using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Link;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Link;

internal sealed class LinkPair : IAsyncDisposable
{
    private LinkPair(Stream pool, Stream plugin, ILinkReceiver poolReceiver, ILinkReceiver pluginReceiver, LinkLimits limits)
    {
        PoolStream = pool;
        PluginStream = plugin;
        Pool = new FrameLink(pool, poolReceiver, Time, PoolLogs.CreateLogger("pool"), limits);
        Plugin = new FrameLink(plugin, pluginReceiver, Time, PluginLogs.CreateLogger("plugin"));
    }

    public FakeTimeProvider Time { get; } = new();

    public RecordingLoggerFactory PoolLogs { get; } = new();

    public RecordingLoggerFactory PluginLogs { get; } = new();

    public Stream PoolStream { get; }

    public Stream PluginStream { get; }

    public FrameLink Pool { get; }

    public FrameLink Plugin { get; }

    public Task PoolRun { get; private set; } = Task.CompletedTask;

    public Task PluginRun { get; private set; } = Task.CompletedTask;

    public static async Task<LinkPair> StartAsync(ILinkReceiver pool, ILinkReceiver plugin, bool runPlugin = true, LinkLimits? limits = null)
    {
        var (first, second) = await ConnectAsync();
        var pair = new LinkPair(first, second, pool, plugin, limits ?? LinkLimits.OfPlugin);
        pair.PoolRun = pair.Pool.RunAsync(CancellationToken.None);
        if (runPlugin)
        {
            pair.PluginRun = pair.Plugin.RunAsync(CancellationToken.None);
        }

        return pair;
    }

    public async ValueTask DisposeAsync()
    {
        Pool.Dispose();
        Plugin.Dispose();
        await PoolRun;
        await PluginRun;
        await PluginStream.DisposeAsync();
    }

    private static async Task<(Stream First, Stream Second)> ConnectAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen();
        var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(path));
        var server = await listener.AcceptAsync();
        File.Delete(path);
        return (new NetworkStream(server, ownsSocket: true), new NetworkStream(client, ownsSocket: true));
    }
}

internal sealed class ScriptedReceiver : ILinkReceiver
{
    public Func<LinkCall, CancellationToken, Task<EnvelopeOutcome>> OnCall { get; init; } =
        (call, _) => Task.FromResult<EnvelopeOutcome>(new EnvelopeOutcome.Ok(call.Payload));

    public Action<PoolRequestContext, ReadOnlyMemory<byte>> OnPost { get; init; } = (_, _) => { };

    public Task<EnvelopeOutcome> CallAsync(LinkCall call, CancellationToken cancellationToken) => OnCall(call, cancellationToken);

    public void Post(PoolRequestContext context, ReadOnlyMemory<byte> payload) => OnPost(context, payload);

    public static ReadOnlyMemory<byte> Json(string text) => Encoding.UTF8.GetBytes(text);
}
