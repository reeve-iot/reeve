using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Tests.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Clock;

public sealed class HelperClockTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 5, 21, 22, 0, 0, TimeSpan.Zero));
    private readonly HelperGraphTestState _helpers = new();
    private readonly CapturingQueue _queue = new();

    [Fact]
    public async Task Every_helper_that_reads_the_time_is_evaluated_at_the_time_of_the_clock_in_one_action()
    {
        var hourly = Helper("now:hour");
        var daily = Helper("now:dayofweek", "helper:vacation_mode");

        (await Clock().EnqueueClockDependentsAsync(CancellationToken.None)).Should().BeTrue();

        _queue.Requests.Should().BeEquivalentTo(
        [
            new HelperEvaluationRequest(hourly, HelperTriggerSource.Time, _time.GetUtcNow()),
            new HelperEvaluationRequest(daily, HelperTriggerSource.Time, _time.GetUtcNow()),
        ]);
        _helpers.Runner.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("device:kitchen:temperature")]
    [InlineData("helper:party_counter")]
    [InlineData("nowcast")]
    [InlineData("nowhere:value")]
    [InlineData("device:now:temperature")]
    public async Task A_helper_that_does_not_read_the_time_is_left_alone(string key)
    {
        Helper(key);

        await Clock().EnqueueClockDependentsAsync(CancellationToken.None);

        _queue.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_helper_with_a_dependency_is_evaluated_when_all_are_asked_for()
    {
        var onDevice = Helper("device:kitchen:temperature");
        var onTime = Helper("now:minute");

        (await Clock().EnqueueAllWithDependenciesAsync(CancellationToken.None)).Should().BeTrue();

        _queue.Requests.Select(request => request.HelperId).Should().BeEquivalentTo([onDevice, onTime]);
    }

    [Fact]
    public async Task Helpers_that_are_not_loaded_are_reported_as_not_asked_for()
    {
        Helper("now:hour");
        _helpers.RefusePins = true;

        (await Clock().EnqueueClockDependentsAsync(CancellationToken.None)).Should().BeFalse();
        (await Clock().EnqueueAllWithDependenciesAsync(CancellationToken.None)).Should().BeFalse();

        _queue.Requests.Should().BeEmpty();
    }

    private Guid Helper(params string[] keys)
    {
        var id = Guid.NewGuid();
        _helpers.SetDependencies(id, keys);
        return id;
    }

    private HelperClock Clock() => new(_helpers.View, _helpers.Runner, _queue, Options.Create(new HelpersOptions()), _time);

    private sealed class CapturingQueue : IHelperEvaluationQueue
    {
        public List<HelperEvaluationRequest> Requests { get; } = [];

        public int Count => Requests.Count;

        public void Enqueue(HelperEvaluationRequest request) => Requests.Add(request);

        public ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
