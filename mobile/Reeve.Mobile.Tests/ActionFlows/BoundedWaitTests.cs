using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Mobile.Core.Services.ActionFlows;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public sealed class BoundedWaitTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private readonly FakeTimeProvider clock = new();

    [Fact]
    public async Task A_task_that_answers_in_time_returns_its_result()
    {
        var source = new TaskCompletionSource<int>();
        var wait = BoundedWait.AwaitAsync(source.Task, Bound, clock, CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(5));
        source.SetResult(7);

        (await wait).Should().Be(7);
    }

    [Fact]
    public async Task A_task_that_never_answers_times_out_after_the_bound_and_not_before()
    {
        var wait = BoundedWait.AwaitAsync(new TaskCompletionSource<int>().Task, Bound, clock, CancellationToken.None);

        clock.Advance(Bound - TimeSpan.FromSeconds(1));
        wait.IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        await FluentActions.Awaiting(() => wait).Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task Leaving_ends_the_wait_as_a_cancellation_not_a_timeout()
    {
        using var cts = new CancellationTokenSource();
        var wait = BoundedWait.AwaitAsync(new TaskCompletionSource<int>().Task, Bound, clock, cts.Token);

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => wait).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_task_that_faults_surfaces_its_exception()
    {
        var wait = BoundedWait.AwaitAsync(Task.FromException<int>(new InvalidOperationException("boom")), Bound, clock, CancellationToken.None);

        await FluentActions.Awaiting(() => wait).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_task_with_no_result_that_never_completes_times_out_too()
    {
        var wait = BoundedWait.AwaitAsync((Task)new TaskCompletionSource().Task, Bound, clock, CancellationToken.None);

        clock.Advance(Bound);

        await FluentActions.Awaiting(() => wait).Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task A_query_that_never_answers_ends_in_the_try_again_outcome_once_the_bound_passes()
    {
        var registered = new SemaphoreSlim(0);
        Task<ThreadCredentialsResult> Ask(CancellationToken ct) => AskAsync(registered, ct);
        var credentials = new FakeThreadCredentialsBoundary { GetAllActiveHandler = Ask, GetPreferredHandler = Ask };
        var request = new ClientValueRequest(
            ThreadDatasetFulfiller.ThreadKind,
            "Use this phone's network",
            new Dictionary<string, string> { [ThreadDatasetFulfiller.ExtendedPanIdsHint] = "DEAD00BEEF00CAFE" });

        var outcome = new ThreadDatasetFulfiller(credentials).FulfilAsync(request, new ScriptedChooser(), CancellationToken.None);

        for (var i = 0; i < 2; i++)
        {
            (await registered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
            clock.Advance(Bound);
        }

        (await outcome.WaitAsync(TimeSpan.FromSeconds(10))).Kind.Should().Be(ClientValueOutcomeKind.Unavailable);
        credentials.GetPreferredCallCount.Should().Be(1);
    }

    private async Task<ThreadCredentialsResult> AskAsync(SemaphoreSlim registered, CancellationToken ct)
    {
        var wait = BoundedWait.AwaitAsync(new TaskCompletionSource<int>().Task, Bound, clock, ct);
        registered.Release();
        try
        {
            await wait;
            return ThreadCredentialsResult.Ok([]);
        }
        catch (TimeoutException)
        {
            return ThreadCredentialsResult.Failed;
        }
    }
}
