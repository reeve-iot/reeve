using AwesomeAssertions;
using Reeve.Infrastructure.Cluster.HostWindow;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.HostWindow;

public sealed class StartupWindowTests
{
    private readonly List<string> calls = [];

    private Func<Task> Step(string name) => () =>
    {
        calls.Add(name);
        return Task.CompletedTask;
    };

    [Fact]
    public async Task A_migrating_replica_decides_then_migrates_the_library_then_raises_the_floor_then_migrates_the_host()
    {
        await StartupWindow.RunAsync(new RecordingCheck(calls), Step("cluster"), Step("host"));

        calls.Should().Equal("decide", "cluster", "floor", "host");
    }

    [Fact]
    public async Task A_replica_that_migrates_nothing_still_decides_and_raises_the_floor()
    {
        await StartupWindow.RunAsync(new RecordingCheck(calls), migrateClusterLibrary: null, migrateHostChain: null);

        calls.Should().Equal("decide", "floor");
    }

    [Fact]
    public async Task A_refusal_at_step_one_runs_no_migration()
    {
        var check = new RecordingCheck(calls) { RefuseDecide = true };

        var run = () => StartupWindow.RunAsync(check, Step("cluster"), Step("host"));

        await run.Should().ThrowAsync<HostWindowRefusedException>();
        calls.Should().Equal("decide");
    }

    [Fact]
    public async Task A_refusal_at_the_floor_leaves_the_host_chain_unmigrated()
    {
        var check = new RecordingCheck(calls) { RefuseFloor = true };

        var run = () => StartupWindow.RunAsync(check, Step("cluster"), Step("host"));

        await run.Should().ThrowAsync<HostWindowRefusedException>();
        calls.Should().Equal("decide", "cluster", "floor");
    }

    [Fact]
    public async Task A_fault_in_a_step_stops_the_sequence_and_is_not_turned_into_a_refusal()
    {
        var check = new RecordingCheck(calls) { FaultDecide = true };

        var run = () => StartupWindow.RunAsync(check, Step("cluster"), Step("host"));

        (await run.Should().ThrowAsync<InvalidOperationException>()).And.Should().NotBeOfType<HostWindowRefusedException>();
        calls.Should().Equal("decide");
    }

    [Fact]
    public async Task A_cancelled_token_reaches_both_checks()
    {
        using var cancel = new CancellationTokenSource();
        var check = new RecordingCheck(calls);

        await StartupWindow.RunAsync(check, Step("cluster"), Step("host"), cancel.Token);

        check.Tokens.Should().NotBeEmpty().And.OnlyContain(token => token == cancel.Token).And.HaveCount(2);
    }

    private sealed class RecordingCheck(List<string> calls) : IHostWindowCheck
    {
        public bool RefuseDecide { get; init; }

        public bool RefuseFloor { get; init; }

        public bool FaultDecide { get; init; }

        public List<CancellationToken> Tokens { get; } = [];

        public Task DecideAsync(CancellationToken cancellationToken)
        {
            calls.Add("decide");
            Tokens.Add(cancellationToken);
            if (RefuseDecide) throw new HostWindowRefusedException("refused");
            if (FaultDecide) throw new InvalidOperationException("the members could not be read");
            return Task.CompletedTask;
        }

        public Task<bool> OtherMembersLiveAsync(CancellationToken cancellationToken) => Task.FromResult(false);

        public Task RaiseFloorAsync(CancellationToken cancellationToken)
        {
            calls.Add("floor");
            Tokens.Add(cancellationToken);
            if (RefuseFloor) throw new HostWindowRefusedException("refused");
            return Task.CompletedTask;
        }
    }
}
