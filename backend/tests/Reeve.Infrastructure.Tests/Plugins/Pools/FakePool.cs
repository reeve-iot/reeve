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
    private const int FakeProcessId = 4242;

    private readonly FakePoolProcess process;
    private readonly PoolSession session;
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource shutdownRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool exitsWithSession;
    private Task<PoolSessionEnd>? run;

    private FakePool(FakePoolProcess process, PoolHelloAck ack, bool answersShutdown, Action? onShutdown)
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
            PoolTargets.Shutdown,
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            async (_, _, cancellationToken) =>
            {
                onShutdown?.Invoke();
                shutdownRequested.TrySetResult();
                if (!answersShutdown)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return new PoolEmpty();
            });
    }

    public PoolHelloAck Ack { get; }

    public Task<JsonElement> CallHostAsync(string target, JsonElement payload) => session.CallAsync(target, payload);

    public Task ShutdownRequested => shutdownRequested.Task;

    public static async Task<FakePool> ConnectAsync(FakePoolProcess process, Guid? replicaId = null, string poolId = PoolIds.Default, bool answersShutdown = true, Action? onShutdown = null)
    {
        var hello = new PoolHello(PoolBuild.Current, poolId, replicaId ?? process.Request.ReplicaId.Value, FakeProcessId);
        var ack = await PoolHandshake.SendHelloAsync(process.PoolInput, process.PoolOutput, hello, new FakeTimeProvider(), CancellationToken.None);
        var pool = new FakePool(process, ack, answersShutdown, onShutdown);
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
            await run;
        }

        await session.DisposeAsync();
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
