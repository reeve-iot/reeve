using AwesomeAssertions;
using Reeve.Api;
using Reeve.Cluster;

namespace Reeve.Api.Tests;

public sealed class ClusterFloorCommandTests
{
    [Theory]
    [InlineData("--cluster-floor")]
    [InlineData("--cluster-floor unknown --by ops")]
    [InlineData("--cluster-floor lower-version --version invalid --by ops")]
    [InlineData("--cluster-floor lower-version --version 1.0.0")]
    [InlineData("--cluster-floor lower-protocol --protocol 0 --by ops")]
    [InlineData("--cluster-floor lower-protocol --protocol nope --by ops")]
    public async Task A_malformed_command_exits_1_and_calls_nothing(string text)
    {
        var floor = new FakeFloor();
        var (exitCode, output, error) = await RunAsync(text.Split(' ', StringSplitOptions.RemoveEmptyEntries), floor);

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().NotBeEmpty();
        floor.Calls.Should().Be(0);
    }

    [Fact]
    public async Task None_clears_the_version_floor()
    {
        var floor = new FakeFloor { VersionResult = FloorLowering.Lowered };

        var (exitCode, output, error) = await RunAsync(["--cluster-floor", "lower-version", "--version", "none", "--by", "ops"], floor);

        exitCode.Should().Be(0);
        floor.VersionCalls.Should().ContainSingle().Which.Should().Be((null, "ops"));
        output.Should().Contain("Lowered version floor to none");
        error.Should().BeEmpty();
    }

    [Theory]
    [InlineData(FloorLowering.NotAbove, 0)]
    [InlineData(FloorLowering.Changed, 2)]
    public async Task Outcomes_return_their_operator_exit_code(FloorLowering result, int expectedExitCode)
    {
        var floor = new FakeFloor { ProtocolResult = result };

        var (exitCode, output, error) = await RunAsync(["--cluster-floor", "lower-protocol", "--protocol", "3", "--by", "ops"], floor);

        exitCode.Should().Be(expectedExitCode);
        floor.ProtocolCalls.Should().ContainSingle().Which.Should().Be((3, "ops"));
        output.Should().NotBeEmpty();
        error.Should().BeEmpty();
    }

    [Theory]
    [InlineData("active")]
    [InlineData("draining")]
    [InlineData("a-state-a-later-library-adds")]
    public async Task A_member_with_a_valid_lease_that_is_not_joining_refuses_the_lowering(string state)
    {
        var floor = new FakeFloor();
        var members = new[] { Member("replica-j", "joining", true), Member("replica-n", state, true), Member("replica-g", "active", false) };

        var (exitCode, output, error) = await RunAsync(LowerVersion, floor, members);

        exitCode.Should().Be(3);
        output.Should().BeEmpty();
        error.Should().Contain("replica-n").And.NotContain("replica-j").And.NotContain("replica-g");
        floor.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Joining_members_and_members_without_a_valid_lease_do_not_block_the_lowering()
    {
        var floor = new FakeFloor { VersionResult = FloorLowering.Lowered };
        var members = new[] { Member("replica-j", "joining", true), Member("replica-g", "active", false), Member("fenced", "fenced", false) };

        var (exitCode, _, error) = await RunAsync(LowerVersion, floor, members);

        exitCode.Should().Be(0);
        error.Should().BeEmpty();
        floor.VersionCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_library_failure_exits_1_on_the_error_stream_only()
    {
        var floor = new FakeFloor { Failure = new InvalidOperationException("boom") };

        var (exitCode, output, error) = await RunAsync(LowerVersion, floor);

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().Contain("boom");
    }

    [Fact]
    public async Task A_failing_status_read_exits_1_and_lowers_nothing()
    {
        var floor = new FakeFloor();
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await ClusterFloorCommand.RunAsync(
            LowerVersion, () => floor, () => throw new InvalidOperationException("no database"), output, error);

        exitCode.Should().Be(1);
        output.ToString().Should().BeEmpty();
        error.ToString().Should().Contain("no database");
        floor.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_cancelled_token_exits_1_on_the_error_stream_only()
    {
        var floor = new FakeFloor { Failure = new OperationCanceledException() };
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var (exitCode, output, error) = await RunAsync(LowerVersion, floor, cancellation: cancelled.Token);

        exitCode.Should().Be(1);
        output.Should().BeEmpty();
        error.Should().NotBeEmpty();
    }

    [Fact]
    public async Task The_protocol_floor_is_lowered_and_reported_on_the_output_stream()
    {
        var floor = new FakeFloor { ProtocolResult = FloorLowering.Lowered };

        var (exitCode, output, error) = await RunAsync(["--cluster-floor", "lower-protocol", "--protocol", "1", "--by", "ops"], floor);

        exitCode.Should().Be(0);
        floor.ProtocolCalls.Should().ContainSingle().Which.Should().Be((1, "ops"));
        output.Should().NotBeEmpty();
        error.Should().BeEmpty();
    }

    private static readonly string[] LowerVersion = ["--cluster-floor", "lower-version", "--version", "1.0.0", "--by", "ops"];

    private static ClusterMemberStatus Member(string id, string state, bool leaseValid) => new()
    {
        ReplicaId = id,
        Epoch = 1,
        State = state,
        LeaseExpiresAt = DateTimeOffset.UnixEpoch,
        LeaseValid = leaseValid,
        AppliedSeq = 0,
        ServingSince = null,
        Version = "8.0.0",
        Protocol = 1,
        Sections = [],
        Fences = [],
    };

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string[] args, FakeFloor floor, ClusterMemberStatus[]? members = null, CancellationToken cancellation = default)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var status = new FakeStatus(members ?? []);
        var exitCode = await ClusterFloorCommand.RunAsync(args, () => floor, () => status, output, error, cancellation);
        return (exitCode, output.ToString(), error.ToString());
    }

    private sealed class FakeStatus(ClusterMemberStatus[] members) : IClusterStatus
    {
        public Task<ClusterStatusRead> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ClusterStatusRead { ReadAt = DateTimeOffset.UnixEpoch, Members = members });
    }

    private sealed class FakeFloor : IClusterFloorCommand
    {
        public Exception? Failure { get; init; }
        public FloorLowering VersionResult { get; init; } = FloorLowering.NotAbove;
        public FloorLowering ProtocolResult { get; init; } = FloorLowering.NotAbove;
        public List<(string? Version, string By)> VersionCalls { get; } = [];
        public List<(int Protocol, string By)> ProtocolCalls { get; } = [];
        public int Calls => VersionCalls.Count + ProtocolCalls.Count;

        public Task<FloorLowering> LowerVersionFloorAsync(string? version, string loweredBy, CancellationToken ct = default)
        {
            VersionCalls.Add((version, loweredBy));
            if (Failure is not null)
            {
                throw Failure;
            }

            return Task.FromResult(VersionResult);
        }

        public Task<FloorLowering> LowerProtocolFloorAsync(int protocol, string loweredBy, CancellationToken ct = default)
        {
            ProtocolCalls.Add((protocol, loweredBy));
            return Task.FromResult(ProtocolResult);
        }
    }
}
