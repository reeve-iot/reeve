using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.ReplicaStatus;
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
        view.SetRows(new PoolRows.Unreadable("down"));
        view.Status.Since.Should().Be(clock.GetUtcNow());

        clock.Advance(TimeSpan.FromMinutes(1));
        view.SetRows(new PoolRows.Gateways([]));
        view.SetLink(new PoolLink.Connected());
        view.Status.State.Should().BeOfType<PoolClientState.Connected>();
        view.Status.Since.Should().Be(clock.GetUtcNow());
    }

    [Fact]
    public void The_start_moves_whenever_the_state_changes_to_another_kind_even_when_neither_is_a_fault_kind_of_its_own()
    {
        var view = new PoolClientView("garage", clock, logger);
        var started = clock.GetUtcNow();
        view.Status.State.Should().BeOfType<PoolClientState.Connecting>();

        clock.Advance(TimeSpan.FromMinutes(1));
        view.SetRows(new PoolRows.Gateways([]));
        view.SetLink(new PoolLink.Connected());
        view.Status.State.Should().BeOfType<PoolClientState.Connected>();
        view.Status.Since.Should().Be(started + TimeSpan.FromMinutes(1));

        clock.Advance(TimeSpan.FromMinutes(1));
        view.SetLink(new PoolLink.Connecting());
        view.Status.State.Should().BeOfType<PoolClientState.Unreachable>();
        view.Status.Since.Should().Be(started + TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void One_warning_is_written_per_change_of_fault_kind_and_one_information_when_the_pool_connects_again()
    {
        var view = new PoolClientView("garage", clock, logger);

        view.SetRows(new PoolRows.NoGateway());
        view.SetRows(new PoolRows.NoGateway());
        view.SetRows(new PoolRows.NoGateway());
        view.SetRows(new PoolRows.Unreadable("down"));
        view.SetRows(new PoolRows.Gateways([]));
        view.SetLink(new PoolLink.Connected());

        logger.Entries.Select(entry => entry.Level).Should().Equal(LogLevel.Warning, LogLevel.Warning, LogLevel.Warning, LogLevel.Information);
        logger.Entries[0].Message.Should().Contain("garage").And.Contain("no active gateway");
        logger.Entries[3].Message.Should().Contain("connected again");
    }

    [Fact]
    public void A_client_whose_gateway_connected_before_the_client_finished_starting_is_connected_only_once_it_has_started()
    {
        var view = new PoolClientView("garage", clock, logger);
        var link = new PoolClientLink(view);
        view.SetRows(new PoolRows.Gateways([]));

        link.Gateways(true);
        view.Status.State.Should().NotBeOfType<PoolClientState.Connected>();
        view.Lost.IsCancellationRequested.Should().BeTrue();

        link.Started();
        view.Status.State.Should().BeOfType<PoolClientState.Connected>();

        link.Gateways(false);
        view.Status.State.Should().NotBeOfType<PoolClientState.Connected>();

        link.Gateways(true);
        view.Status.State.Should().BeOfType<PoolClientState.Connected>();
    }

    [Fact]
    public void A_refused_silo_that_leaves_does_not_make_the_remaining_gateway_read_as_refused()
    {
        var view = new PoolClientView("garage", clock, logger);
        var refusedSilo = new PoolGateway(Orleans.Runtime.SiloAddress.New(new System.Net.IPEndPoint(System.Net.IPAddress.Parse("10.0.0.7"), 11111), 1), new System.Net.IPEndPoint(System.Net.IPAddress.Parse("10.0.0.7"), 30000));
        var remaining = new PoolGateway(Orleans.Runtime.SiloAddress.New(new System.Net.IPEndPoint(System.Net.IPAddress.Parse("10.0.0.8"), 11111), 1), new System.Net.IPEndPoint(System.Net.IPAddress.Parse("10.0.0.8"), 30000));
        view.SetRows(new PoolRows.Gateways([refusedSilo, remaining]));
        view.SetRefusal("StaleToken (subject pool:garage)");
        view.Status.State.Should().BeOfType<PoolClientState.Refused>();

        view.SetRows(new PoolRows.Gateways([remaining]));

        view.Status.State.Should().BeOfType<PoolClientState.Unreachable>().Which.Gateways.Should().Equal("10.0.0.8:30000");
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

    private static readonly PoolBuildDifference Difference = new("1.6.0+new", "1.5.0+old");

    private PoolClientView ConnectedView()
    {
        var view = new PoolClientView("garage", clock, logger);
        var link = new PoolClientLink(view);
        view.SetRows(new PoolRows.Gateways([], Difference));
        link.Gateways(true);
        link.Started();
        return view;
    }

    [Fact]
    public void A_mismatch_younger_than_ten_minutes_leaves_the_client_connected_with_no_fault()
    {
        var view = ConnectedView();

        clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        view.SetRows(new PoolRows.Gateways([], Difference));

        view.Status.State.Should().BeOfType<PoolClientState.Connected>().Which.Fault.Should().BeNull();
        view.Lost.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void A_mismatch_older_than_ten_minutes_names_the_fault_from_the_first_sighting_and_the_client_keeps_serving()
    {
        var view = ConnectedView();
        var firstSeen = clock.GetUtcNow();
        var lost = view.Lost;

        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        view.SetRows(new PoolRows.Gateways([], Difference));

        var connected = view.Status.State.Should().BeOfType<PoolClientState.Connected>().Which;
        connected.Fault.Should().Be(PoolClientFaultKind.BuildMismatch);
        connected.Builds.Should().Be(new PoolBuildSpread.LastingMismatch(firstSeen, Difference));
        lost.IsCancellationRequested.Should().BeFalse();
        view.Lost.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void The_lasting_mismatch_is_written_once_as_a_warning_naming_both_builds()
    {
        var view = ConnectedView();
        var written = logger.Entries.Count;

        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        view.SetRows(new PoolRows.Gateways([], Difference));
        view.SetRows(new PoolRows.Gateways([], Difference));

        var entries = logger.Entries.Skip(written).ToList();
        entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        entries[0].Message.Should().Contain("garage").And.Contain("1.5.0+old").And.Contain("1.6.0+new");
    }

    [Fact]
    public void Agreeing_builds_clear_the_fault_and_a_new_mismatch_starts_a_new_ten_minutes()
    {
        var view = ConnectedView();
        clock.Advance(TimeSpan.FromMinutes(11));
        view.SetRows(new PoolRows.Gateways([], Difference));
        view.Status.State.Fault.Should().Be(PoolClientFaultKind.BuildMismatch);

        view.SetRows(new PoolRows.Gateways([]));
        view.Status.State.Should().BeOfType<PoolClientState.Connected>().Which.Fault.Should().BeNull();

        clock.Advance(TimeSpan.FromMinutes(1));
        view.SetRows(new PoolRows.Gateways([], Difference));
        clock.Advance(TimeSpan.FromMinutes(9));
        view.SetRows(new PoolRows.Gateways([], Difference));

        view.Status.State.Fault.Should().BeNull();
    }

    [Fact]
    public void A_mismatch_that_flickers_restarts_the_ten_minutes_each_time()
    {
        var view = ConnectedView();

        clock.Advance(TimeSpan.FromMinutes(8));
        view.SetRows(new PoolRows.Gateways([]));
        clock.Advance(TimeSpan.FromMinutes(1));
        view.SetRows(new PoolRows.Gateways([], Difference));
        clock.Advance(TimeSpan.FromMinutes(8));
        view.SetRows(new PoolRows.Gateways([], Difference));

        view.Status.State.Fault.Should().BeNull();

        clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        view.SetRows(new PoolRows.Gateways([], Difference));

        view.Status.State.Fault.Should().Be(PoolClientFaultKind.BuildMismatch);
    }

    [Fact]
    public void A_failed_read_in_between_does_not_reset_the_clock_and_the_mismatch_still_becomes_lasting()
    {
        var view = ConnectedView();
        var firstSeen = clock.GetUtcNow();

        clock.Advance(TimeSpan.FromMinutes(5));
        view.SetRows(new PoolRows.Unreadable("database down"));
        view.Status.State.Fault.Should().BeNull();

        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        view.SetRows(new PoolRows.Gateways([], Difference));

        view.Status.State.Should().BeOfType<PoolClientState.Connected>().Which.Builds
            .Should().Be(new PoolBuildSpread.LastingMismatch(firstSeen, Difference));
    }

    [Fact]
    public void A_reconnect_during_a_lasting_mismatch_logs_the_connection_and_does_not_repeat_the_mismatch_warning()
    {
        var view = new PoolClientView("garage", clock, logger);
        var link = new PoolClientLink(view);
        view.SetRows(new PoolRows.Gateways([], Difference));
        link.Gateways(true);
        link.Started();
        clock.Advance(TimeSpan.FromMinutes(11));
        view.SetRows(new PoolRows.Gateways([], Difference));
        var written = logger.Entries.Count;

        link.Gateways(false);
        link.Gateways(true);

        var entries = logger.Entries.Skip(written).ToList();
        entries.Select(entry => entry.Level).Should().Equal(LogLevel.Warning, LogLevel.Information);
        entries.Should().NotContain(entry => entry.Message.Contains("1.5.0+old"));
        entries[1].Message.Should().Contain("connected again");
    }

    [Fact]
    public void Builds_agreeing_again_while_connected_log_one_information_line()
    {
        var view = ConnectedView();
        clock.Advance(TimeSpan.FromMinutes(11));
        view.SetRows(new PoolRows.Gateways([], Difference));
        var written = logger.Entries.Count;

        view.SetRows(new PoolRows.Gateways([]));

        var entry = logger.Entries.Skip(written).Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Information);
        entry.Message.Should().Contain("garage");
    }

    [Fact]
    public void A_mismatch_does_not_move_the_time_the_client_connected()
    {
        var view = ConnectedView();
        var connectedSince = view.Status.Since;

        clock.Advance(TimeSpan.FromMinutes(11));
        view.SetRows(new PoolRows.Gateways([], Difference));

        view.Status.State.Fault.Should().Be(PoolClientFaultKind.BuildMismatch);
        view.Status.Since.Should().Be(connectedSince);
    }

    [Fact]
    public void The_named_build_follows_a_change_of_the_other_build_while_the_clock_keeps_running()
    {
        var view = ConnectedView();
        var firstSeen = clock.GetUtcNow();
        var other = new PoolBuildDifference("1.6.0+new", "1.4.0+older");

        clock.Advance(TimeSpan.FromMinutes(11));
        view.SetRows(new PoolRows.Gateways([], other));

        view.Status.State.Should().BeOfType<PoolClientState.Connected>().Which.Builds
            .Should().Be(new PoolBuildSpread.LastingMismatch(firstSeen, other));
    }
}
