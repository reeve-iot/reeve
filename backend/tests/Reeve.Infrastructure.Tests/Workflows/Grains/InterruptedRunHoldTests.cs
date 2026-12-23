using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class InterruptedRunHoldTests : IDisposable
{
    private static readonly DateTimeOffset Started = DateTimeOffset.Parse("2026-09-10T07:00:00Z");
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider time = new(Started);
    private readonly IBackendReplicas replicas = Substitute.For<IBackendReplicas>();
    private readonly IEnabledPlugins plugins = Substitute.For<IEnabledPlugins>();
    private readonly ServiceProvider services;
    private readonly InterruptedRunHold hold;

    public InterruptedRunHoldTests()
    {
        var self = new ReplicaInfo("only", "build", "address", Started);
        replicas.Self.Returns(self);
        replicas.Active.Returns([self]);
        services = new ServiceCollection().AddScoped(_ => plugins).BuildServiceProvider();
        hold = HoldOver(time);
    }

    private InterruptedRunHold HoldOver(TimeProvider runClock) => new(
        replicas, services.GetRequiredService<IServiceScopeFactory>(), runClock, time, NullLogger<InterruptedRunHold>.Instance);

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task A_run_started_after_the_replica_does_not_wait()
    {
        var waiting = hold.WaitAsync(Started, CancellationToken.None);

        waiting.IsCompletedSuccessfully.Should().BeTrue();
        await plugins.DidNotReceiveWithAnyArgs().AreReadyAsync(default, default);
    }

    [Fact]
    public async Task A_run_started_after_the_replica_does_not_wait_on_a_run_clock_that_is_behind_the_replica_clock()
    {
        var runClock = new FakeTimeProvider(Started.AddDays(-200));

        var waiting = HoldOver(runClock).WaitAsync(runClock.GetUtcNow(), CancellationToken.None);

        waiting.IsCompletedSuccessfully.Should().BeTrue();
        await plugins.DidNotReceiveWithAnyArgs().AreReadyAsync(default, default);
    }

    [Fact]
    public async Task A_run_from_before_the_replica_waits_until_the_plugins_are_ready_and_later_runs_do_not_wait()
    {
        var ready = false;
        plugins.AreReadyAsync(true, Arg.Any<CancellationToken>()).Returns(_ => ready);

        var waiting = hold.WaitAsync(Started.AddSeconds(-1), CancellationToken.None).AsTask();
        time.Advance(TimeSpan.FromSeconds(1));
        waiting.IsCompleted.Should().BeFalse();
        ready = true;
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(1));

        hold.WaitAsync(Started.AddSeconds(-1), CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(-600, false)]
    public async Task The_wait_includes_the_adapters_only_when_no_backend_ran_before_the_restart(int otherStartedSeconds, bool withAdapters)
    {
        var other = new ReplicaInfo("other", "build", "address", Started.AddSeconds(otherStartedSeconds));
        var self = replicas.Self;
        replicas.Active.Returns([self, other]);
        plugins.AreReadyAsync(default, default).ReturnsForAnyArgs(true);

        await hold.WaitAsync(Started.AddSeconds(-1), CancellationToken.None).AsTask().WaitAsync(Patience);

        await plugins.Received(1).AreReadyAsync(withAdapters, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_run_is_released_two_minutes_after_the_replica_started_although_the_plugins_are_not_ready()
    {
        var waiting = hold.WaitAsync(Started.AddMinutes(-5), CancellationToken.None).AsTask();
        waiting.IsCompleted.Should().BeFalse();

        await AdvanceUntilAsync(waiting, PluginStartWait.Longest);

        time.GetUtcNow().Should().BeOnOrAfter(Started + PluginStartWait.Longest);
    }

    [Fact]
    public async Task A_question_that_fails_is_asked_again()
    {
        plugins.AreReadyAsync(default, default).ReturnsForAnyArgs(
            _ => Task.FromException<bool>(new InvalidOperationException("the configuration is away")),
            _ => Task.FromResult(true));

        var waiting = hold.WaitAsync(Started.AddSeconds(-1), CancellationToken.None).AsTask();
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(1));

        await plugins.ReceivedWithAnyArgs(2).AreReadyAsync(default, default);
    }

    [Fact]
    public async Task A_cancelled_wait_ends()
    {
        using var cancel = new CancellationTokenSource();
        var waiting = hold.WaitAsync(Started.AddSeconds(-1), cancel.Token).AsTask();

        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => waiting.WaitAsync(Patience)).Should().ThrowAsync<OperationCanceledException>();
    }

    private async Task AdvanceUntilAsync(Task waiting, TimeSpan step)
    {
        for (var steps = 0; steps < 10 && !waiting.IsCompleted; steps++)
            time.Advance(step);
        await waiting.WaitAsync(Patience);
    }
}
