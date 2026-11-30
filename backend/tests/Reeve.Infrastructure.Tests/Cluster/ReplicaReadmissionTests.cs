using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ReplicaReadmissionTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    [Fact]
    public void A_fence_turns_eligibility_off_and_cancels_the_eligible_period()
    {
        var eligibility = new ReplicaEligibility();
        var period = eligibility.EligibleToken;

        eligibility.Fence();

        eligibility.IsEligible.Should().BeFalse();
        period.IsCancellationRequested.Should().BeTrue();
        eligibility.EligibleToken.IsCancellationRequested.Should().BeTrue("no period is open while the replica is fenced");
    }

    [Fact]
    public void Readmission_under_the_latest_fence_count_opens_a_new_period()
    {
        var eligibility = new ReplicaEligibility();
        eligibility.Fence();

        eligibility.TryReadmit(eligibility.Fences).Should().BeTrue();

        eligibility.IsEligible.Should().BeTrue();
        eligibility.EligibleToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void Readmission_under_a_count_read_before_a_later_fence_is_refused()
    {
        var eligibility = new ReplicaEligibility();
        eligibility.Fence();
        var seen = eligibility.Fences;
        eligibility.Fence();

        eligibility.TryReadmit(seen).Should().BeFalse();

        eligibility.IsEligible.Should().BeFalse();
    }

    [Fact]
    public async Task The_fence_wait_completes_on_the_next_fence_and_at_once_for_a_stale_count()
    {
        var eligibility = new ReplicaEligibility();
        var wait = eligibility.WaitForFenceAsync(0, CancellationToken.None);
        wait.IsCompleted.Should().BeFalse();

        eligibility.Fence();

        await wait.WaitAsync(Patience);
        eligibility.WaitForFenceAsync(0, CancellationToken.None).IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task A_fenced_replica_is_readmitted_once_its_phase_reads_Serving_after_the_fence()
    {
        var eligibility = new ReplicaEligibility();
        var phase = new FakePhase(ReplicaPhase.Serving);
        await using var host = await RunningAsync(eligibility, phase);

        Fence(eligibility, phase);
        phase.Set(ReplicaPhase.Fenced);
        phase.Set(ReplicaPhase.Loading);
        await phase.WaitForWaiterAsync();
        eligibility.IsEligible.Should().BeFalse("the phase has not reached Serving since the fence");

        phase.Set(ReplicaPhase.Serving);

        await UntilAsync(() => eligibility.IsEligible);
    }

    [Fact]
    public async Task A_Serving_read_taken_before_a_fence_does_not_readmit_after_it()
    {
        var eligibility = new ReplicaEligibility();
        var phase = new FakePhase(ReplicaPhase.Fenced);
        eligibility.Fence();

        phase.Set(ReplicaPhase.Serving);
        phase.OnRead = read =>
        {
            if (read == ReplicaPhase.Serving && eligibility.Fences == 1)
            {
                Fence(eligibility, phase);
            }
        };
        var service = new ReplicaReadmissionHostedService(eligibility, phase, NullLogger<ReplicaReadmissionHostedService>.Instance);
        using var stop = new CancellationTokenSource(Patience);

        var readmission = service.ReadmitAsync(stop.Token);
        await phase.WaitForWaiterAsync();

        eligibility.IsEligible.Should().BeFalse("the Serving read came before the second fence");
        readmission.IsCompleted.Should().BeFalse();

        phase.Set(ReplicaPhase.Serving);

        (await readmission).Should().Be(2);
        eligibility.IsEligible.Should().BeTrue();
    }

    [Fact]
    public async Task A_second_fence_after_readmission_is_waited_for_and_readmitted_again()
    {
        var eligibility = new ReplicaEligibility();
        var phase = new FakePhase(ReplicaPhase.Serving);
        await using var host = await RunningAsync(eligibility, phase);

        Fence(eligibility, phase);
        phase.Set(ReplicaPhase.Serving);
        await UntilAsync(() => eligibility.IsEligible);

        Fence(eligibility, phase);
        await phase.WaitForWaiterAsync();
        eligibility.IsEligible.Should().BeFalse();
        phase.Set(ReplicaPhase.Serving);

        await UntilAsync(() => eligibility.IsEligible);
        eligibility.Fences.Should().Be(2);
    }

    private static void Fence(ReplicaEligibility eligibility, FakePhase phase)
    {
        phase.Set(ReplicaPhase.Fencing);
        eligibility.Fence();
    }

    private static async Task<Running> RunningAsync(ReplicaEligibility eligibility, FakePhase phase)
    {
        var service = new ReplicaReadmissionHostedService(eligibility, phase, NullLogger<ReplicaReadmissionHostedService>.Instance);
        await service.StartAsync(CancellationToken.None);
        return new Running(service);
    }

    private static Task UntilAsync(Func<bool> condition) => Spin.UntilAsync(condition, Patience);

    private sealed class Running(ReplicaReadmissionHostedService service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    private sealed class FakePhase(ReplicaPhase initial) : IReplicaPhase
    {
        private readonly object gate = new();
        private readonly List<(ReplicaPhase Seen, TaskCompletionSource<ReplicaPhase> Changed)> waits = [];
        private TaskCompletionSource waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ReplicaPhase current = initial;

        public Action<ReplicaPhase>? OnRead { get; set; }

        public ReplicaPhase Current
        {
            get
            {
                ReplicaPhase read;
                lock (gate)
                {
                    read = current;
                }

                OnRead?.Invoke(read);
                return read;
            }
        }

        public void Set(ReplicaPhase to)
        {
            List<TaskCompletionSource<ReplicaPhase>> released;
            lock (gate)
            {
                current = to;
                released = waits.Where(w => w.Seen != to).Select(w => w.Changed).ToList();
                waits.RemoveAll(w => w.Seen != to);
            }

            foreach (var changed in released)
            {
                changed.TrySetResult(to);
            }
        }

        public Task<ReplicaPhase> WaitForChangeAsync(ReplicaPhase seen, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource signal;
            var changed = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (current != seen)
                {
                    return Task.FromResult(current);
                }

                waits.Add((seen, changed));
                signal = waiter;
                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            signal.TrySetResult();
            return changed.Task.WaitAsync(cancellationToken);
        }

        public Task WaitForWaiterAsync()
        {
            lock (gate)
            {
                return waits.Count > 0 ? Task.CompletedTask : waiter.Task.WaitAsync(Patience);
            }
        }
    }
}
