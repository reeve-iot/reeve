using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster.Singletons;

public sealed class HomeSingletonStarterTests : IAsyncDisposable
{
    private readonly FakeTimeProvider time = new();
    private readonly FakeBackendReplicas replicas = new();
    private readonly BackendClusterGate gate = new();
    private readonly CountedSingleton first = new();
    private readonly CountedSingleton second = new();
    private readonly HomeSingletonStarter starter;

    public HomeSingletonStarterTests() =>
        starter = new HomeSingletonStarter(
            [new HomeSingleton("first", _ => first), new HomeSingleton("second", _ => second)],
            gate,
            replicas,
            time,
            NullLogger<HomeSingletonStarter>.Instance);

    public async ValueTask DisposeAsync()
    {
        await starter.StopAsync(CancellationToken.None);
        starter.Dispose();
    }

    [Fact]
    public async Task Every_registered_singleton_is_started_when_the_replica_starts()
    {
        await StartAsync();

        await Spin.UntilAsync(() => first.Calls == 1 && second.Calls == 1);
    }

    [Fact]
    public async Task Every_singleton_is_started_again_when_the_active_replicas_change()
    {
        await StartAsync();
        await Spin.UntilAsync(() => first.Calls == 1 && second.Calls == 1);

        ChangeReplicas();

        await Spin.UntilAsync(() => first.Calls == 2 && second.Calls == 2);
    }

    [Fact]
    public async Task Changes_that_arrive_while_the_singletons_are_being_started_lead_to_one_more_pass()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Answer = () => held.Task;
        await StartAsync();
        await Spin.UntilAsync(() => first.Calls == 1 && second.Calls == 1);

        ChangeReplicas();
        ChangeReplicas();
        first.Calls.Should().Be(1);
        first.Answer = () => Task.CompletedTask;
        held.SetResult();

        await Spin.UntilAsync(() => first.Calls == 2 && second.Calls == 2);
        ChangeReplicas();
        await Spin.UntilAsync(() => first.Calls == 3 && second.Calls == 3);
    }

    [Fact]
    public async Task A_singleton_that_could_not_be_reached_is_tried_again_until_it_answers_and_the_others_are_left_alone()
    {
        first.Answer = () => first.Calls < 3
            ? Task.FromException(new InvalidOperationException("the database is away"))
            : Task.CompletedTask;
        await StartAsync();
        await Spin.UntilAsync(() => first.Calls == 1 && second.Calls == 1);

        await Spin.UntilAsync(() =>
        {
            time.Advance(HomeSingletonStarter.RetryDelay);
            return first.Calls == 3;
        });

        second.Calls.Should().Be(1);
        ChangeReplicas();
        await Spin.UntilAsync(() => second.Calls == 2);
        first.Calls.Should().Be(4);
    }

    [Fact]
    public async Task A_change_of_the_replicas_starts_an_unreachable_singleton_without_waiting_for_the_delay()
    {
        first.Answer = () => first.Calls < 2
            ? Task.FromException(new InvalidOperationException("its silo is gone"))
            : Task.CompletedTask;
        await StartAsync();
        await Spin.UntilAsync(() => first.Calls == 1 && second.Calls == 1);

        ChangeReplicas();

        await Spin.UntilAsync(() => first.Calls == 2 && second.Calls == 2);
    }

    [Fact]
    public async Task A_stop_does_not_wait_for_a_singleton_that_does_not_answer()
    {
        first.Answer = () => new TaskCompletionSource().Task;
        await StartAsync();
        await Spin.UntilAsync(() => first.Calls == 1);

        await starter.StopAsync(CancellationToken.None);

        starter.ExecuteTask!.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task A_replica_without_a_silo_starts_no_singleton_and_runs_on()
    {
        await starter.StartAsync(CancellationToken.None);

        await starter.ExecuteTask!;

        first.Calls.Should().Be(0);
    }

    [Fact]
    public async Task One_starter_serves_all_registered_singletons_and_finds_each_under_the_key_zero()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IBackendReplicas>(replicas);
        services.AddSingleton<IBackendCluster>(gate);
        services.AddHomeSingleton<IFirstSingleton>();
        services.AddHomeSingleton<ISecondSingleton>();
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IFirstSingleton>(0).Returns(first);
        grains.GetGrain<ISecondSingleton>(0).Returns(second);
        gate.Open(grains);
        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().Should().ContainSingle().Which;

        await hosted.StartAsync(CancellationToken.None);

        await Spin.UntilAsync(() => first.Calls == 1 && second.Calls == 1);
        await hosted.StopAsync(CancellationToken.None);
    }

    private Task StartAsync()
    {
        gate.Open(Substitute.For<IGrainFactory>());
        return starter.StartAsync(CancellationToken.None);
    }

    private void ChangeReplicas() => replicas.Active = [replicas.Self];

    public interface IFirstSingleton : IHomeSingletonGrain;

    public interface ISecondSingleton : IHomeSingletonGrain;

    private sealed class CountedSingleton : IFirstSingleton, ISecondSingleton
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public Func<Task> Answer { get; set; } = () => Task.CompletedTask;

        public Task EnsureRunning()
        {
            Interlocked.Increment(ref calls);
            return Answer();
        }

        public Task<IReadOnlyList<HomeSingletonWork>> Report() => throw new NotSupportedException();

        public Task ReceiveReminder(string reminderName, Orleans.Runtime.TickStatus status) => throw new NotSupportedException();
    }
}
