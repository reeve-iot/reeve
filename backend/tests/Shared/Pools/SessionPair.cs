using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class SessionPair : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly DuplexStreams streams = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly CancellationTokenSource stopA = new();
    private Task<PoolSessionEnd>? runA;
    private Task<PoolSessionEnd>? runB;

    public SessionPair(PoolSessionOptions? options = null, FakeTimeProvider? timeA = null)
    {
        options ??= new PoolSessionOptions();
        GateA = new GatedStream(streams.AOutput);
        TimeA = timeA ?? new FakeTimeProvider();
        TimeB = new FakeTimeProvider();
        A = new PoolSession(streams.AInput, GateA, options, TimeA, NullLogger.Instance);
        B = new PoolSession(streams.BInput, streams.BOutput, options, TimeB, NullLogger.Instance);
    }

    public GatedStream GateA { get; }
    public FakeTimeProvider TimeA { get; }
    public FakeTimeProvider TimeB { get; }
    public PoolSession A { get; }
    public PoolSession B { get; }

    public Task StartAsync()
    {
        runA = A.RunAsync(CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, stopA.Token).Token);
        runB = B.RunAsync(shutdown.Token);
        return Task.CompletedTask;
    }

    public async Task StopAAsync()
    {
        await stopA.CancelAsync();
        await runA!.WaitAsync(HangGuard);
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        if (runA is not null)
        {
            await runA.WaitAsync(HangGuard);
        }

        if (runB is not null)
        {
            await runB.WaitAsync(HangGuard);
        }

        await A.DisposeAsync();
        await B.DisposeAsync();
        await streams.DisposeAsync();
        shutdown.Dispose();
    }
}
