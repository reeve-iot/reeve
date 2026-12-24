using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class HelperEvaluationGrainTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider time = new(TimeProvider.System.GetUtcNow());
    private readonly ScriptedEvaluator evaluator = new();
    private readonly Guid helper = Guid.NewGuid();

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup { Services = Compose, Clock = time });

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Requests_of_two_replicas_during_a_pass_share_one_pass_after_it()
    {
        await RequestAsync(cluster.Silos[0], helper);
        var first = await evaluator.NextAsync();

        await RequestAsync(cluster.Silos[0], helper);
        await RequestAsync(cluster.Silos[1], helper);
        evaluator.TryNext(out _).Should().BeFalse("the helper is being evaluated");
        first.End.SetResult(TimeSpan.Zero);

        var second = await evaluator.NextAsync();
        second.Helper.Should().Be(helper);
        second.End.SetResult(TimeSpan.Zero);
        await RequestAsync(cluster.Silos[1], helper);
        (await evaluator.NextAsync()).End.SetResult(TimeSpan.Zero);
        evaluator.TryNext(out _).Should().BeFalse("every request is answered");
    }

    [Fact]
    public async Task Requests_within_the_debounce_share_one_pass_at_its_end()
    {
        await EvaluateAsync(Debounce);

        await RequestAsync(cluster.Silos[0], helper);
        await RequestAsync(cluster.Silos[1], helper);
        time.Advance(Debounce - TimeSpan.FromSeconds(1));
        await RequestAsync(cluster.Silos[1], helper);
        evaluator.TryNext(out _).Should().BeFalse("the debounce has not passed");

        time.Advance(TimeSpan.FromSeconds(1));

        (await evaluator.NextAsync()).End.SetResult(Debounce);
        time.Advance(Debounce);
        await RequestAsync(cluster.Silos[0], helper);
        (await evaluator.NextAsync()).End.SetResult(Debounce);
        evaluator.TryNext(out _).Should().BeFalse("the requests of one window share one pass");
    }

    [Fact]
    public async Task A_failed_pass_does_not_lose_the_request_made_during_it()
    {
        await RequestAsync(cluster.Silos[0], helper);
        var failing = await evaluator.NextAsync();
        await RequestAsync(cluster.Silos[1], helper);

        failing.End.SetException(new InvalidOperationException("the database is gone"));

        (await evaluator.NextAsync()).End.SetResult(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_helper_being_evaluated_does_not_hold_up_another()
    {
        await RequestAsync(cluster.Silos[0], helper);
        var held = await evaluator.NextAsync();
        var other = Guid.NewGuid();

        await RequestAsync(cluster.Silos[0], other);

        var second = await evaluator.NextAsync();
        second.Helper.Should().Be(other);
        second.End.SetResult(TimeSpan.Zero);
        held.End.SetResult(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_replica_that_stops_cancels_its_pass_and_the_next_request_is_evaluated_on_another()
    {
        await RequestAsync(cluster.Silos[0], helper);
        var held = await evaluator.NextAsync();

        await cluster.StopAsync(cluster.Silos[0]);

        held.Cancelled.IsCancellationRequested.Should().BeTrue();
        await RequestAsync(cluster.Silos[0], helper);
        (await evaluator.NextAsync()).End.SetResult(TimeSpan.Zero);
    }

    private async Task EvaluateAsync(TimeSpan debounce)
    {
        await RequestAsync(cluster.Silos[0], helper);
        (await evaluator.NextAsync()).End.SetResult(debounce);
    }

    private static Task RequestAsync(ClusterSilo silo, Guid helperId) =>
        silo.Grains.GetGrain<IHelperEvaluationGrain>(helperId).InputsChangedAsync();

    private void Compose(IServiceCollection services)
    {
        services.AddSingleton<IHelperEvaluator>(evaluator);
        services.AddBackendSiloService<IHelperEvaluator>();
    }

    private sealed record Pass(Guid Helper, TaskCompletionSource<TimeSpan> End, CancellationToken Cancelled);

    private sealed class ScriptedEvaluator : IHelperEvaluator
    {
        private readonly Channel<Pass> passes = Channel.CreateUnbounded<Pass>();

        public async Task<TimeSpan> EvaluateAsync(Guid helperId, CancellationToken cancellationToken)
        {
            var pass = new Pass(helperId, new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously), cancellationToken);
            await passes.Writer.WriteAsync(pass, CancellationToken.None);
            return await pass.End.Task.WaitAsync(cancellationToken);
        }

        public async Task<Pass> NextAsync() => await passes.Reader.ReadAsync().AsTask().WaitAsync(Generous);

        public bool TryNext(out Pass? pass) => passes.Reader.TryRead(out pass);
    }
}
