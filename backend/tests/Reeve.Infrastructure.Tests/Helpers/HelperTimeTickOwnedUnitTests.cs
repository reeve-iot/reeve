using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperTimeTickOwnedUnitTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 5, 21, 22, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Tick_enqueues_every_helper_depending_on_a_now_key()
    {
        var registry = new HelperGraphTestState();
        var hourly = Guid.NewGuid();
        var daily = Guid.NewGuid();
        registry.SetDependencies(hourly, Keys("now:hour"));
        registry.SetDependencies(daily, Keys("now:dayofweek", "helper:vacation_mode"));

        var queue = new CapturingQueue();
        var unit = Build(registry, queue);

        await unit.RunTickAsync(CancellationToken.None);

        queue.EnqueuedRequests.Select(r => r.HelperId).Should().BeEquivalentTo([hourly, daily]);
        queue.EnqueuedRequests.Should().NotBeEmpty().And.OnlyContain(r => r.TriggerSource == HelperTriggerSource.Time);
    }

    [Fact]
    public async Task Tick_ignores_helpers_with_no_now_dependency()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), Keys("device:kitchen:temperature"));
        registry.SetDependencies(Guid.NewGuid(), Keys("helper:party_counter"));

        var queue = new CapturingQueue();
        var unit = Build(registry, queue);

        await unit.RunTickAsync(CancellationToken.None);

        queue.EnqueuedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Tick_does_not_match_a_key_that_merely_starts_with_now()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), Keys("nowcast"));
        registry.SetDependencies(Guid.NewGuid(), Keys("nowhere:value"));
        registry.SetDependencies(Guid.NewGuid(), Keys("device:now:temperature"));

        var queue = new CapturingQueue();
        var unit = Build(registry, queue);

        await unit.RunTickAsync(CancellationToken.None);

        queue.EnqueuedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Tick_stamps_the_request_with_the_injected_clock()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), Keys("now:minute"));

        var queue = new CapturingQueue();
        var unit = Build(registry, queue);

        await unit.RunTickAsync(CancellationToken.None);

        queue.EnqueuedRequests.Should().ContainSingle()
            .Which.EnqueuedAtUtc.Should().Be(_clock.UtcNow);
    }

    [Fact]
    public async Task A_tick_runs_one_action_for_all_clock_dependents()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), Keys("now:hour"));
        registry.SetDependencies(Guid.NewGuid(), Keys("now:minute"));
        var queue = new CapturingQueue();
        var unit = Build(registry, queue);

        await unit.RunTickAsync(CancellationToken.None);

        registry.Runner.Calls.Should().Be(1);
        queue.EnqueuedRequests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_tick_enqueues_nothing_when_the_pin_is_refused()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), Keys("now:hour"));
        registry.RefusePins = true;
        var queue = new CapturingQueue();
        var unit = Build(registry, queue);

        await unit.RunTickAsync(CancellationToken.None);

        queue.EnqueuedRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_non_positive_interval_starts_no_loop()
    {
        var registry = new HelperGraphTestState();
        registry.SetDependencies(Guid.NewGuid(), Keys("now:minute"));
        var queue = new CapturingQueue();
        var unit = new HelperTimeTickOwnedUnit(
            registry.View,
            registry.Runner,
            queue,
            _clock,
            Options.Create(new HelpersOptions { TimeTickIntervalSeconds = 0 }),
            NullLogger<HelperTimeTickOwnedUnit>.Instance);

        await unit.StartAsync(CancellationToken.None);
        await unit.StopAsync(CancellationToken.None);

        queue.EnqueuedRequests.Should().BeEmpty();
    }

    private sealed class CapturingQueue : IHelperEvaluationQueue
    {
        public List<HelperEvaluationRequest> EnqueuedRequests { get; } = [];

        public int Count => EnqueuedRequests.Count;

        public void Enqueue(HelperEvaluationRequest request) => EnqueuedRequests.Add(request);

        public ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException("The tick tests never drain the queue.");
    }

    private static IReadOnlySet<string> Keys(params string[] keys) =>
        new HashSet<string>(keys, StringComparer.Ordinal);

    private HelperTimeTickOwnedUnit Build(HelperGraphTestState registry, CapturingQueue queue) =>
        new(
            registry.View,
            registry.Runner,
            queue,
            _clock,
            Options.Create(new HelpersOptions()),
            NullLogger<HelperTimeTickOwnedUnit>.Instance);
}
