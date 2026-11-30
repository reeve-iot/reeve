using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class WorkloadPresenceReconcileBridgeTests
{
    private static readonly DateTimeOffset At = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);

    private static WorkloadPresenceEvent Event(Guid instanceId) => new(
        WorkloadPresenceEventKind.SessionEstablished, instanceId, Guid.NewGuid(), "replica-A", "abc123", "1.2.3", At);

    [Fact]
    public async Task A_presence_event_nudges_its_instance_under_the_presence_reason()
    {
        var notifier = new FakePresenceNotifier();
        var trigger = Substitute.For<IWorkloadReconcileTrigger>();
        var bridge = new WorkloadPresenceReconcileBridge(notifier, trigger, NullLogger<WorkloadPresenceReconcileBridge>.Instance);
        await bridge.StartAsync(CancellationToken.None);
        var instanceId = Guid.NewGuid();

        await notifier.RaiseAsync(Event(instanceId));

        await trigger.Received(1).RequestInstanceAsync(
            instanceId, WorkloadReconcileReasons.Presence, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StopAsync_unsubscribes_so_a_later_event_reaches_nobody()
    {
        var notifier = new FakePresenceNotifier();
        var trigger = Substitute.For<IWorkloadReconcileTrigger>();
        var bridge = new WorkloadPresenceReconcileBridge(notifier, trigger, NullLogger<WorkloadPresenceReconcileBridge>.Instance);
        await bridge.StartAsync(CancellationToken.None);

        await bridge.StopAsync(CancellationToken.None);
        notifier.ObserverCount.Should().Be(0);
        await notifier.RaiseAsync(Event(Guid.NewGuid()));

        await trigger.DidNotReceive().RequestInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_faulting_trigger_does_not_break_the_notifier_fan_out()
    {
        var notifier = new FakePresenceNotifier();
        var trigger = Substitute.For<IWorkloadReconcileTrigger>();
        trigger.RequestInstanceAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("reconciler is down")));
        var bridge = new WorkloadPresenceReconcileBridge(notifier, trigger, NullLogger<WorkloadPresenceReconcileBridge>.Instance);
        await bridge.StartAsync(CancellationToken.None);
        var later = 0;
        notifier.Subscribe((_, _) => { later++; return Task.CompletedTask; });

        var raise = async () => await notifier.RaiseAsync(Event(Guid.NewGuid()));

        await raise.Should().NotThrowAsync("the fan-out is sequential — a throw here costs every later observer its event");
        later.Should().Be(1);
    }

    private sealed class FakePresenceNotifier : IWorkloadPresenceNotifier
    {
        private readonly List<Func<WorkloadPresenceEvent, CancellationToken, Task>> observers = new();

        public int ObserverCount { get { lock (observers) { return observers.Count; } } }

        public ValueTask EmitAsync(WorkloadPresenceEvent presenceEvent, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public IDisposable Subscribe(Func<WorkloadPresenceEvent, CancellationToken, Task> observer)
        {
            lock (observers)
            {
                observers.Add(observer);
            }
            return new Sub(this, observer);
        }

        public async Task RaiseAsync(WorkloadPresenceEvent presenceEvent)
        {
            List<Func<WorkloadPresenceEvent, CancellationToken, Task>> snapshot;
            lock (observers)
            {
                snapshot = new List<Func<WorkloadPresenceEvent, CancellationToken, Task>>(observers);
            }
            foreach (var o in snapshot)
            {
                await o(presenceEvent, CancellationToken.None);
            }
        }

        private sealed class Sub : IDisposable
        {
            private readonly FakePresenceNotifier owner;
            private readonly Func<WorkloadPresenceEvent, CancellationToken, Task> observer;

            public Sub(FakePresenceNotifier owner, Func<WorkloadPresenceEvent, CancellationToken, Task> observer)
            {
                this.owner = owner;
                this.observer = observer;
            }

            public void Dispose()
            {
                lock (owner.observers)
                {
                    owner.observers.Remove(observer);
                }
            }
        }
    }
}
