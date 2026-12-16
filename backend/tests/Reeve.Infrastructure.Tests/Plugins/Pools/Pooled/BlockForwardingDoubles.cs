using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class FixedHeldPool(string? held) : IPoolHostRule
{
    public bool SingleCopy(string poolId) => held == poolId;

    public bool Holds(string poolId) => held == poolId;

    public string? PoolOf(string pluginTypeId) => held;
}

internal sealed class RecordingPoolTypeForward : IPoolTypeForward
{
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

    private readonly List<(PoolTypeForwardDestination Destination, string Operation, JsonElement Body, TimeSpan Deadline, Guid? CallId, PoolTypeForwardRun? Run)> sent = [];

    public IReadOnlyList<(PoolTypeForwardDestination Destination, string Operation, JsonElement Body, TimeSpan Deadline, Guid? CallId, PoolTypeForwardRun? Run)> Sent
    {
        get
        {
            lock (waiting)
            {
                return [.. sent];
            }
        }
    }

    public Task WhenSentAsync(int count)
    {
        lock (waiting)
        {
            if (sent.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task;
        }
    }

    public Func<PoolTypeForwardDestination, string, JsonElement, Guid?, PoolTypeForwardRun?, CancellationToken, Task<JsonElement>> Answer { get; set; } =
        (_, _, _, _, _, _) => Task.FromException<JsonElement>(new InvalidOperationException("The forward double has no answer."));

    public CancellationToken LastToken { get; private set; }

    public Task<JsonElement> ForwardAsync(
        PoolTypeForwardDestination destination, string operation, JsonElement body, TimeSpan deadline, Guid? callId, PoolTypeForwardRun? run, CancellationToken cancellationToken)
    {
        lock (waiting)
        {
            sent.Add((destination, operation, body, deadline, callId, run));
            foreach (var entry in waiting.Where(entry => sent.Count >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }

        LastToken = cancellationToken;
        return Answer(destination, operation, body, callId, run, cancellationToken);
    }

    public void AnswersWith(BlockExecuteResponse response) =>
        Answer = (_, _, _, _, _, _) => Task.FromResult(JsonSerializer.SerializeToElement(response, PoolPluginJson.Default.BlockExecuteResponse));

    public void Fails(Exception exception) => Answer = (_, _, _, _, _, _) => Task.FromException<JsonElement>(exception);
}

internal static class BlockForwardingDoubles
{
    public static readonly ReplicaProcess Host = new("reeve-b", Guid.NewGuid());

    public static readonly Guid PoolReplica = Guid.NewGuid();

    public static PooledBlockForwarding Never() => Over(new FixedHeldPool(null), new FakeRemotePlugins(), new RecordingPoolTypeForward());

    public static PooledBlockForwarding Over(
        IPoolHostRule rule, FakeRemotePlugins remote, IPoolTypeForward forward, PoolCallbackSessions? callbacks = null) =>
        new(rule, () => remote, () => forward, () => callbacks ?? Sessions(Substitute.For<IReplicaRequestRelay>()));

    public static PoolCallbackSessions Sessions(IReplicaRequestRelay relay, TimeProvider? time = null)
    {
        relay.SendOverhead.Returns(TimeSpan.FromSeconds(4));
        relay.MaxPayloadBytes.Returns(1024 * 1024);
        return new PoolCallbackSessions(relay, new ReplicaEligibility(), time ?? TimeProvider.System, NullLogger<PoolCallbackSessions>.Instance);
    }

    public static FakeRemotePlugins HostedBy(string poolId)
    {
        var remote = new FakeRemotePlugins();
        remote.Hosts[poolId] = (Host, PoolReplica);
        return remote;
    }
}
