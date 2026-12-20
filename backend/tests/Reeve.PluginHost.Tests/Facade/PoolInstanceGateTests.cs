using AwesomeAssertions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolInstanceGateTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_second_instance_starts_calls_while_the_first_has_many_of_every_kind()
    {
        await using var pair = new LoopbackPair();
        var peer = new ParkingPeer(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var first = Instance.Create(caller);
        var second = Instance.Create(caller);

        var parked = first.ParkEveryKind(perKind: 20);
        try
        {
            await peer.EnteredAsync(first.Id, PoolCallLimits.MaxOutstandingPerOwner).WaitAsync(Guard);
            parked.Add(second.Calls.CallAsync(BaselineTargets.Protect, new InstanceRef(second.Id), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None));
            await peer.EnteredAsync(second.Id, 1).WaitAsync(Guard);

            peer.Entered(first.Id).Should().Be(PoolCallLimits.MaxOutstandingPerOwner);
        }
        finally
        {
            peer.Releasing();
        }

        await Task.WhenAll(parked).WaitAsync(Guard);
    }

    private sealed class Instance
    {
        private Instance(Guid id, HostCalls calls)
        {
            Id = id;
            Calls = calls;
        }

        public Guid Id { get; }

        public HostCalls Calls { get; }

        public static Instance Create(IPoolCaller caller)
        {
            var id = Guid.NewGuid();
            return new Instance(id, new HostCalls(TestIdentity.Of(id, Guid.NewGuid()), caller));
        }

        public List<Task> ParkEveryKind(int perKind)
        {
            var parked = new List<Task>();
            for (var number = 0; number < perKind; number++)
            {
                parked.Add(Calls.CallAsync(BaselineTargets.Protect, new InstanceRef(Id), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None));
                parked.Add(Calls.CallAsync(StorageTargets.ReadOpen, new InstanceRef(Id), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None));
            }

            return parked;
        }
    }

    private sealed class ParkingPeer
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, int> entered = [];
        private readonly List<(Guid Instance, int Count, TaskCompletionSource Signal)> waiting = [];
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ParkingPeer(IPoolHandlers handlers)
        {
            handlers.Handle(BaselineTargets.Protect, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, async (request, _, _) =>
            {
                await Park(request.InstanceId);
                return new PoolEmpty();
            });
            handlers.Handle(StorageTargets.ReadOpen, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, async (request, _, _) =>
            {
                await Park(request.InstanceId);
                return new PoolEmpty();
            });
        }

        public int Entered(Guid instance)
        {
            lock (gate)
            {
                return entered.GetValueOrDefault(instance);
            }
        }

        public Task EnteredAsync(Guid instance, int count)
        {
            lock (gate)
            {
                if (entered.GetValueOrDefault(instance) >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((instance, count, signal));
                return signal.Task;
            }
        }

        public void Releasing() => release.TrySetResult();

        private Task Park(Guid instance)
        {
            lock (gate)
            {
                var count = entered[instance] = entered.GetValueOrDefault(instance) + 1;
                foreach (var entry in waiting.Where(entry => entry.Instance == instance && count >= entry.Count).ToList())
                {
                    waiting.Remove(entry);
                    entry.Signal.TrySetResult();
                }
            }

            return release.Task;
        }
    }
}
