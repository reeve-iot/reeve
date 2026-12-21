using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolGatewayLossTests
{
    private const string PoolA = "pool-a";
    private const string PoolB = "pool-b";

    private static readonly SiloAddress First = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 11111), 1);
    private static readonly SiloAddress Second = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 22222), 1);
    private static readonly SiloAddress Third = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 33333), 1);

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<string> log = [];
    private readonly Registrations registrations;
    private readonly PoolGatewayLossReactions reactions;
    private readonly PoolSiloLossWatch watch;

    public PoolGatewayLossTests()
    {
        registrations = new Registrations(Record);
        var instances = Substitute.For<IPooledInstances>();
        instances.When(pooled => pooled.Ensure()).Do(_ => Record("ensure"));
        reactions = new PoolGatewayLossReactions(registrations, instances, NullLogger<PoolGatewayLossReactions>.Instance);
        watch = new PoolSiloLossWatch(() => reactions, NullLogger<PoolSiloLossWatch>.Instance);
    }

    private IReadOnlyList<string> Log
    {
        get
        {
            lock (gate)
            {
                return [.. log];
            }
        }
    }

    [Fact]
    public void A_silo_that_was_active_and_is_dead_or_gone_is_a_loss()
    {
        var before = Statuses((First, SiloStatus.Active), (Second, SiloStatus.Active));

        GatewayLoss.Between(before, Statuses((First, SiloStatus.Active), (Second, SiloStatus.Dead))).Should().BeTrue();
        GatewayLoss.Between(before, Statuses((First, SiloStatus.Active))).Should().BeTrue();
    }

    [Fact]
    public void A_silo_that_was_shutting_down_or_stopping_and_is_now_dead_or_gone_is_a_loss()
    {
        foreach (var leaving in new[] { SiloStatus.ShuttingDown, SiloStatus.Stopping })
        {
            var before = Statuses((First, SiloStatus.Active), (Second, leaving));

            GatewayLoss.Between(before, Statuses((First, SiloStatus.Active), (Second, SiloStatus.Dead))).Should().BeTrue();
            GatewayLoss.Between(before, Statuses((First, SiloStatus.Active))).Should().BeTrue();
        }
    }

    [Fact]
    public void A_silo_that_gains_or_is_only_leaving_or_was_already_dead_is_no_loss()
    {
        var before = Statuses((First, SiloStatus.Active), (Second, SiloStatus.Active));

        GatewayLoss.Between(before, Statuses((First, SiloStatus.Active), (Second, SiloStatus.Active), (Third, SiloStatus.Active))).Should().BeFalse();
        GatewayLoss.Between(before, Statuses((First, SiloStatus.Active), (Second, SiloStatus.ShuttingDown))).Should().BeFalse();
        GatewayLoss.Between(before, Statuses((First, SiloStatus.Active), (Second, SiloStatus.Stopping))).Should().BeFalse();
        GatewayLoss.Between(Statuses((First, SiloStatus.Active), (Second, SiloStatus.Dead)), Statuses((First, SiloStatus.Active))).Should().BeFalse();
    }

    [Fact]
    public async Task A_membership_in_which_an_active_silo_turns_dead_registers_the_observer_with_that_pool_once_and_asks_for_one_ensure()
    {
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Active)));
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead)));
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().Equal($"register:{PoolA}", "ensure");
    }

    [Fact]
    public async Task A_silo_that_stays_dead_in_later_readings_starts_no_further_round()
    {
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Active)));
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead)));
        await reactions.WhenIdleAsync().WaitAsync(Guard);
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead)));
        await reactions.WhenIdleAsync().WaitAsync(Guard);
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead)));
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().Equal($"register:{PoolA}", "ensure");
    }

    [Fact]
    public async Task The_first_reading_a_gain_and_a_silo_that_is_leaving_start_no_round()
    {
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead)));
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead), (Third, SiloStatus.Active)));
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead), (Third, SiloStatus.Stopping)));
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().BeEmpty();
    }

    [Fact]
    public async Task A_silo_is_a_loss_of_the_pool_it_belongs_to_only()
    {
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Active)));
        watch.Observed(PoolB, Table((First, SiloStatus.Active), (Second, SiloStatus.Active)));
        watch.Observed(PoolB, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead)));
        watch.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Active)));
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().Equal($"register:{PoolB}", "ensure");
    }

    [Fact]
    public async Task A_lost_pool_registers_and_asks_for_one_ensure_in_that_order()
    {
        reactions.Lost(PoolA);
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().Equal($"register:{PoolA}", "ensure");
    }

    [Fact]
    public async Task Losses_that_arrive_while_a_round_runs_give_exactly_one_more_round_after_it()
    {
        registrations.Hold();
        reactions.Lost(PoolA);
        await registrations.Started(1);

        reactions.Lost(PoolA);
        reactions.Lost(PoolA);
        reactions.Lost(PoolA);
        registrations.Let();
        await registrations.Started(2);
        registrations.Let();
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().Equal($"register:{PoolA}", "ensure", $"register:{PoolA}", "ensure");
    }

    [Fact]
    public async Task A_loss_after_a_round_ended_gives_a_new_round()
    {
        reactions.Lost(PoolA);
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        reactions.Lost(PoolA);
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().Equal($"register:{PoolA}", "ensure", $"register:{PoolA}", "ensure");
    }

    [Fact]
    public async Task A_loss_of_one_pool_does_not_register_with_another_and_two_pools_each_have_their_own_round()
    {
        reactions.Lost(PoolA);
        reactions.Lost(PoolB);
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Where(entry => entry.StartsWith("register:", StringComparison.Ordinal)).Should().BeEquivalentTo([$"register:{PoolA}", $"register:{PoolB}"]);
        Log.Count(entry => entry == "ensure").Should().Be(2);
    }

    [Fact]
    public async Task A_registration_that_throws_does_not_withhold_the_ensure_and_does_not_end_the_rounds_of_the_pool()
    {
        registrations.ThrowNext();

        reactions.Lost(PoolA);
        await reactions.WhenIdleAsync().WaitAsync(Guard);
        reactions.Lost(PoolA);
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().Equal($"register:{PoolA}", "ensure", $"register:{PoolA}", "ensure");
    }

    [Fact]
    public void A_membership_that_cannot_be_checked_does_not_throw_into_the_gateway_refresh()
    {
        var failing = new PoolSiloLossWatch(() => throw new InvalidOperationException("The reaction is missing."), NullLogger<PoolSiloLossWatch>.Instance);
        failing.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Active)));

        var observe = () => failing.Observed(PoolA, Table((First, SiloStatus.Active), (Second, SiloStatus.Dead)));

        observe.Should().NotThrow();
    }

    [Fact]
    public async Task A_registration_that_does_not_succeed_does_not_withhold_the_ensure()
    {
        registrations.FailNext();

        reactions.Lost(PoolA);
        await reactions.WhenIdleAsync().WaitAsync(Guard);

        Log.Should().Equal($"register:{PoolA}", "ensure");
    }

    private static IReadOnlyDictionary<SiloAddress, SiloStatus> Statuses(params (SiloAddress Silo, SiloStatus Status)[] silos) =>
        silos.ToDictionary(silo => silo.Silo, silo => silo.Status);

    private static MembershipTableData Table(params (SiloAddress Silo, SiloStatus Status)[] silos) =>
        new([.. silos.Select(silo => Tuple.Create(new MembershipEntry { SiloAddress = silo.Silo, Status = silo.Status }, "etag"))], new TableVersion(1, "v"));

    private void Record(string entry)
    {
        lock (gate)
        {
            log.Add(entry);
        }
    }

    private sealed class Registrations(Action<string> record) : IPoolReregistrations
    {
        private readonly object sync = new();
        private readonly Queue<TaskCompletionSource> running = new();
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
        private bool holding;
        private bool failNext;
        private bool throwNext;
        private int count;

        public void Hold()
        {
            lock (sync)
            {
                holding = true;
            }
        }

        public void FailNext()
        {
            lock (sync)
            {
                failNext = true;
            }
        }

        public void ThrowNext()
        {
            lock (sync)
            {
                throwNext = true;
            }
        }

        public Task Started(int expected)
        {
            lock (sync)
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
            lock (sync)
            {
                running.TryDequeue(out next);
            }

            next?.TrySetResult();
        }

        public async Task<bool> ReregisterAsync(string poolId, CancellationToken cancellationToken)
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool hold;
            bool fail;
            bool throws;
            lock (sync)
            {
                throws = throwNext;
                throwNext = false;
                count++;
                hold = holding;
                fail = failNext;
                failNext = false;
                if (hold)
                {
                    running.Enqueue(finished);
                }

                foreach (var wait in waiting.Where(wait => wait.Count <= count).ToList())
                {
                    waiting.Remove(wait);
                    wait.Signal.TrySetResult();
                }
            }

            record($"register:{poolId}");
            if (hold)
            {
                await finished.Task.WaitAsync(Guard, cancellationToken);
            }

            return throws ? throw new InvalidOperationException("The registration threw.") : !fail;
        }
    }
}
