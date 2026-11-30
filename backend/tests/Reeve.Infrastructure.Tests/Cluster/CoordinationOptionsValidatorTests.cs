using AwesomeAssertions;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class CoordinationOptionsValidatorTests
{
    private readonly CoordinationOptionsValidator _validator = new();

    [Fact]
    public void Defaults_are_accepted()
    {
        _validator.Validate(null, new CoordinationOptions()).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("00:00:30")]
    [InlineData("4000.00:00:00")]
    public void A_boot_state_retention_outside_one_to_3650_days_is_rejected(string retention)
    {
        var result = _validator.Validate(null, new CoordinationOptions { BootStateRetention = TimeSpan.Parse(retention) });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("BootStateRetention");
    }

    [Theory]
    [InlineData("00:01:00", "7.00:00:00")]
    [InlineData("8.00:00:00", "7.00:00:00")]
    public void A_missing_replica_window_under_five_minutes_or_over_the_retention_is_rejected(string window, string retention)
    {
        var result = _validator.Validate(null, new CoordinationOptions
        {
            MissingReplicaWindow = TimeSpan.Parse(window),
            BootStateRetention = TimeSpan.Parse(retention),
        });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("MissingReplicaWindow");
    }

    [Fact]
    public void Heartbeat_interval_must_be_positive()
    {
        _validator.Validate(null, new CoordinationOptions { HeartbeatInterval = TimeSpan.Zero })
            .FailureMessage.Should().Contain("positive");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(9)]
    public void Peer_grace_at_or_below_the_heartbeat_interval_is_rejected(int peerGraceSeconds)
    {
        var result = _validator.Validate(null, new CoordinationOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(10),
            PeerGrace = TimeSpan.FromSeconds(peerGraceSeconds),
        });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("PeerGrace").And.Contain("HeartbeatInterval");
    }
}
