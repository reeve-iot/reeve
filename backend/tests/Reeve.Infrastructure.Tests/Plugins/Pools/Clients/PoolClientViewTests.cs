using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientViewTests
{
    [Fact]
    public void The_fault_keeps_its_start_while_it_lasts_and_the_start_moves_when_the_fault_changes_or_ends()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
        var view = new PoolClientView(clock);
        view.SetRows(new PoolRows.NoGateway());
        var started = clock.GetUtcNow();

        clock.Advance(TimeSpan.FromMinutes(1));
        view.SetRows(new PoolRows.NoGateway());
        view.Status.Since.Should().Be(started);

        clock.Advance(TimeSpan.FromMinutes(1));
        view.SetRows(new PoolRows.Mismatch("new", "old"));
        view.Status.Since.Should().Be(clock.GetUtcNow());

        clock.Advance(TimeSpan.FromMinutes(1));
        view.SetRows(new PoolRows.Gateways([]));
        view.SetLink(PoolLink.Connected);
        view.Status.State.Should().BeOfType<PoolClientState.Connected>();
        view.Status.Since.Should().Be(clock.GetUtcNow());
    }
}
