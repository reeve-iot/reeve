using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationProcessBudgetTests
{
    [Fact]
    public void Reserves_up_to_capacity_and_not_a_byte_more()
    {
        var budget = new ObservationProcessBudget(100);

        budget.TryReserve(60).Should().BeTrue();
        budget.TryReserve(40).Should().BeTrue();
        budget.TryReserve(1).Should().BeFalse();
        budget.UsedBytes.Should().Be(100);
    }

    [Fact]
    public void A_refused_reservation_takes_nothing()
    {
        var budget = new ObservationProcessBudget(100);
        budget.TryReserve(70).Should().BeTrue();

        budget.TryReserve(31).Should().BeFalse();

        budget.UsedBytes.Should().Be(70);
        budget.TryReserve(30).Should().BeTrue();
    }

    [Fact]
    public void Releasing_makes_room_again()
    {
        var budget = new ObservationProcessBudget(100);
        budget.TryReserve(100).Should().BeTrue();

        budget.Release(25);

        budget.UsedBytes.Should().Be(75);
        budget.TryReserve(25).Should().BeTrue();
        budget.TryReserve(1).Should().BeFalse();
    }

    [Fact]
    public void Releasing_more_than_is_reserved_clamps_at_zero_and_is_counted()
    {
        var budget = new ObservationProcessBudget(100);
        budget.TryReserve(10).Should().BeTrue();

        budget.Release(10);
        budget.OverReleases.Should().Be(0);
        budget.Release(15);
        budget.Release(1);

        budget.UsedBytes.Should().Be(0);
        budget.OverReleases.Should().Be(2);
        budget.TryReserve(100).Should().BeTrue();
        budget.TryReserve(1).Should().BeFalse();
    }

    [Fact]
    public async Task Concurrent_reservations_never_exceed_capacity_and_end_at_zero()
    {
        const long capacity = 1000;
        var budget = new ObservationProcessBudget(capacity);
        var exceeded = 0;

        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 10_000; i++)
            {
                var bytes = 1 + (worker * 31 + i) % 300;
                if (!budget.TryReserve(bytes)) continue;
                if (budget.UsedBytes > capacity) Interlocked.Exchange(ref exceeded, 1);
                budget.Release(bytes);
            }
        })).ToArray();
        await Task.WhenAll(workers);

        exceeded.Should().Be(0);
        budget.UsedBytes.Should().Be(0);
        budget.OverReleases.Should().Be(0);
    }
}
