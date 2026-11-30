using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginDev.TestSupport;
using StackExchange.Redis;

namespace Reeve.PluginDev.IntegrationTests;

[Collection("ObserveRedis")]
public sealed class ObserveReplayTests(ObserveRedisFixture redis) : IDisposable
{
    private readonly ObserveReplayHarness replay = new();

    public void Dispose() => replay.Dispose();

    [Fact]
    public async Task An_observer_that_applies_what_its_ingestor_applies_passes()
    {
        var (exitCode, output) = await ReplayAsync("PluginWithObserver", Frames(("s1", 7), ("s2", 3), ("s1", 9)));

        exitCode.Should().Be(0, "an honest observer is the one thing the kit must not refuse");
        output.Should().Contain("PASS");
        output.Should().Contain("frames replayed  : 3");
        output.Should().Contain("observations     : 3");
    }

    [Fact]
    public async Task A_frame_kind_the_plugin_does_not_replicate_never_leaves_the_owner()
    {
        var frames = Frames(("s1", 7), ("s2", 3))
            + """{"kind":"health","messageId":"m3","receivedAtMs":1726531200003,"payload":{"ok":true}}""" + "\n";

        var (exitCode, output) = await ReplayAsync("PluginWithObserver", frames);

        exitCode.Should().Be(0);
        output.Should().Contain("frames replayed  : 3");
        output.Should().Contain("replicated       : 2");
        output.Should().Contain("observations     : 2");
    }

    [Fact]
    public async Task An_observer_that_raises_a_device_event_is_refused_and_the_member_is_named()
    {
        var (exitCode, output) = await ReplayAsync("PluginWithObserverEffectful", Frames(("s1", 7)));

        exitCode.Should().Be(3, "3 is the tool's contract-violation code");
        output.Should().Contain("IDeviceEventSink.DeviceStateChangedAsync");
    }

    [Fact]
    public async Task An_observer_that_applies_state_differently_is_refused_and_the_path_is_named()
    {
        var (exitCode, output) = await ReplayAsync("PluginWithObserverDrifting", Frames(("s1", 7), ("s1", 9)));

        exitCode.Should().Be(3, "3 is the tool's contract-violation code");
        output.Should().Contain("$.sensors.s1");
    }

    [Fact]
    public async Task An_ingestor_that_throws_on_one_frame_does_not_stop_the_run_short_of_a_verdict()
    {
        var (exitCode, output) = await ReplayAsync("PluginWithObserverFaulting", Frames(("s1", 7), ("fault", 3), ("s2", 9)),
            "--timeout-seconds", "10");

        output.Should().Contain("observations     : 3");
        output.Should().Contain("verdict").And.NotContain("did not receive");
        exitCode.Should().Be(3, "the owner never applied the frame the follower did, and the kit must say so");
        output.Should().Contain("the follower's state differs from the owner's");
    }

    [Fact]
    public async Task A_plugin_whose_checkpoint_never_changes_is_refused()
    {
        var (exitCode, output) = await ReplayAsync("PluginWithObserverConstantCheckpoint", Frames(("s1", 7), ("s2", 3)));

        exitCode.Should().Be(3, "a constant compares equal to itself on every run, so it proves nothing");
        output.Should().Contain("checkpoint");
        output.Should().NotContain("PASS");
    }

    [Fact]
    public async Task An_observer_that_never_finishes_applying_is_a_contract_violation_not_an_unhandled_failure()
    {
        var (exitCode, output) = await ReplayAsync("PluginWithObserverSlow", Frames(("s1", 7)), "--timeout-seconds", "3");

        exitCode.Should().Be(3, "3 is the tool's contract-violation code, and this is the violation the verb exists to report");
        output.Should().Contain("3 seconds");
    }

    [Fact]
    public async Task A_redis_that_already_holds_observation_state_is_refused_until_the_operator_says_so()
    {
        var squatter = ObservationKeys.Stream(Guid.NewGuid());
        using var connection = await ConnectionMultiplexer.ConnectAsync(redis.Endpoint);
        await connection.GetDatabase().StringSetAsync(squatter, "someone else's instance");
        try
        {
            var (refused, output) = await ReplayAsync("PluginWithObserver", Frames(("s1", 7)));
            refused.Should().Be(2, "the kit writes and then deletes observation keys, so a live Redis is not its to chew on");
            output.Should().Contain("--allow-shared-redis");

            var (allowed, _) = await ReplayAsync("PluginWithObserver", Frames(("s1", 7)), "--allow-shared-redis");
            allowed.Should().Be(0, "the refusal is a default, and an operator who means it may still run");
        }
        finally
        {
            await connection.GetDatabase().KeyDeleteAsync(squatter);
        }
    }

    private static string Frames(params (string Sensor, int Value)[] readings) => ObserveReplayHarness.Frames(readings);

    private Task<(int ExitCode, string Output)> ReplayAsync(string fixtureProject, string frames, params string[] extra) =>
        replay.ReplayAsync(fixtureProject, frames, redis.Endpoint, extra);
}
