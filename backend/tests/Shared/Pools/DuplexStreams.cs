using System.IO.Pipelines;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class DuplexStreams : IAsyncDisposable
{
    private readonly Pipe aToB = new();
    private readonly Pipe bToA = new();

    public Stream AInput { get; }
    public Stream AOutput { get; }
    public Stream BInput { get; }
    public Stream BOutput { get; }

    public DuplexStreams()
    {
        AInput = bToA.Reader.AsStream();
        AOutput = aToB.Writer.AsStream();
        BInput = aToB.Reader.AsStream();
        BOutput = bToA.Writer.AsStream();
    }

    public async ValueTask DisposeAsync()
    {
        await aToB.Writer.CompleteAsync();
        await bToA.Writer.CompleteAsync();
        await aToB.Reader.CompleteAsync();
        await bToA.Reader.CompleteAsync();
    }
}
