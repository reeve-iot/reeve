using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginObservation;

namespace Reeve.PluginDev.Tests;

public sealed class ObserveRecordingConsumerTests
{
    [Fact]
    public async Task An_observation_is_counted_only_after_the_plugin_has_applied_it()
    {
        var seen = -1;
        ObserveRecordingConsumer? recorder = null;
        recorder = new ObserveRecordingConsumer(new Probe(_ =>
        {
            seen = recorder!.Observations;
            return ValueTask.CompletedTask;
        }));

        await recorder.ObserveAsync(Observation(), CancellationToken.None);

        seen.Should().Be(0, "inside the plugin's own call the observation has not been applied yet");
        recorder.Observations.Should().Be(1);
        recorder.Delivered.Should().Be(1);
    }

    [Fact]
    public async Task An_observer_that_throws_is_delivered_but_never_counted_as_applied()
    {
        var recorder = new ObserveRecordingConsumer(new Probe(_ => throw new InvalidOperationException("boom")));

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await recorder.ObserveAsync(Observation(), CancellationToken.None));

        recorder.Observations.Should().Be(0, "a frame the observer threw on left no state behind");
        recorder.Failed.Should().Be(1);
        recorder.Delivered.Should().Be(1);
    }

    private static AdapterObservation Observation() =>
        new(new WorkloadInstanceRef(Guid.NewGuid(), "w"), Guid.NewGuid(), 1, "sensorReading", "{}", "m1",
            DateTimeOffset.UnixEpoch);

    private sealed class Probe(Func<AdapterObservation, ValueTask> observe) : IAdapterObservationConsumer
    {
        public IReadOnlySet<string> ObservedDataKinds { get; } = new HashSet<string>(StringComparer.Ordinal) { "sensorReading" };

        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => observe(observation);

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) => ValueTask.CompletedTask;
    }
}

public sealed class ObserveCheckpointTests
{
    private const string Before = """{"applied":0,"sensors":{}}""";
    private const string After = """{"applied":1,"sensors":{"s1":7}}""";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{ not json")]
    public void An_owner_with_nothing_to_compare_is_refused(string? owner)
    {
        ObserveCheckpoints.Problem(Before, owner, After).Should().NotBeNull().And.Subject.As<string>()
            .Should().Contain("owner");
    }

    [Fact]
    public void An_owner_checkpoint_that_did_not_move_is_refused()
    {
        ObserveCheckpoints.Problem(Before, Before, Before).Should().Contain("same before and after");
    }

    [Fact]
    public void Formatting_alone_does_not_count_as_the_owner_moving()
    {
        ObserveCheckpoints.Problem(Before, """{ "sensors": {}, "applied": 0 }""", After)
            .Should().Contain("same before and after");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("{}")]
    public void A_follower_with_no_state_is_a_failure_rather_than_a_match(string? follower)
    {
        ObserveCheckpoints.Problem(Before, After, follower).Should().Contain("follower");
    }

    [Fact]
    public void An_owner_that_moved_and_a_follower_that_has_state_is_left_to_the_differ()
    {
        ObserveCheckpoints.Problem(Before, After, After).Should().BeNull();
        ObserveCheckpoints.Problem(null, After, After).Should().BeNull();
    }
}
