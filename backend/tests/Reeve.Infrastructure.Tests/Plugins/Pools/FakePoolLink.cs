using Reeve.PluginHost.Protocol.Tests;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class FakePoolLink : IAsyncDisposable
{
    private readonly DuplexStreams streams = new();

    public Stream FromPool => streams.AInput;

    public Stream ToPool => streams.AOutput;

    public Stream PoolInput => streams.BInput;

    public Stream PoolOutput => streams.BOutput;

    public void ClosePoolSide() => streams.BOutput.Dispose();

    public async ValueTask DisposeAsync()
    {
        await streams.AOutput.DisposeAsync();
        await streams.AInput.DisposeAsync();
    }
}
