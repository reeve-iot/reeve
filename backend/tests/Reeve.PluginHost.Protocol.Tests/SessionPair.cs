using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class SessionPair : IAsyncDisposable
{
    private readonly DuplexStreams streams = new();
    private readonly CancellationTokenSource shutdown = new();
    private Task<PoolSessionEnd>? runA;
    private Task<PoolSessionEnd>? runB;

    public SessionPair(PoolSessionOptions? options = null)
    {
        options ??= new PoolSessionOptions();
        TimeA = new FakeTimeProvider();
        TimeB = new FakeTimeProvider();
        A = new PoolSession(streams.AInput, streams.AOutput, options, TimeA, NullLogger.Instance);
        B = new PoolSession(streams.BInput, streams.BOutput, options, TimeB, NullLogger.Instance);
    }

    public FakeTimeProvider TimeA { get; }
    public FakeTimeProvider TimeB { get; }
    public PoolSession A { get; }
    public PoolSession B { get; }

    public Task StartAsync()
    {
        runA = A.RunAsync(shutdown.Token);
        runB = B.RunAsync(shutdown.Token);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        if (runA is not null)
        {
            await runA;
        }

        if (runB is not null)
        {
            await runB;
        }

        await A.DisposeAsync();
        await B.DisposeAsync();
        await streams.DisposeAsync();
        shutdown.Dispose();
    }
}
