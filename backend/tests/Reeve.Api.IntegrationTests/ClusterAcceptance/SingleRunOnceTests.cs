using AwesomeAssertions;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
[Trait("History", "SingleRunOnce")]
public sealed class SingleRunOnceTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan ServingBound = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan RunBound = TimeSpan.FromSeconds(30);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Fact]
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
            held.Journal.Runs.Should().ContainSingle("every other trigger, on every host, is skipped while the run holds the budget");
            wave.IsCompleted.Should().BeTrue("every trigger of the second wave was decided, and each was a skip");
            factory.Mutexes.Of(held.BudgetKey).Should().ContainSingle("one host acquired the budget, and no host acquired it twice");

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
}
