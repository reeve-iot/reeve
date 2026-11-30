using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Application.Tests.ReplicaStatus;

public sealed class ReplicaLivenessStamperTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly IReplicaBootStateStore bootState = Substitute.For<IReplicaBootStateStore>();
    private readonly IReplicaRosterReader rosterReader = Substitute.For<IReplicaRosterReader>();
    private readonly ReplicaLivenessStamper stamper;

    public ReplicaLivenessStamperTests()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        stamper = new ReplicaLivenessStamper(bootState, rosterReader, clock, NullLogger<ReplicaLivenessStamper>.Instance);
    }

    [Fact]
    public async Task One_statement_stamps_this_replica_the_live_members_and_the_running_processes_but_not_history()
    {
        var old = new ReplicaBootStateRow("old-pod", 0, Now.AddDays(-99), null, null);
        rosterReader.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [old],
            [new ReplicaMember("reeve-1", "1.0.0", Now), new ReplicaMember("reeve-2", "1.0.0", Now)],
            new Dictionary<string, ReplicaStatusReport>(), Now, TimeSpan.FromHours(24))));

        await stamper.StampAsync(CancellationToken.None);

        await bootState.Received(1).MarkSeenLiveAsync(
            Arg.Is<IReadOnlyCollection<string>>(ids => ids.OrderBy(id => id).SequenceEqual(new[] { "reeve-0", "reeve-1", "reeve-2" })),
            Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_silent_replica_still_inside_the_window_is_expected_but_is_not_stamped_as_live()
    {
        var silent = new ReplicaBootStateRow("reeve-3", 0, Now.AddDays(-9), null, null, Now.AddMinutes(-10));
        var roster = ReplicaRoster.Compose("reeve-0", true, [silent], [], new Dictionary<string, ReplicaStatusReport>(), Now, TimeSpan.FromHours(24));
        rosterReader.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(roster));

        await stamper.StampAsync(CancellationToken.None);

        roster.IsExpected("reeve-3").Should().BeTrue();
        await bootState.Received(1).MarkSeenLiveAsync(
            Arg.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "reeve-0" })), Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_roster_that_cannot_be_read_stamps_nothing_and_does_not_throw()
    {
        rosterReader.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ReplicaRoster>(new InvalidOperationException("redis is down")));

        await stamper.StampAsync(CancellationToken.None);

        await bootState.DidNotReceiveWithAnyArgs().MarkSeenLiveAsync(default!, default, default);
    }
}
