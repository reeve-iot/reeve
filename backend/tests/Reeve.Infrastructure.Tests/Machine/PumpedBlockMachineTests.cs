#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Contracts.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.Tests.Machine;

public sealed class PumpedBlockMachineTests
{
    private const int HangGuardMilliseconds = 120_000;

    private static readonly Guid Scene = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private static readonly GraphStep Notify = new("n", "SendNotification")
    {
        Config = new Dictionary<string, object?> { ["Title"] = "Door", ["Message"] = "Open" },
    };

    private static readonly GraphStep Activate = new("s", "ActivateScene")
    {
        Literals = new Dictionary<string, object?> { ["Scene"] = Scene.ToString("D") },
    };

    private static readonly Guid Camera = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private const string Detection = "1755940123.456789-abc123";

    private static readonly GraphStep SetRaw = new("raw", "SetRawDeviceProperty")
    {
        Config = new Dictionary<string, object?> { ["PropertyKey"] = "vendor.mode", ["Value"] = "eco" },
        Literals = new Dictionary<string, object?> { ["DeviceId"] = Camera.ToString("D") },
    };

    private static readonly GraphStep NotifyCamera = new("cam", "SendCameraNotification")
    {
        Config = new Dictionary<string, object?> { ["Title"] = "Gate", ["Message"] = "Someone is at the gate.", ["Media"] = "clip" },
        Literals = new Dictionary<string, object?> { ["Device"] = Camera.ToString("D"), ["EventId"] = Detection },
    };

    private static readonly GraphStep MediaUrl = new("url", "GetCameraMediaUrl")
    {
        Literals = new Dictionary<string, object?> { ["Device"] = Camera.ToString("D"), ["EventId"] = Detection },
    };

    private static async Task<(MachineCutReport Cut, IReadOnlyList<ReeveMachineEffects> Worlds, ReeveMachineEffects Reference, MachineDriveResult Run)> RunAsync(
        string name, GraphStep step, CancellationToken cancellationToken)
    {
        var graph = MachineGraphs.Chain(step);
        var worlds = new List<ReeveMachineEffects>();
        var scenario = new MachineScenario(name, () =>
        {
            var effects = new ReeveMachineEffects();
            worlds.Add(effects);
            return ReeveMachineWorlds.Build(graph, effects);
        });
        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var reference = new ReeveMachineEffects();
        var run = await new MachineReferenceDriver(ReeveMachineWorlds.Build(graph, reference)).RunAsync(cancellationToken: cancellationToken);
        return (cut, worlds, reference, run);
    }

    private static void AssertOneEffectUnlessCrashed(MachineCutReport cut, IEnumerable<int> effectsPerWorld)
    {
        var counts = effectsPerWorld.ToList();
        counts.Count(count => count == 0).Should().Be(ReeveMachineChecks.WorldsWithoutEffect(cut));
        counts.Count(count => count == 1).Should().Be(counts.Count - ReeveMachineChecks.WorldsWithoutEffect(cut));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_notification_is_sent_once_by_an_uninterrupted_run_and_never_twice_by_a_world_the_harness_cut()
    {
        var (cut, worlds, reference, run) = await RunAsync("send notification", Notify, TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.NotificationCount.Should().Be(1);
        cut.CrashCuts.Should().BeGreaterThan(0);
        AssertOneEffectUnlessCrashed(cut, worlds.Select(effects => effects.NotificationCount));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_scene_is_activated_once_by_an_uninterrupted_run_and_by_every_world_that_finishes()
    {
        var (cut, worlds, reference, run) = await RunAsync("activate scene", Activate, TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.SceneCount.Should().Be(1);
        cut.Cuts.Should().BeGreaterThan(0);
        worlds.Should().OnlyContain(effects => effects.SceneCount == 1);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_raw_property_is_written_once_by_an_uninterrupted_run_and_never_twice_by_a_world_the_harness_cut()
    {
        var (cut, worlds, reference, run) = await RunAsync("set raw property", SetRaw, TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.RawCommandCount.Should().Be(1);
        reference.RawCommands.Single().Should().ContainKey("vendor.mode").WhoseValue.GetString().Should().Be("eco");
        ReeveMachineChecks.OutputOf(run, "raw", "Status").GetString().Should().Be("Completed");
        cut.CrashCuts.Should().BeGreaterThan(0);
        AssertOneEffectUnlessCrashed(cut, worlds.Select(effects => effects.RawCommandCount));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_camera_notification_is_sent_once_with_its_media_by_an_uninterrupted_run_and_never_twice_by_a_world_the_harness_cut()
    {
        var (cut, worlds, reference, run) = await RunAsync("send camera notification", NotifyCamera, TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.NotificationCount.Should().Be(1);
        reference.NotifiedMedia.Single().Should().Be(new CameraNotificationMedia(Camera, Detection, CameraNotificationMediaKind.Clip));
        cut.CrashCuts.Should().BeGreaterThan(0);
        AssertOneEffectUnlessCrashed(cut, worlds.Select(effects => effects.NotificationCount));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task The_camera_media_links_are_the_same_in_every_world_the_harness_cut()
    {
        var (cut, _, _, run) = await RunAsync("get camera media url", MediaUrl, TestContext.Current.CancellationToken);

        var prefix = $"https://home.test/api/devices/{Camera:D}/camera/events/{Detection}";
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "url", "SnapshotUrl").GetString().Should().Be($"{prefix}/snapshot.jpg");
        ReeveMachineChecks.OutputOf(run, "url", "ClipUrl").GetString().Should().Be($"{prefix}/clip.mp4");
        cut.Cuts.Should().BeGreaterThan(0);
    }
}
