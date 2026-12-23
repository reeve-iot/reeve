using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class HostBlockMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly Guid Scene = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private static readonly Guid Camera = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private const string Detection = "1755940123.456789-abc123";

    private static readonly GraphStep Activate = new("s", "ActivateScene")
    {
        Literals = new Dictionary<string, object?> { ["Scene"] = Scene.ToString("D") },
    };

    private static readonly GraphStep Notify = new("n", "SendNotification")
    {
        Config = new Dictionary<string, object?> { ["Title"] = "Door", ["Message"] = "Open" },
    };

    private static GraphStep SetRaw(NodeErrorConfig? policy = null) => new("raw", "SetRawDeviceProperty")
    {
        Config = new Dictionary<string, object?> { ["PropertyKey"] = "vendor.mode", ["Value"] = "eco" },
        Literals = new Dictionary<string, object?> { ["DeviceId"] = Camera.ToString("D") },
        ErrorPolicy = policy,
    };

    private static async Task<RecordedRun> RunAsync(
        string name, WorkflowDefinition graph, Action<ReeveMachineEffects>? arrange = null, ReeveMachineWorldOptions? options = null, bool cut = false)
    {
        MachineWorld Build(ReeveMachineEffects effects)
        {
            arrange?.Invoke(effects);
            return ReeveMachineWorlds.Build(graph, effects, options);
        }

        var run = await ReeveMachineChecks.RecordAsync(name, Build);
        if (cut)
        {
            var cutReport = await MachineHarness.CutAnywhereAsync(new MachineScenario(name, () => Build(new ReeveMachineEffects())));
            cutReport.Cuts.Should().BeGreaterThan(0);
        }

        return run;
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_camera_link_feeds_a_camera_notification_and_a_notification()
    {
        var graph = MachineGraphs.Chain(
            new GraphStep("url", "GetCameraMediaUrl")
            {
                Literals = new Dictionary<string, object?> { ["Device"] = Camera.ToString("D"), ["EventId"] = Detection },
            },
            new GraphStep("cam", "SendCameraNotification")
            {
                Config = new Dictionary<string, object?> { ["Title"] = "Gate", ["Message"] = "Someone is at the gate.", ["Media"] = "clip" },
                Literals = new Dictionary<string, object?> { ["Device"] = Camera.ToString("D"), ["EventId"] = Detection },
            },
            new GraphStep("n", "SendNotification")
            {
                Config = new Dictionary<string, object?> { ["Title"] = "Link", ["Message"] = "expr:${previous.url.SnapshotUrl} ?? \"none\"" },
            });

        var run = await RunAsync("camera link", graph, cut: true);

        run.Effects.NotifiedMedia.Count(media => media is not null).Should().Be(1);
        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.NotifiedMessages.Should().Contain(message => message.EndsWith("/snapshot.jpg", StringComparison.Ordinal));
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_loop_of_scenes_and_a_branch_on_a_parameter_both_run(bool on, int rawWrites)
    {
        var graph = MachineGraphs.Chain(
            MachineGraphs.ForLoop("loop", 3, MachineGraphs.Body(Activate)),
            MachineGraphs.IfElse(
                "if", !on, MachineGraphs.Body(SetRaw()), MachineGraphs.Body()) with
            {
                Wires = new Dictionary<string, (string, string)> { ["Condition"] = ("start", "on") },
            });
        var options = new ReeveMachineWorldOptions
        {
            Signature = new CanvasSignature([new PortShape("on", PortValueType.Boolean, false)], []),
            Parameters = new Dictionary<string, object?> { ["on"] = on },
        };

        var run = await RunAsync($"loop and branch {on}", graph, options: options, cut: true);

        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.SceneCount.Should().Be(3);
        run.Effects.RawCommandCount.Should().Be(rawWrites);
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(NodeErrorPolicy.FailWorkflow, "failed:", false)]
    [InlineData(NodeErrorPolicy.ContinueWithDefault, "completed:", true)]
    [InlineData(NodeErrorPolicy.EmitError, "completed:", true)]
    [InlineData(NodeErrorPolicy.Skip, "completed:", false)]
    public async Task A_failing_device_write_ends_as_its_error_policy_says(NodeErrorPolicy policy, string outcome, bool downstreamRuns)
    {
        var graph = MachineGraphs.Chain(
            SetRaw(new NodeErrorConfig(policy, policy == NodeErrorPolicy.ContinueWithDefault ? "{\"Status\":\"offline\"}" : null)),
            new GraphStep("after", "recording"));

        var run = await RunAsync(
            $"failing write {policy}",
            graph,
            effects => effects.Devices.SetRawPropertiesAsync(
                    Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, System.Text.Json.JsonElement>>(), Arg.Any<CancellationToken>())
                .Returns<Task<Reeve.Contracts.DeviceCommandResponse>>(_ => throw new InvalidOperationException("device offline")));

        run.Effects.RawCommandCount.Should().Be(1);
        run.Record.Outcome.Should().StartWith(outcome);
        run.Record.Steps.Any(step => step.StartsWith("attempt 1: after|", StringComparison.Ordinal)).Should().Be(downstreamRuns);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_failing_try_runs_the_catch_and_the_finally()
    {
        var graph = MachineGraphs.Chain(MachineGraphs.TryCatch(
            "tc", MachineGraphs.Body(Notify), MachineGraphs.Body(Activate), MachineGraphs.Body(new GraphStep("fin", "recording"))));

        var run = await RunAsync(
            "try catch finally",
            graph,
            effects => effects.Notifications.SendNotificationAsync(
                    Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CameraNotificationMedia?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException(new InvalidOperationException("notification service down"))),
            cut: true);

        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.SceneCount.Should().Be(1);
        run.Record.Steps.Should().Contain(step => step.StartsWith("attempt 1: fin|", StringComparison.Ordinal));
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scene_that_fails_once_with_a_retryable_error_is_retried_by_the_node_or_by_the_run_the_same_way(bool runRetry)
    {
        var step = Activate with
        {
            Config = runRetry
                ? new Dictionary<string, object?> { ["retryEnabled"] = false }
                : new Dictionary<string, object?> { ["retryEnabled"] = true, ["retryCount"] = 2, ["retryBackoffSeconds"] = 1 },
        };
        var graph = MachineGraphs.Chain(step);
        var options = runRetry
            ? new ReeveMachineWorldOptions { RunRetryPolicy = new WorkflowRetryPolicy { MaxAttempts = 2, BackoffStrategy = "fixed", InitialDelayMs = 0 } }
            : null;

        var run = await RunAsync(
            $"retried scene {runRetry}",
            graph,
            effects =>
            {
                var calls = 0;
                effects.Scenes.ActivateSceneAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(_ => Interlocked.Increment(ref calls) == 1
                        ? Task.FromException<Reeve.Contracts.SceneActivationResult>(new HttpRequestException("flaky"))
                        : Task.FromResult(new Reeve.Contracts.SceneActivationResult(1, [])));
            },
            options,
            cut: !runRetry);

        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.SceneCount.Should().Be(2);
        run.Record.Attempts.Should().Be(runRetry ? 2 : 1);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_trigger_payload_reaches_a_notification_through_the_trigger_namespace()
    {
        var triggerId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var graph = MachineGraphs.Chain(new GraphStep("n", "SendNotification")
        {
            Config = new Dictionary<string, object?>
            {
                ["Title"] = "Door",
                ["Message"] = "expr:jsonPath(${trigger.door}, \"$\", \"String\")",
            },
        });
        var options = new ReeveMachineWorldOptions
        {
            TriggerId = triggerId,
            Envelope = new TriggerEnvelope(ReeveMachineWorlds.T0, new Dictionary<string, object?> { ["door"] = "open" }),
        };

        var run = await RunAsync("trigger payload", graph, options: options);

        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.NotifiedMessages.Should().Equal("open");
    }
}
