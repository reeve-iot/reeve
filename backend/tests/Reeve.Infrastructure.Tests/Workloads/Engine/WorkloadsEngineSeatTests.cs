using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Engine;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Engine;

public sealed class WorkloadsEngineSeatTests
{
    private readonly WorkloadsEngineSeat seat = new();

    [Fact]
    public async Task A_closed_seat_gives_no_leadership()
    {
        (await seat.TryAcquireAsync(CancellationToken.None)).Should().BeNull();
        await seat.CloseAsync();
        (await seat.TryAcquireAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Closing_the_seat_ends_the_leadership_and_its_loss_stays_readable_after_the_resignation()
    {
        seat.Open();
        seat.Open();
        var leadership = (await seat.TryAcquireAsync(CancellationToken.None))!;
        leadership.Lost.IsCancellationRequested.Should().BeFalse();

        await seat.CloseAsync();
        await leadership.DisposeAsync();

        leadership.Lost.IsCancellationRequested.Should().BeTrue();
        (await seat.TryAcquireAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_seat_that_opens_again_gives_a_new_leadership_and_does_not_revive_the_old_one()
    {
        seat.Open();
        var first = (await seat.TryAcquireAsync(CancellationToken.None))!;
        await seat.CloseAsync();

        seat.Open();
        var second = (await seat.TryAcquireAsync(CancellationToken.None))!;

        first.Lost.IsCancellationRequested.Should().BeTrue();
        second.Lost.IsCancellationRequested.Should().BeFalse();
    }
}
