using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.PluginDev.Observe;
using Reeve.PluginObservation;
using Reeve.PluginDev.TestSupport;

namespace Reeve.PluginDev.Tests;

public sealed class ObserveCommandTests : IDisposable
{
    private readonly ObserveReplayHarness replay = new();

    public void Dispose() => replay.Dispose();

    [Fact]
    public void An_effectful_member_of_a_followers_facade_refuses_as_well_as_recording()
    {
        var follower = new ObserveEffects(refuse: true);

        var refusal = Assert.Throws<ObserveEffectException>(() => follower.Effect("IDeviceEventSink.DeviceRemovedAsync"));

        refusal.Member.Should().Be("IDeviceEventSink.DeviceRemovedAsync");
        follower.First.Should().Be("IDeviceEventSink.DeviceRemovedAsync");
    }

    [Fact]
    public void The_same_member_on_the_owners_facade_is_allowed_because_the_ingestor_is_meant_to_act()
    {
        var owner = new ObserveEffects(refuse: false);

        owner.Effect("IDeviceEventSink.DeviceRemovedAsync", 1).Should().Be(1);
        owner.First.Should().Be("IDeviceEventSink.DeviceRemovedAsync");
    }

    [Fact]
    public async Task A_plugin_without_a_checkpoint_source_is_a_usage_error()
    {
        var (exitCode, output) = await replay.ReplayAsync("PluginWithObserverNoCheckpoint",
            ObserveReplayHarness.Frames(("s1", 7)));

        exitCode.Should().Be(2, "2 is the tool's usage code");
        output.Should().Contain("IAdapterObservationCheckpointSource");
    }

    [Fact]
    public async Task A_file_whose_kinds_the_plugin_never_replicates_is_refused()
    {
        var mistyped = """{"kind":"sensorReadng","messageId":"m1","receivedAtMs":1726531200001,"payload":{"sensor":"s1","value":7}}"""
            + "\n";

        var (exitCode, output) = await replay.ReplayAsync("PluginWithObserver", mistyped);

        exitCode.Should().Be(2, "a run that replicated nothing certifies nothing, and a typo must not read as a pass");
        output.Should().Contain("sensorReadng").And.Contain("sensorReading");
        output.Should().NotContain("PASS");
    }

    [Theory]
    [InlineData("--redis", "127.0.0.1:6379")]
    [InlineData("--allow-shared-redis", "true")]
    [InlineData("--batch-interval-ms", "5")]
    [InlineData("--poll-ms", "20")]
    public async Task An_option_of_the_removed_transport_is_a_usage_error_naming_the_option(string option, string value)
    {
        var (exitCode, output) = await replay.ReplayAsync("PluginWithObserver", ObserveReplayHarness.Frames(("s1", 7)),
            option, value);

        exitCode.Should().Be(2, "silently ignoring it would let a run read as covering a transport it never touched");
        output.Should().Contain(option);
        output.Should().NotContain("PASS");
    }

    [Fact]
    public async Task A_plugin_that_is_not_there_is_a_usage_error()
    {
        var output = new StringWriter();
        var previous = Console.Error;
        Console.SetError(output);
        try
        {
            var framesPath = Path.Combine(Path.GetTempPath(), "ObserveMissingPlugin_" + Guid.NewGuid().ToString("N") + ".jsonl");
            await File.WriteAllTextAsync(framesPath, ObserveReplayHarness.Frames(("s1", 7)));
            try
            {
                var exitCode = await ObserveCommand.RunAsync(
                    ["replay", "--plugin", "/nonexistent/plugin.dll", "--frames", framesPath],
                    Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

                exitCode.Should().Be(2);
                output.ToString().Should().Contain("Plugin DLL not found");
            }
            finally
            {
                File.Delete(framesPath);
            }
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("90000")]
    public async Task A_timeout_the_replay_cannot_honour_is_a_usage_error(string seconds)
    {
        var (exitCode, output) = await replay.ReplayAsync("PluginWithObserver", ObserveReplayHarness.Frames(("s1", 7)),
            "--timeout-seconds", seconds);

        exitCode.Should().Be(2);
        output.Should().Contain("--timeout-seconds").And.NotContain("PASS");
    }

    [Fact]
    public void Property_order_and_whitespace_do_not_count_as_a_difference()
    {
        var owner = JsonNode.Parse("""{"applied":2,"sensors":{"s1":9,"s2":3}}""");
        var follower = JsonNode.Parse("""
            {
              "sensors": { "s2": 3, "s1": 9 },
              "applied": 2
            }
            """);

        JsonStructuralDiff.FirstDifference(owner, follower).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"applied":2,"sensors":{"s1":9}}""", """{"applied":2,"sensors":{"s1":90}}""", "$.sensors.s1")]
    [InlineData("""{"applied":2,"sensors":{"s1":9}}""", """{"applied":3,"sensors":{"s1":9}}""", "$.applied")]
    [InlineData("""{"sensors":{"s1":9}}""", """{"sensors":{}}""", "$.sensors.s1")]
    [InlineData("""{"rows":[1,2]}""", """{"rows":[1,3]}""", "$.rows[1]")]
    public void The_first_differing_path_is_reported(string owner, string follower, string expected)
    {
        JsonStructuralDiff.FirstDifference(JsonNode.Parse(owner), JsonNode.Parse(follower))
            .Should().NotBeNull().And.Subject.As<JsonDifference>().Path.Should().Be(expected);
    }
}
