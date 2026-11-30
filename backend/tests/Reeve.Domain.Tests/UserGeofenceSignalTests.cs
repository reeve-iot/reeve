using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public class UserGeofenceSignalTests
{
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid geofenceId = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    [Fact]
    public void A_crossing_in_the_stored_direction_is_redundant()
    {
        var signal = new UserGeofenceSignal(userId, geofenceId, isInside: true, now);

        signal.ShouldEmit(isInside: true).Should().BeFalse();
    }

    [Fact]
    public void A_crossing_in_the_opposite_direction_emits()
    {
        var signal = new UserGeofenceSignal(userId, geofenceId, isInside: true, now);

        signal.ShouldEmit(isInside: false).Should().BeTrue();
    }

    [Fact]
    public void Recording_flips_the_stored_direction()
    {
        var signal = new UserGeofenceSignal(userId, geofenceId, isInside: true, now);

        signal.Record(isInside: false, now.AddMinutes(1));

        signal.IsInside.Should().BeFalse();
        signal.LastEmittedAtUtc.Should().Be(now.AddMinutes(1));
        signal.ShouldEmit(isInside: false).Should().BeFalse();
    }

    [Fact]
    public void An_empty_user_or_geofence_is_rejected()
    {
        var withoutUser = () => new UserGeofenceSignal(Guid.Empty, geofenceId, isInside: true, now);
        var withoutGeofence = () => new UserGeofenceSignal(userId, Guid.Empty, isInside: true, now);

        withoutUser.Should().Throw<ArgumentException>();
        withoutGeofence.Should().Throw<ArgumentException>();
    }
}
