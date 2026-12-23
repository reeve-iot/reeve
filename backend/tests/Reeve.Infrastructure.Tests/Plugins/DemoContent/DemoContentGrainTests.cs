using AwesomeAssertions;
using Orleans;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins.DemoContent;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.DemoContent;

public sealed class DemoContentGrainTests : IAsyncDisposable
{
    private const string InterruptedDetail = "The run was interrupted by a restart. Start it again.";

    private readonly DemoContentGrainRig rig = new();

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public async Task A_start_answers_a_queued_run_that_reads_as_running_and_then_as_seeded()
    {
        var grain = await rig.ActivateAsync();
        (await grain.GetLatestAsync()).Should().BeNull();

        var started = await grain.StartAsync(DemoContentGrainRig.Target);

        started.State.Should().Be(DemoContentRunState.Queued);
        var call = await rig.Seeder.NextAsync();
        call.Target.Should().Be(DemoContentGrainRig.Target);
        (await grain.GetLatestAsync()).Should().Be(started with { State = DemoContentRunState.Running });
        rig.Stored.Latest.Should().Be(started with { State = DemoContentRunState.Running });

        rig.Time.Advance(TimeSpan.FromMinutes(2));
        call.Result.SetResult(DemoSeedResult.Seeded(4));
        await EndAsync(started.RunId);

        rig.Stored.Latest.Should().Be(new DemoContentRun(
            started.RunId, DemoContentRunState.Succeeded, started.StartedAt, started.StartedAt.AddMinutes(2), "seeded", "Demo content is ready (4 devices).", 4));
        (await grain.GetLatestAsync()).Should().Be(rig.Stored.Latest);
    }

    [Fact]
    public async Task A_second_start_during_a_run_answers_the_same_run_and_seeds_once()
    {
        var grain = await rig.ActivateAsync();
        var first = await grain.StartAsync(DemoContentGrainRig.Target);
        var call = await rig.Seeder.NextAsync();

        var second = await grain.StartAsync(DemoContentGrainRig.Target);

        second.RunId.Should().Be(first.RunId);
        call.Result.SetResult(DemoSeedResult.Seeded(1));
        await EndAsync(first.RunId);
        rig.Seeder.Waiting.Should().Be(0);
    }

    [Theory]
    [InlineData(nameof(DemoContentRunState.Queued))]
    [InlineData(nameof(DemoContentRunState.Running))]
    public async Task A_run_that_was_active_when_the_process_died_reads_as_failed_and_can_be_started_again(string state)
    {
        var lost = DemoContentRun.Start(rig.Time.GetUtcNow()) with { State = Enum.Parse<DemoContentRunState>(state) };
        rig.Stored.Latest = lost;

        var grain = await rig.ActivateAsync();

        var latest = await grain.GetLatestAsync();
        latest!.RunId.Should().Be(lost.RunId);
        latest.State.Should().Be(DemoContentRunState.Failed);
        latest.Detail.Should().Be(InterruptedDetail);
        rig.Stored.Latest.Should().Be(latest);

        (await grain.StartAsync(DemoContentGrainRig.Target)).RunId.Should().NotBe(lost.RunId);
        (await rig.Seeder.NextAsync()).Result.SetResult(DemoSeedResult.Seeded(1));
    }

    [Fact]
    public async Task A_failed_run_names_the_seeders_reason_and_can_be_started_again()
    {
        var grain = await rig.ActivateAsync();
        var failed = await grain.StartAsync(DemoContentGrainRig.Target);
        (await rig.Seeder.NextAsync()).Result.SetResult(DemoSeedResult.PreflightFailed("StorageClass 'fast' was not found."));
        await EndAsync(failed.RunId);
        var ended = await grain.GetLatestAsync();
        (ended!.State, ended.Outcome, ended.Detail).Should().Be((DemoContentRunState.Failed, "preflightFailed", "StorageClass 'fast' was not found."));

        var again = await grain.StartAsync(DemoContentGrainRig.Target);

        again.RunId.Should().NotBe(failed.RunId);
        (await rig.Seeder.NextAsync()).Result.SetResult(DemoSeedResult.Seeded(1));
        await EndAsync(again.RunId);
        (await grain.GetLatestAsync())!.State.Should().Be(DemoContentRunState.Succeeded);
    }

    [Fact]
    public async Task A_seeder_that_throws_fails_the_run_with_the_reason()
    {
        var grain = await rig.ActivateAsync();
        var started = await grain.StartAsync(DemoContentGrainRig.Target);

        (await rig.Seeder.NextAsync()).Result.SetException(new InvalidOperationException("the rooms could not be written"));
        await EndAsync(started.RunId);

        var latest = await grain.GetLatestAsync();
        (latest!.State, latest.Outcome).Should().Be((DemoContentRunState.Failed, "error"));
        latest.Detail.Should().Contain("the rooms could not be written");
    }

    [Fact]
    public async Task The_stop_of_the_application_ends_the_run_as_interrupted()
    {
        var grain = await rig.ActivateAsync();
        var started = await grain.StartAsync(DemoContentGrainRig.Target);
        await rig.Seeder.NextAsync();

        await rig.StopApplicationAsync();

        await EndAsync(started.RunId);
        rig.Stored.Latest!.Detail.Should().Be(InterruptedDetail);
    }

    [Fact]
    public async Task A_deactivation_waits_until_the_interrupted_run_is_stored()
    {
        var grain = await rig.ActivateAsync();
        await grain.StartAsync(DemoContentGrainRig.Target);
        await rig.Seeder.NextAsync();

        await grain.OnDeactivateAsync(
            new DeactivationReason(DeactivationReasonCode.ShuttingDown, "stop"), TestContext.Current.CancellationToken);

        rig.Stored.Latest!.State.Should().Be(DemoContentRunState.Failed);
        rig.Stored.Latest.Detail.Should().Be(InterruptedDetail);
    }

    [Fact]
    public async Task A_start_that_cannot_be_stored_is_refused_and_leaves_the_last_run_in_place()
    {
        var before = DemoContentRun.Start(rig.Time.GetUtcNow()).Ended(DemoSeedResult.Seeded(1), rig.Time.GetUtcNow());
        rig.Stored.Latest = before;
        var grain = await rig.ActivateAsync();
        rig.Stored.WriteFault = new InvalidOperationException("the store is down");

        var start = () => grain.StartAsync(DemoContentGrainRig.Target);

        await start.Should().ThrowAsync<InvalidOperationException>();
        (await grain.GetLatestAsync()).Should().Be(before);
        rig.Seeder.Waiting.Should().Be(0);
    }

    private Task EndAsync(Guid runId) => Spin.UntilAsync(
        () => rig.Stored.Latest is { IsActive: false } ended && ended.RunId == runId, because: "the run did not end");
}
