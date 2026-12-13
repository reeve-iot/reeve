using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Repairs;
using Reeve.PluginHost.Protocol.Session;
using NSubstitute;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostLaneAdmissionTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_publication_arms_a_host_lane_trigger_without_waiting_for_the_backstop()
    {
        var firstPassReconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alerts = new InMemoryAlertStore { AfterOpenRead = () => firstPassReconciled.TrySetResult() };
        var rig = new TriggerLaneRig(alerts: alerts);
        rig.PoolBecomesSingleCopyHostedElsewhere();
        rig.Add(TriggerLaneRig.PooledTypeId);
        var publications = new ManualPublications();
        var service = new FeedDrivenTriggerHostedService(rig.Runner, publications, rig.Reloader) { StartupDelay = TimeSpan.Zero };

        await service.StartAsync(CancellationToken.None);
        await firstPassReconciled.Task.WaitAsync(Guard);
        rig.Pooled.Started.Should().Be(0, "the pool has no session here yet");

        rig.PoolBecomesSingleCopyHostedHere();
        publications.Publish(TriggerLaneRig.PoolId);
        await rig.Pooled.WhenStartedAsync();

        await service.StopAsync(CancellationToken.None);
        rig.Pooled.Started.Should().Be(1);
    }

    [Fact]
    public async Task The_service_observes_publications_only_while_its_loop_runs()
    {
        var firstPassReconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alerts = new InMemoryAlertStore { AfterOpenRead = () => firstPassReconciled.TrySetResult() };
        var rig = new TriggerLaneRig(alerts: alerts);
        var publications = new ManualPublications();
        var service = new FeedDrivenTriggerHostedService(rig.Runner, publications, rig.Reloader) { StartupDelay = TimeSpan.Zero };

        await service.StartAsync(CancellationToken.None);
        await firstPassReconciled.Task.WaitAsync(Guard);
        publications.Observers.Should().Be(1);

        await service.StopAsync(CancellationToken.None);

        publications.Observers.Should().Be(0);
    }

    private sealed class ManualPublications : IPoolPublications
    {
        private readonly Lock gate = new();
        private readonly List<Action<PoolReplica>> observers = [];

        public IReadOnlyList<PoolReplica> Published => [];

        public int Observers
        {
            get
            {
                lock (gate)
                {
                    return observers.Count;
                }
            }
        }

        public IDisposable Observe(Action<PoolReplica> published)
        {
            lock (gate)
            {
                observers.Add(published);
            }

            return new Subscription(this, published);
        }

        public void Publish(string poolId)
        {
            var replica = new PoolReplica(poolId, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
            Action<PoolReplica>[] current;
            lock (gate)
            {
                current = [.. observers];
            }

            foreach (var observer in current)
            {
                observer(replica);
            }
        }

        private sealed class Subscription(ManualPublications owner, Action<PoolReplica> published) : IDisposable
        {
            public void Dispose()
            {
                lock (owner.gate)
                {
                    owner.observers.Remove(published);
                }
            }
        }
    }
}
