using System.Diagnostics;
using System.Net.Http.Json;
using AwesomeAssertions;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class RunModesAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private const int Limit = 2;

    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan RunBound = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(30);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
    [Trait("History", "SingleRunOnce")]
    public async Task A_Single_workflow_triggered_on_every_host_runs_once()
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, "single-once");
        var held = await HeldWorkflow.CreateAsync(factory);
        Exception? failure = null;
        try
        {
            _ = held.TriggerOnEach(factory.Hosts);
            var run = await held.Journal.FirstAsync(_ => true, "one host runs the workflow", RunBound);

            var wave = held.TriggerOnEach(factory.Hosts);
            await HeldWorkflow.WaitDecidedAsync(wave, RunBound);
            held.Journal.Runs.Should().ContainSingle("every other trigger, on every host, is skipped while the run goes on");
            wave.IsCompleted.Should().BeTrue("every trigger of the second wave was decided, and each was a skip");

            held.Journal.Finish(run);
            await Waits.UntilAsync(() => run.ExitedAt is not null, "the run finishes", RunBound);
            run.CancelledAt.Should().BeNull("nothing ended the run but its own finish");
            held.Journal.Runs.Should().ContainSingle();
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await held.EndAsync(RunBound);
            held.Dispose();
            await factory.RestoreFleetAsync(failure);
        }
    }

    [Fact]
    [Trait("History", "SlotsParallelLimit")]
    public async Task A_Parallel_workflow_started_from_three_replicas_runs_at_most_two_at_once_and_a_finished_runs_place_is_taken_again()
    {
        await StartFleetAsync("slots-limit");
        var held = await HeldWorkflow.CreateAsync(factory, mode: "Parallel", maxConcurrentRuns: Limit);
        Exception? failure = null;
        try
        {
            var triggers = Enumerable.Range(0, 3).SelectMany(_ => factory.Hosts.Select(held.TriggerOn)).ToArray();
            await Waits.UntilAsync(
                () => held.Journal.Runs.Count >= Limit && triggers.Count(trigger => !trigger.IsCompleted) <= Limit,
                "two runs enter their step and every trigger past the limit is dropped");
            held.Journal.Runs.Should().HaveCount(Limit, "nine triggers on three replicas start two runs");
            triggers.Where(trigger => trigger.IsCompleted).Should().NotBeEmpty().And.OnlyContain(trigger => trigger.IsCompletedSuccessfully, "a dropped trigger is not a failure");

            var finished = held.Journal.Runs[0];
            held.Journal.Finish(finished);
            await Waits.UntilAsync(() => finished.ExitedAt is not null, "the finished run leaves its step");
            var next = await held.TriggerUntilAsync(
                () => factory.Hosts,
                run => run.EnteredAt > finished.ExitedAt,
                "another run takes the finished run's place",
                Overrun);

            next.ExecutionId.Should().NotBe(finished.ExecutionId);
            await AssertEveryTriggerDroppedAsync(held, factory.Hosts, "both places are held again");
            OverLimit(held.Journal.Runs, Limit).Should().BeEmpty("no instant had more than two runs inside their step");
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await EndAsync(held, failure);
        }
    }

    [Fact]
    [Trait("History", "SlotsLoweredLimit")]
    public async Task Lowering_a_Parallel_workflows_limit_refuses_new_runs_and_stops_none_of_those_running()
    {
        await StartFleetAsync("slots-lowered");
        var (b, _) = await factory.PeersAsync();
        var held = await HeldWorkflow.CreateAsync(factory, mode: "Parallel", maxConcurrentRuns: Limit);
        Exception? failure = null;
        try
        {
            var onA = await StartOneAsync(held, factory.Services);
            var onB = await StartOneAsync(held, b.Services);

            using (var lowered = await held.SetLimitAsync(1))
            {
                lowered.EnsureSuccessStatusCode();
            }

            var loweredAt = Stopwatch.GetTimestamp();
            await AssertEveryTriggerDroppedAsync(held, factory.Hosts, "two runs hold places above the lowered limit");

            foreach (var run in new[] { onA, onB })
            {
                run.CancelledAt.Should().BeNull("a lowered limit stops no run that holds a place");
            }

            held.Journal.Finish(onA);
            await Waits.UntilAsync(() => onA.ExitedAt is not null, "the first run leaves its step");
            await AssertEveryTriggerDroppedAsync(held, factory.Hosts, "the run still holding a place fills the lowered limit");

            onB.CancelledAt.Should().BeNull("a lowered limit stops no run that holds a place");
            held.Journal.Finish(onB);
            await Waits.UntilAsync(() => onB.ExitedAt is not null, "the second run leaves its step");
            var after = await held.TriggerUntilAsync(
                () => factory.Hosts, run => run.EnteredAt > onB.ExitedAt, "a run starts once the count is below the new limit", Overrun);
            await AssertEveryTriggerDroppedAsync(held, factory.Hosts, "one run fills the lowered limit");
            OverLimit([.. held.Journal.Runs.Where(run => run.EnteredAt > loweredAt)], 1).Should().BeEmpty();
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await EndAsync(held, failure);
        }
    }

    private async Task StartFleetAsync(string name)
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.AssertAllServingAsync(ServingBound);
        await AcceptanceSupport.AdministratorAsync(factory, name);
    }

    private static async Task<HeldRun> StartOneAsync(HeldWorkflow held, IServiceProvider host)
    {
        var before = held.Journal.Runs.ToHashSet();
        _ = held.TriggerOn(host);
        return await held.Journal.FirstAsync(run => !before.Contains(run), "a run starts in a free place");
    }

    private static async Task AssertEveryTriggerDroppedAsync(HeldWorkflow held, IEnumerable<IServiceProvider> hosts, string because)
    {
        var round = hosts.Select(held.TriggerOn).ToArray();
        await Waits.UntilAsync(() => round.All(trigger => trigger.IsCompleted), because, Overrun);
        round.Should().NotBeEmpty().And.OnlyContain(trigger => trigger.IsCompletedSuccessfully, because);
    }

    private static List<(long From, long To)> OverLimit(IReadOnlyList<HeldRun> runs, int limit)
    {
        var edges = runs
            .SelectMany(run => new[] { (At: run.EnteredAt, Step: 1), (At: run.ExitedAt ?? long.MaxValue, Step: -1) })
            .OrderBy(edge => edge.At).ThenBy(edge => edge.Step);
        var spans = new List<(long From, long To)>();
        var running = 0;
        var from = 0L;
        foreach (var (at, step) in edges)
        {
            var before = running;
            running += step;
            if (before <= limit && running > limit)
            {
                from = at;
            }
            else if (before > limit && running <= limit)
            {
                spans.Add((from, at));
            }
        }

        if (running > limit)
        {
            spans.Add((from, long.MaxValue));
        }

        return spans;
    }

    private async Task EndAsync(HeldWorkflow held, Exception? failure)
    {
        try
        {
            await held.EndAsync(Overrun);
            held.Dispose();
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }
}
