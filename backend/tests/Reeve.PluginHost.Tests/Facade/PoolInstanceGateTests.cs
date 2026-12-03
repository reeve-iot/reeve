using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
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
    private const string FirstResource = "first-resource";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_second_instance_starts_calls_while_the_first_has_many_of_every_kind()
    {
        await using var pair = new SessionPair();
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

    [Fact]
    public async Task A_lease_check_is_sent_while_the_instance_fills_its_own_places()
    {
        await using var pair = new SessionPair();
        var peer = new ParkingPeer(pair.B);
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var instance = Instance.Create(caller);
        var time = new FakeTimeProvider();
        await using var ownership = new PoolConnectionOwnership(instance.Id, instance.Calls, time, new RecordingLoggerFactory().CreateLogger("ownership"));
        var lease = (await ownership.TryAcquireAsync(FirstResource).WaitAsync(Guard))!;
        var parked = Instance.ParkEveryKind(ownership, instance, perKind: 4);
        try
        {
            await peer.EnteredAsync(instance.Id, PoolCallLimits.MaxOutstandingPerOwner).WaitAsync(Guard);
            caller.Queued.Should().Be(0);

            for (var interval = 1; interval <= 6; interval++)
            {
                time.Advance(PoolDeadlines.LeaseCheckInterval);
                await peer.ChecksAsync(interval).WaitAsync(Guard);
            }

            (await lease.IsStillOwnedAsync()).Should().BeTrue();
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
            var ownership = new PoolConnectionOwnership(Id, Calls, new FakeTimeProvider(), new RecordingLoggerFactory().CreateLogger("ownership"));
            return ParkEveryKind(ownership, this, perKind);
        }

        public static List<Task> ParkEveryKind(PoolConnectionOwnership ownership, Instance instance, int perKind)
        {
            var parked = new List<Task>();
            for (var number = 0; number < perKind; number++)
            {
                parked.Add(instance.Calls.CallAsync(BaselineTargets.Protect, new InstanceRef(instance.Id), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None));
                parked.Add(instance.Calls.CallAsync(StorageTargets.ReadOpen, new InstanceRef(instance.Id), PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, CancellationToken.None));
                parked.Add(ownership.TriggerResyncOnHolderAsync("peer-resource", CancellationToken.None));
                parked.Add(ownership.TryAcquireAsync($"parked-{number}"));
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
        private int checks;
        private readonly List<(int Count, TaskCompletionSource Signal)> checkWaiting = [];

        public ParkingPeer(PoolSession session)
        {
            session.Handle(BaselineTargets.Protect, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, async (request, _, _) =>
            {
                await Park(request.InstanceId);
                return new PoolEmpty();
            });
            session.Handle(StorageTargets.ReadOpen, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, async (request, _, _) =>
            {
                await Park(request.InstanceId);
                return new PoolEmpty();
            });
            session.Handle(LeaseTargets.HolderResync, PoolLeaseJson.Default.HolderResyncRequest, PoolProtocolJson.Default.PoolEmpty, async (request, _, _) =>
            {
                await Park(request.InstanceId);
                return new PoolEmpty();
            });
            session.Handle(LeaseTargets.Acquire, PoolLeaseJson.Default.LeaseAcquireRequest, PoolLeaseJson.Default.LeaseAcquireResponse, async (request, _, _) =>
            {
                if (request.ResourceId == FirstResource)
                {
                    return new LeaseAcquireResponse("lease-1", 27_000);
                }

                await Park(request.InstanceId);
                return new LeaseAcquireResponse(null, 0);
            });
            session.Handle(LeaseTargets.Check, PoolLeaseJson.Default.LeaseCheckRequest, PoolLeaseJson.Default.LeaseCheckResponse, (_, _, _) =>
            {
                lock (gate)
                {
                    checks++;
                    foreach (var entry in checkWaiting.Where(entry => checks >= entry.Count).ToList())
                    {
                        checkWaiting.Remove(entry);
                        entry.Signal.TrySetResult();
                    }
                }

                return Task.FromResult(new LeaseCheckResponse([new LeaseValidity("lease-1", 27_000)]));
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

        public Task ChecksAsync(int count)
        {
            lock (gate)
            {
                if (checks >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                checkWaiting.Add((count, signal));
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
