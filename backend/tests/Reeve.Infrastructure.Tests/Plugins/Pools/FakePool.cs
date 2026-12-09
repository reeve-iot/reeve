using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class FakePool
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private const int FakeProcessId = 4242;

    private readonly FakePoolProcess process;
    private readonly PoolSession session;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource shutdownRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool exitsWithSession;
    private readonly SemaphoreSlim parkReleases = new(0);
    private readonly object parkGate = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> parkWaiters = [];
    private int parked;
    private volatile TaskCompletionSource shutdownAnswer = Completed();
    private Task<PoolSessionEnd>? run;

    private FakePool(FakePoolProcess process, PoolHelloAck ack, bool answersShutdown, Action? onShutdown, Action<PoolSession>? register)
    {
        exitsWithSession = answersShutdown;
        this.process = process;
        Ack = ack;
        session = new PoolSession(process.PoolInput, process.PoolOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        session.Handle(
            PoolTargets.Ping,
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolPingResponse,
            (_, _, _) => Task.FromResult(new PoolPingResponse(FakeProcessId, PoolBuild.Current)));
        session.Handle(
            ParkTarget,
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            async (_, _, cancellationToken) =>
            {
                EnterPark();
                try
                {
                    await parkReleases.WaitAsync(cancellationToken);
                }
                finally
                {
                    LeavePark();
                }

                return new PoolEmpty();
            });
        session.Handle(
            PoolTargets.Shutdown,
            PoolProtocolJson.Default.PoolShutdown,
            PoolProtocolJson.Default.PoolEmpty,
            async (_, _, cancellationToken) =>
            {
                onShutdown?.Invoke();
                shutdownRequested.TrySetResult();
                await shutdownAnswer.Task.WaitAsync(cancellationToken);
                if (!answersShutdown)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return new PoolEmpty();
            });
        register?.Invoke(session);
    }

    public const string ParkTarget = "test.park";

    public PoolHelloAck Ack { get; }

    public int Parked
    {
        get
        {
            lock (parkGate)
            {
                return parked;
            }
        }
    }

    public void HoldShutdownAnswer() =>
        shutdownAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void AnswerShutdown() => shutdownAnswer.TrySetResult();

    public void ReleaseParked(int count = 1) => parkReleases.Release(count);

    public Task WaitForParkedAsync(int count)
    {
        lock (parkGate)
        {
            if (parked >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            parkWaiters.Add((count, signal));
            return signal.Task;
        }
    }

    public Task<JsonElement> CallHostAsync(string target, JsonElement payload) => session.CallAsync(target, payload);

    public Task<JsonElement> CallHostAsync(string target, JsonElement payload, IReadOnlyDictionary<string, string> meta) =>
        session.CallAsync(target, payload, meta: meta);

    public Task ShutdownRequested => shutdownRequested.Task;

    public static async Task<FakePool> ConnectAsync(FakePoolProcess process, Guid? replicaId = null, string poolId = PoolIds.Default, bool answersShutdown = true, Action? onShutdown = null, Action<PoolSession>? register = null)
    {
        var hello = new PoolHello(PoolBuild.Current, poolId, replicaId ?? process.Request.ReplicaId.Value, FakeProcessId);
        var ack = await PoolHandshake.SendHelloAsync(process.PoolInput, process.PoolOutput, hello, new FakeTimeProvider(), CancellationToken.None);
        var pool = new FakePool(process, ack, answersShutdown, onShutdown, register);
        if (ack.Accepted)
        {
            pool.run = pool.RunAsync();
        }

        return pool;
    }

    public async Task StopAsync()
    {
        await stop.CancelAsync();
        if (run is not null)
        {
            await run.WaitAsync(HangGuard);
        }

        await session.DisposeAsync();
    }

    private static TaskCompletionSource Completed()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }

    private void EnterPark()
    {
        lock (parkGate)
        {
            parked++;
            foreach (var waiter in parkWaiters.Where(waiter => parked >= waiter.Count).ToList())
            {
                parkWaiters.Remove(waiter);
                waiter.Signal.TrySetResult();
            }
        }
    }

    private void LeavePark()
    {
        lock (parkGate)
        {
            parked--;
        }
    }

    private async Task<PoolSessionEnd> RunAsync()
    {
        var end = await session.RunAsync(stop.Token);
        if (!exitsWithSession)
        {
            return end;
        }

        process.Exit(end == PoolSessionEnd.PeerClosed || shutdownRequested.Task.IsCompleted ? PoolHostExitCodes.Ok : PoolHostExitCodes.SessionLost);
        return end;
    }
}
