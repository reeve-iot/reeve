using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class SilentPool
{
    private readonly FakePoolProcess process;

    private SilentPool(FakePoolProcess process) => this.process = process;

    public static async Task<SilentPool> ConnectAsync(FakePoolProcess process)
    {
        var hello = new PoolHello(PoolBuild.Current, PoolIds.Default, process.Request.ReplicaId.Value, 4242);
        var ack = await PoolHandshake.SendHelloAsync(process.PoolInput, process.PoolOutput, hello, new FakeTimeProvider(), CancellationToken.None);
        return ack.Accepted ? new SilentPool(process) : throw new InvalidOperationException("The supervisor refused the hello.");
    }

    public async Task<PoolFrame> ReadFrameAsync() =>
        await PoolFrameCodec.ReadAsync(process.PoolInput, CancellationToken.None) ?? throw new InvalidOperationException("The supervisor closed the stream.");

    public void Leave() => process.ClosePoolSide();
}
