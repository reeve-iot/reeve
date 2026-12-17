using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolClientViewTests
{
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
    private readonly RecordingLogger logger = new();

    [Fact]
    public void The_fault_keeps_its_start_while_it_lasts_and_the_start_moves_when_the_fault_changes_or_ends()
    {
        var view = new PoolClientView("garage", clock, logger);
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
        view.SetLink(new PoolLink.Connected());
        view.Status.State.Should().BeOfType<PoolClientState.Connected>();
        view.Status.Since.Should().Be(clock.GetUtcNow());
    }

    [Fact]
    public void One_warning_is_written_per_change_of_fault_kind_and_one_information_when_the_pool_connects_again()
    {
        var view = new PoolClientView("garage", clock, logger);

        view.SetRows(new PoolRows.NoGateway());
        view.SetRows(new PoolRows.NoGateway());
        view.SetRows(new PoolRows.NoGateway());
        view.SetRows(new PoolRows.Mismatch("new", "old"));
        view.SetRows(new PoolRows.Gateways([]));
        view.SetLink(new PoolLink.Connected());

        logger.Entries.Select(entry => entry.Level).Should().Equal(LogLevel.Warning, LogLevel.Warning, LogLevel.Warning, LogLevel.Information);
        logger.Entries[0].Message.Should().Contain("garage").And.Contain("no active gateway");
        logger.Entries[3].Message.Should().Contain("connected again");
    }

    [Fact]
    public void A_refusal_of_a_certificate_turns_unreachable_gateways_into_a_refused_state()
    {
        var view = new PoolClientView("garage", clock, logger);
        view.SetRows(new PoolRows.Gateways([]));
        view.Status.State.Should().BeOfType<PoolClientState.Unreachable>();

        view.SetRefusal("StaleToken (subject pool:garage)");

        view.Status.State.Should().Be(new PoolClientState.Refused("StaleToken (subject pool:garage)"));
    }
}
