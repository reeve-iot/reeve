using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolRuntimeReaderTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private readonly FakeTimeProvider time = new();
    private readonly IPoolSupervisors supervisors = Substitute.For<IPoolSupervisors>();
    private readonly IPoolActivations activations = Substitute.For<IPoolActivations>();
    private readonly IPoolClientRoster roster = Substitute.For<IPoolClientRoster>();
    private readonly PoolObserved observed = new(1, "1.0.0", [], new ObservationStamp(Guid.NewGuid(), 1, 1));
    private readonly Dictionary<Guid, IReadOnlyList<SiloAddress>> placed = [];

    public PoolRuntimeReaderTests()
    {
        roster.Connected().Returns([new ConnectedPool("edge", Substitute.For<IClusterClient>())]);
        supervisors.ObserveAsync(default!, default).ReturnsForAnyArgs(observed);
        activations.ReadAsync(default!, default!, default).ReturnsForAnyArgs(placed);
    }

    [Fact]
    public async Task A_connected_pool_that_answers_gives_its_states_and_its_placement()
    {
        var runtime = await ReadAsync();

        runtime.Observed.Should().BeSameAs(observed);
        runtime.Activations.Should().BeSameAs(placed);
    }

    [Fact]
    public async Task A_pool_that_is_not_connected_is_not_asked()
    {
        roster.Connected().Returns([]);

        var runtime = await ReadAsync();

        runtime.Should().Be(PoolRuntime.Unread);
        await supervisors.DidNotReceiveWithAnyArgs().ObserveAsync(default!, default);
    }

    [Fact]
    public async Task A_failed_placement_call_leaves_the_states()
    {
        activations.ReadAsync(default!, default!, default).ReturnsForAnyArgs(
            Task.FromException<IReadOnlyDictionary<Guid, IReadOnlyList<SiloAddress>>>(new TimeoutException()));

        var runtime = await ReadAsync();

        runtime.Observed.Should().BeSameAs(observed);
        runtime.Activations.Should().BeNull();
    }

    [Fact]
    public async Task A_supervisor_that_does_not_answer_within_the_deadline_leaves_the_placement()
    {
        var never = new TaskCompletionSource<PoolObserved>(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisors.ObserveAsync(default!, default).ReturnsForAnyArgs(never.Task);

        var reading = ReadAsync();
        reading.IsCompleted.Should().BeFalse();
        time.Advance(PoolRuntimeReader.Deadline);
        var runtime = await reading.WaitAsync(HangGuard);

        runtime.Observed.Should().BeNull();
        runtime.Activations.Should().BeSameAs(placed);
    }

    [Fact]
    public async Task A_caller_that_gives_up_is_not_answered_with_a_partial_reading()
    {
        var never = new TaskCompletionSource<PoolObserved>(TaskCreationOptions.RunContinuationsAsynchronously);
        supervisors.ObserveAsync(default!, default).ReturnsForAnyArgs(never.Task);
        using var caller = new CancellationTokenSource();

        var reading = Reader().ReadAsync("edge", [], caller.Token);
        await caller.CancelAsync();

        await FluentActions.Awaiting(() => reading.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
    }

    private Task<PoolRuntime> ReadAsync() => Reader().ReadAsync("edge", [], CancellationToken.None);

    private PoolRuntimeReader Reader() =>
        new(() => roster, () => supervisors, activations, time, NullLogger<PoolRuntimeReader>.Instance);
}
