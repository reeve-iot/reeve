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
    public void Every_helper_that_reads_the_time_is_evaluated_at_the_time_of_the_clock()
    {
        var hourly = Helper("now:hour");
        var daily = Helper("now:dayofweek", "helper:vacation_mode");

        Clock().EnqueueClockDependents().Should().BeTrue();

        _queue.Requests.Should().BeEquivalentTo(
        [
            new HelperEvaluationRequest(hourly, HelperTriggerSource.Time, _time.GetUtcNow()),
            new HelperEvaluationRequest(daily, HelperTriggerSource.Time, _time.GetUtcNow()),
        ]);
    }

    [Theory]
    [InlineData("device:kitchen:temperature")]
    [InlineData("helper:party_counter")]
    [InlineData("nowcast")]
    [InlineData("nowhere:value")]
    [InlineData("device:now:temperature")]
    public void A_helper_that_does_not_read_the_time_is_left_alone(string key)
    {
        Helper(key);

        Clock().EnqueueClockDependents();

        _queue.Requests.Should().BeEmpty();
    }

    [Fact]
    public void Every_helper_with_a_dependency_is_evaluated_when_all_are_asked_for()
    {
        var onDevice = Helper("device:kitchen:temperature");
        var onTime = Helper("now:minute");

        Clock().EnqueueAllWithDependencies().Should().BeTrue();

        _queue.Requests.Select(request => request.HelperId).Should().BeEquivalentTo([onDevice, onTime]);
    }

    [Fact]
    public void Helpers_that_are_not_loaded_are_reported_as_not_asked_for()
    {
        Clock().EnqueueClockDependents().Should().BeFalse();
        Clock().EnqueueAllWithDependencies().Should().BeFalse();

        _queue.Requests.Should().BeEmpty();
    }

    private Guid Helper(params string[] keys)
    {
        var id = Guid.NewGuid();
        _helpers.SetDependencies(id, keys);
        return id;
    }

    private HelperClock Clock() => new(_helpers.Graphs, _queue, Options.Create(new HelpersOptions()), _time);

    private sealed class CapturingQueue : IHelperEvaluationQueue
    {
        public List<HelperEvaluationRequest> Requests { get; } = [];

        public int Count => Requests.Count;

        public void Enqueue(HelperEvaluationRequest request) => Requests.Add(request);

        public ValueTask<HelperEvaluationRequest> DequeueAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
