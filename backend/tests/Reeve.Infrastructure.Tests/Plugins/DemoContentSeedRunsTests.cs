using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Application.Workflows;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.DemoContent;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DemoContentSeedRunsTests
{
    private static readonly DemoContentTarget Target = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ManageFavorites: true);

    private readonly FakeTimeProvider time = new();
    private readonly IDemoContentGrain grain = Substitute.For<IDemoContentGrain>();
    private readonly DemoContentSeedRuns runs;

    public DemoContentSeedRunsTests()
    {
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IDemoContentGrain>(IDemoContentGrain.Home, null).Returns(grain);
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(grains);
        runs = new DemoContentSeedRuns(cluster, time);
    }

    [Fact]
    public async Task A_start_answers_the_run_of_the_grain()
    {
        var run = DemoContentRun.Start(time.GetUtcNow());
        grain.StartAsync(Target).Returns(run);

        (await runs.StartAsync(Target, CancellationToken.None))
            .Should().Be(new DemoContentSeedStatusResponse(run.RunId.ToString(), DemoContentSeedStates.Queued));
    }

    [Theory]
    [InlineData(nameof(DemoContentRunState.Queued), DemoContentSeedStates.Queued)]
    [InlineData(nameof(DemoContentRunState.Running), DemoContentSeedStates.Running)]
    [InlineData(nameof(DemoContentRunState.Succeeded), DemoContentSeedStates.Succeeded)]
    [InlineData(nameof(DemoContentRunState.Failed), DemoContentSeedStates.Failed)]
    public async Task The_latest_run_carries_its_state_outcome_and_count(string state, string expected)
    {
        var run = DemoContentRun.Start(time.GetUtcNow()) with { State = Enum.Parse<DemoContentRunState>(state), Outcome = "seeded", Detail = "Ready.", DeviceCount = 4 };
        grain.GetLatestAsync().Returns(run);

        (await runs.GetLatestAsync(CancellationToken.None))
            .Should().Be(new DemoContentSeedStatusResponse(run.RunId.ToString(), expected, "seeded", "Ready.", 4));
    }

    [Fact]
    public async Task Without_a_run_the_latest_reads_as_none()
    {
        grain.GetLatestAsync().Returns((DemoContentRun?)null);

        (await runs.GetLatestAsync(CancellationToken.None)).Should().Be(new DemoContentSeedStatusResponse(null, DemoContentSeedStates.None));
    }

    [Fact]
    public async Task An_old_run_is_no_longer_reported()
    {
        grain.GetLatestAsync().Returns(DemoContentRun.Start(time.GetUtcNow()).Ended(DemoSeedResult.Seeded(4), time.GetUtcNow()));

        time.Advance(DemoContentSeedRuns.ReportedFor);
        (await runs.GetLatestAsync(CancellationToken.None)).State.Should().Be(DemoContentSeedStates.Succeeded);
        time.Advance(TimeSpan.FromSeconds(1));

        (await runs.GetLatestAsync(CancellationToken.None)).State.Should().Be(DemoContentSeedStates.None);
    }

    [Fact]
    public async Task A_start_on_a_replica_that_has_not_joined_the_cluster_is_refused_as_starting()
    {
        var start = () => new DemoContentSeedRuns(new BackendClusterGate(), time).StartAsync(Target, CancellationToken.None);

        await start.Should().ThrowAsync<WorkflowHostStartingException>();
    }
}
