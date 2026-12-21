using System.Collections.Immutable;
using System.Net;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Runtime;
using Reeve.PluginHost.Supervision;
using Xunit;

namespace Reeve.PluginHost.Tests.Supervision;

public sealed class MembershipSweeperTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static readonly SiloAddress First = Silo(11111);
    private static readonly SiloAddress Second = Silo(22222);
    private static readonly SiloAddress Third = Silo(33333);
    private static readonly SiloAddress Fourth = Silo(44444);

    private readonly ScriptedUpdates updates = new();
    private readonly GatedSweep sweeps = new();

    private static SiloAddress Silo(int port) => SiloAddress.New(new IPEndPoint(IPAddress.Loopback, port), 1);

    private static ClusterMembershipSnapshot Cluster(long version, params (SiloAddress Silo, SiloStatus Status)[] members) =>
        new(members.ToImmutableDictionary(member => member.Silo, member => new ClusterMember(member.Silo, member.Status, member.Silo.ToParsableString())), new MembershipVersion(version));

    private static ClusterMembershipSnapshot Everyone(long version) =>
        Cluster(version, (First, SiloStatus.Active), (Second, SiloStatus.Active), (Third, SiloStatus.Active), (Fourth, SiloStatus.Active));

    private static ClusterMembershipSnapshot WithGone(long version, params SiloAddress[] gone) =>
        Cluster(version, [.. new[] { First, Second, Third, Fourth }.Select(silo => (silo, gone.Contains(silo) ? SiloStatus.Dead : SiloStatus.Active))]);

    private Task Run(CancellationTokenSource stop) =>
        new MembershipSweeper(updates, Everyone(1), sweeps.SweepAsync, NullLogger.Instance).RunAsync(stop.Token);

    [Fact]
    public void A_silo_that_turns_dead_is_a_departure()
    {
        SiloDepartures.Between(Everyone(1), WithGone(2, Second)).Should().BeTrue();
    }

    [Theory]
    [InlineData(SiloStatus.ShuttingDown)]
    [InlineData(SiloStatus.Stopping)]
    public void A_silo_that_is_still_shutting_down_is_not_a_departure_yet(SiloStatus status)
    {
        SiloDepartures.Between(Everyone(1), Cluster(2, (First, SiloStatus.Active), (Second, status), (Third, SiloStatus.Active), (Fourth, SiloStatus.Active))).Should().BeFalse();
    }

    [Fact]
    public void A_silo_that_goes_from_stopping_to_dead_is_a_departure()
    {
        var stopping = Cluster(2, (First, SiloStatus.Active), (Second, SiloStatus.Stopping));
        var dead = Cluster(3, (First, SiloStatus.Active), (Second, SiloStatus.Dead));

        SiloDepartures.Between(stopping, dead).Should().BeTrue();
    }

    [Fact]
    public void A_silo_that_disappears_from_the_membership_is_a_departure()
    {
        SiloDepartures.Between(Everyone(1), Cluster(2, (First, SiloStatus.Active))).Should().BeTrue();
    }

    [Fact]
    public void A_silo_that_vanishes_without_having_been_dead_is_a_departure_because_dead_rows_are_pruned()
    {
        var joining = Cluster(2, (First, SiloStatus.Active), (Second, SiloStatus.Joining));
        var stopping = Cluster(3, (First, SiloStatus.Active), (Second, SiloStatus.Stopping));

        SiloDepartures.Between(joining, Cluster(4, (First, SiloStatus.Active))).Should().BeTrue();
        SiloDepartures.Between(stopping, Cluster(4, (First, SiloStatus.Active))).Should().BeTrue();
    }

    [Fact]
    public void A_dead_silo_that_is_pruned_is_not_a_departure_again()
    {
        var dead = Cluster(2, (First, SiloStatus.Active), (Second, SiloStatus.Dead));

        SiloDepartures.Between(dead, Cluster(3, (First, SiloStatus.Active))).Should().BeFalse();
    }

    [Fact]
    public void A_silo_that_joins_or_becomes_active_is_not_a_departure()
    {
        var joining = Cluster(2, (First, SiloStatus.Active), (Second, SiloStatus.Joining));
        var active = Cluster(3, (First, SiloStatus.Active), (Second, SiloStatus.Active));

        SiloDepartures.Between(Cluster(1, (First, SiloStatus.Active)), joining).Should().BeFalse();
        SiloDepartures.Between(joining, active).Should().BeFalse();
        SiloDepartures.Between(active, active).Should().BeFalse();
    }

    [Fact]
    public void A_silo_that_stays_dead_is_not_a_departure_again()
    {
        var dead = Cluster(2, (First, SiloStatus.Active), (Second, SiloStatus.Dead));

        SiloDepartures.Between(dead, Cluster(3, (First, SiloStatus.Active), (Second, SiloStatus.Dead))).Should().BeFalse();
    }

    [Fact]
    public async Task A_departure_runs_one_sweep()
    {
        using var stop = new CancellationTokenSource();
        var run = Run(stop);

        await updates.PushAsync(WithGone(2, Second));
        await sweeps.Started(1);
        sweeps.Let();
        updates.Complete();
        await run.WaitAsync(Guard);

        sweeps.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_silo_that_stays_dead_in_the_next_update_gives_no_second_sweep()
    {
        using var stop = new CancellationTokenSource();
        var run = Run(stop);

        await updates.PushAsync(WithGone(2, Second));
        await sweeps.Started(1);
        sweeps.Let();
        await updates.PushAsync(WithGone(3, Second));
        updates.Complete();
        await run.WaitAsync(Guard);

        sweeps.Count.Should().Be(1);
    }

    [Fact]
    public async Task Changes_that_are_not_departures_run_no_sweep()
    {
        using var stop = new CancellationTokenSource();
        var run = Run(stop);

        var fifth = Silo(55555);
        await updates.PushAsync(Cluster(2, (First, SiloStatus.Active), (Second, SiloStatus.Active), (Third, SiloStatus.Active), (Fourth, SiloStatus.Active), (fifth, SiloStatus.Joining)));
        await updates.PushAsync(Cluster(3, (First, SiloStatus.Active), (Second, SiloStatus.Active), (Third, SiloStatus.Active), (Fourth, SiloStatus.Active), (fifth, SiloStatus.Active)));
        updates.Complete();
        await run.WaitAsync(Guard);

        sweeps.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_departure_while_a_sweep_runs_gives_exactly_one_more_sweep_after_it()
    {
        using var stop = new CancellationTokenSource();
        var run = Run(stop);
        await updates.PushAsync(WithGone(2, Second));
        await sweeps.Started(1);

        await updates.PushAsync(WithGone(3, Second, Third));
        sweeps.Count.Should().Be(1, "a sweep is never started while another one runs");
        sweeps.Let();
        await sweeps.Started(2);
        sweeps.Let();
        updates.Complete();
        await run.WaitAsync(Guard);

        sweeps.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_burst_of_departures_while_a_sweep_runs_gives_exactly_one_more_sweep_after_it()
    {
        using var stop = new CancellationTokenSource();
        var run = Run(stop);
        await updates.PushAsync(WithGone(2, Second));
        await sweeps.Started(1);

        await updates.PushAsync(WithGone(3, Second, Third));
        await updates.PushAsync(WithGone(4, Second, Third, Fourth));
        await updates.PushAsync(WithGone(5, First, Second, Third, Fourth));
        sweeps.Let();
        await sweeps.Started(2);
        sweeps.Let();
        updates.Complete();
        await run.WaitAsync(Guard);

        sweeps.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_change_that_arrives_after_the_pending_sweep_started_gives_one_more_sweep()
    {
        using var stop = new CancellationTokenSource();
        var run = Run(stop);
        await updates.PushAsync(WithGone(2, Second));
        await sweeps.Started(1);
        await updates.PushAsync(WithGone(3, Second, Third));
        sweeps.Let();
        await sweeps.Started(2);

        await updates.PushAsync(WithGone(4, Second, Third, Fourth));
        sweeps.Let();
        await sweeps.Started(3);
        sweeps.Let();
        updates.Complete();
        await run.WaitAsync(Guard);

        sweeps.Count.Should().Be(3);
    }

    [Fact]
    public async Task A_sweep_that_fails_does_not_end_the_subscription_and_the_next_departure_sweeps_again()
    {
        using var stop = new CancellationTokenSource();
        var run = Run(stop);
        sweeps.FailNext();
        await updates.PushAsync(WithGone(2, Second));
        await sweeps.Started(1);

        await updates.PushAsync(WithGone(3, Second, Third));
        sweeps.Let();
        await sweeps.Started(2);
        sweeps.Let();
        updates.Complete();
        await run.WaitAsync(Guard);

        sweeps.Count.Should().Be(2);
    }

    [Fact]
    public async Task Cancelling_ends_the_subscription_and_no_sweep_starts_afterwards()
    {
        using var stop = new CancellationTokenSource();
        var run = Run(stop);
        await updates.PushAsync(Everyone(2));

        await stop.CancelAsync();
        await run.WaitAsync(Guard);

        sweeps.Count.Should().Be(0);
    }

    private sealed class ScriptedUpdates : IAsyncEnumerable<ClusterMembershipSnapshot>
    {
        private readonly Channel<(ClusterMembershipSnapshot Snapshot, TaskCompletionSource Consumed)> channel = Channel.CreateUnbounded<(ClusterMembershipSnapshot, TaskCompletionSource)>();

        public Task PushAsync(ClusterMembershipSnapshot snapshot)
        {
            var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.Writer.TryWrite((snapshot, consumed));
            return consumed.Task.WaitAsync(Guard);
        }

        public void Complete() => channel.Writer.TryComplete();

        public async IAsyncEnumerator<ClusterMembershipSnapshot> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            TaskCompletionSource? previous = null;
            try
            {
                await foreach (var (snapshot, consumed) in channel.Reader.ReadAllAsync(cancellationToken))
                {
                    previous = consumed;
                    yield return snapshot;
                    previous.TrySetResult();
                    previous = null;
                }
            }
            finally
            {
                previous?.TrySetResult();
            }
        }
    }

    private sealed class GatedSweep
    {
        private readonly object gate = new();
        private readonly Queue<TaskCompletionSource> running = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
        private bool failNext;
        private int count;

        public int Count
        {
            get
            {
                lock (gate)
                {
                    return count;
                }
            }
        }

        public void FailNext()
        {
            lock (gate)
            {
                failNext = true;
            }
        }

        public Task Started(int expected)
        {
            lock (gate)
            {
                if (count >= expected)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((expected, signal));
                return signal.Task.WaitAsync(Guard);
            }
        }

        public void Let()
        {
            TaskCompletionSource? next;
            lock (gate)
            {
                running.TryDequeue(out next);
            }

            next?.TrySetResult();
        }

        public async Task SweepAsync()
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool fail;
            lock (gate)
            {
                count++;
                running.Enqueue(finished);
                fail = failNext;
                failNext = false;
                foreach (var wait in waiting.Where(wait => wait.Count <= count).ToList())
                {
                    waiting.Remove(wait);
                    wait.Signal.TrySetResult();
                }
            }

            await finished.Task.WaitAsync(Guard);
            if (fail)
            {
                throw new InvalidOperationException("The sweep failed.");
            }
        }
    }
}
