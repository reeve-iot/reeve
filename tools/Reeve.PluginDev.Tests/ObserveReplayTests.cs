using AwesomeAssertions;
using Reeve.PluginDev.TestSupport;

namespace Reeve.PluginDev.Tests;

public sealed class ObserveReplayTests : IDisposable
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
        output.Should().Contain("verdict").And.NotContain("did not apply");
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
        var (exitCode, output) = await ReplayAsync("PluginWithObserverSlow", Frames(("s1", 7)), "--timeout-seconds", "1");

        exitCode.Should().Be(3, "3 is the tool's contract-violation code, and this is the violation the verb exists to report");
        output.Should().Contain("1 seconds");
    }

    private const string StateFrame =
        """{"kind":"state","messageId":"st1","receivedAtMs":1726531200010,"payload":{"externalId":"s9","telemetry":{"value":5}}}""";

    [Fact]
    public async Task A_state_frame_reaches_the_owner_through_the_telemetry_ingestor_and_an_agreeing_observer_passes()
    {
        var frames = Frames(("s1", 7)) + StateFrame + "\n";

        var (exitCode, output) = await ReplayAsync("PluginWithObserver", frames);

        exitCode.Should().Be(0, "the data-frame ingestor ignores state, as the host's routing never gives it one");
        output.Should().Contain("replicated       : 2");
        output.Should().Contain("PASS");
    }

    [Fact]
    public async Task A_state_frame_the_observer_applies_differently_from_the_telemetry_ingestor_is_refused()
    {
        var (exitCode, output) = await ReplayAsync("PluginWithObserverStateDrifting", Frames(("s1", 7)) + StateFrame + "\n");

        exitCode.Should().Be(3);
        output.Should().Contain("the follower's state differs from the owner's at $.sensors.s9");
    }

    [Fact]
    public async Task A_gap_handler_that_causes_an_effect_is_refused_and_the_member_is_named()
    {
        var (exitCode, output) = await ReplayAsync("PluginWithObserverGapEffectful", Frames(("s1", 7)));

        exitCode.Should().Be(3);
        output.Should().Contain("IDeviceEventSink.DeviceRemovedAsync");
    }

    private static string Frames(params (string Sensor, int Value)[] readings) => ObserveReplayHarness.Frames(readings);

    private Task<(int ExitCode, string Output)> ReplayAsync(string fixtureProject, string frames, params string[] extra) =>
        replay.ReplayAsync(fixtureProject, frames, extra);
}
