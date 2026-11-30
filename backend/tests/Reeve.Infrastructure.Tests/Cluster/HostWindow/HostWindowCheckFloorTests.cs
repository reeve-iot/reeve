using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.HostWindow;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.HostWindow;

public sealed class HostWindowCheckFloorTests
{
    private readonly IClusterVersionGate gate = Substitute.For<IClusterVersionGate>();

    private HostWindowCheck Check(string? rollFrom) => new(
        new ConfigurationBuilder().Build(),
        new RecoveryReplicaIdentity("backend-0"),
        new HostWindowIdentity("8.1.0", rollFrom),
        gate,
        NullLogger<HostWindowCheck>.Instance);

    [Fact]
    public async Task Without_a_roll_from_the_floor_is_left_alone()
    {
        await Check(rollFrom: null).RaiseFloorAsync(CancellationToken.None);

        await gate.DidNotReceiveWithAnyArgs().RequireVersionAsync(default!, default);
    }

    [Fact]
    public async Task With_a_roll_from_the_floor_is_raised_to_exactly_it()
    {
        gate.RequireVersionAsync("8.0.0", Arg.Any<CancellationToken>()).Returns(true);

        await Check("8.0.0").RaiseFloorAsync(CancellationToken.None);

        await gate.Received(1).RequireVersionAsync("8.0.0", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_member_below_the_roll_from_that_holds_a_lease_refuses()
    {
        gate.RequireVersionAsync("8.0.0", Arg.Any<CancellationToken>()).Returns(false);

        var raise = () => Check("8.0.0").RaiseFloorAsync(CancellationToken.None);

        (await raise.Should().ThrowAsync<HostWindowRefusedException>()).WithMessage("*8.0.0*");
    }

    [Fact]
    public async Task A_fault_of_the_gate_is_a_boot_failure_not_a_refusal()
    {
        gate.RequireVersionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("the change-log lock"));

        var raise = () => Check("8.0.0").RaiseFloorAsync(CancellationToken.None);

        await raise.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task A_database_without_the_cluster_schema_has_no_floor_to_raise_and_is_left_to_the_schema_checks()
    {
        gate.RequireVersionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PostgresException("relation does not exist", "ERROR", "ERROR", PostgresErrorCodes.UndefinedTable));

        await Check("8.0.0").RaiseFloorAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Another_database_error_in_the_raise_is_a_boot_failure()
    {
        gate.RequireVersionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PostgresException("permission denied", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege));

        var raise = () => Check("8.0.0").RaiseFloorAsync(CancellationToken.None);

        await raise.Should().ThrowAsync<PostgresException>();
    }
}
