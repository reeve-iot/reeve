using Reeve.Contracts.Devices;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Contracts.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Cameras;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class SendCameraNotificationBlockTests
{
    private static readonly Guid CameraId = Guid.Parse("6f4d2b10-0000-4000-8000-000000000002");
    private const string Detection = "1755940123.456789-abc123";

    private readonly ICameraMediaAccess access = Substitute.For<ICameraMediaAccess>();
    private readonly ICameraMediaOriginResolver origins = Substitute.For<ICameraMediaOriginResolver>();
    private readonly IAutomationNotificationService notifications = Substitute.For<IAutomationNotificationService>();
    private readonly Guid ownerId = Guid.NewGuid();

    private WorkflowBlockContext Context(ILogger? logger = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(access)
            .AddSingleton(origins)
            .AddSingleton(notifications)
            .BuildServiceProvider();

        return new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = ownerId,
            Logger = logger ?? NullLogger.Instance,
            Services = services,
        };
    }

    private sealed class CapturedWarnings : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }

    private void ArrangeCamera(CameraMediaOrigin? origin)
    {
        access.ResolveAsync(ownerId, CameraId, Arg.Any<CancellationToken>())
            .Returns(new CameraMediaRoute(Guid.NewGuid(), "camera-1", DeviceType.Camera));
        origins.ResolveAsync(Arg.Any<Guid>(), "camera-1", Arg.Any<CancellationToken>())
            .Returns(origin);
    }

    private static CameraMediaOrigin Origin(
        string? snapshotTemplate = "/api/events/{eventId}/snapshot.jpg",
        string? clipTemplate = "/api/events/{eventId}/clip.mp4") =>
        new(new Uri("http://wl:1984"), "/api/frame.jpeg", "/api/stream.mp4")
        {
            EventSnapshotPathTemplate = snapshotTemplate,
            EventClipPathTemplate = clipTemplate,
        };

    private static Dictionary<string, object?> Inputs(params (string Key, object? Value)[] extra)
    {
        var inputs = new Dictionary<string, object?>
        {
            ["Title"] = "Gate",
            ["Message"] = "Someone is at the gate.",
            ["Device"] = new DeviceRef(CameraId),
            ["EventId"] = Detection,
        };

        foreach (var (key, value) in extra)
        {
            inputs[key] = value;
        }

        return inputs;
    }

    private static Task Run(Dictionary<string, object?> inputs, WorkflowBlockContext context) =>
        new SendCameraNotificationBlock().ExecuteAsync(inputs, context, CancellationToken.None);

    private CameraNotificationMedia? CapturedMedia()
    {
        var calls = notifications.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IAutomationNotificationService.SendNotificationAsync))
            .ToList();
        calls.Should().HaveCount(1, "the block sends exactly one notification per run");
        return (CameraNotificationMedia?)calls[0].GetArguments()[4];
    }

    [Fact]
    public async Task Carries_the_detection_as_fields_defaulting_to_the_snapshot()
    {
        ArrangeCamera(Origin());

        await Run(Inputs(), Context());

        CapturedMedia().Should().Be(
            new CameraNotificationMedia(CameraId, Detection, CameraNotificationMediaKind.Snapshot));
    }

    [Theory]
    [InlineData("clip")]
    [InlineData("CLIP")]
    [InlineData("  Clip  ")]
    public async Task Carries_the_clip_when_asked_for_one_whatever_the_casing(string configured)
    {
        ArrangeCamera(Origin());

        await Run(Inputs(("Media", configured)), Context());

        CapturedMedia()!.Kind.Should().Be(CameraNotificationMediaKind.Clip);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task Blank_media_reads_as_the_snapshot(string? configured)
    {
        ArrangeCamera(Origin());

        await Run(Inputs(("Media", configured)), Context());

        CapturedMedia()!.Kind.Should().Be(CameraNotificationMediaKind.Snapshot);
    }

    [Theory]
    [InlineData("video")]
    [InlineData("snapshots")]
    [InlineData(7)]
    public async Task An_unrecognised_media_fails_the_node_and_sends_nothing(object configured)
    {
        ArrangeCamera(Origin());

        var act = () => Run(Inputs(("Media", configured)), Context());

        await act.Should().ThrowAsync<SendCameraNotificationBlockException>()
            .WithMessage("*'Media' must be 'snapshot' or 'clip'*");
        await notifications.DidNotReceive().SendNotificationAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<CameraNotificationMedia?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Still_notifies_with_no_media_when_this_camera_declares_no_clip_template()
    {
        ArrangeCamera(Origin(clipTemplate: null));

        await Run(Inputs(("Media", "clip")), Context());

        CapturedMedia().Should().BeNull();
        await notifications.Received(1).SendNotificationAsync(
            ownerId, "Gate", "Someone is at the gate.", "info", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Still_notifies_with_no_media_when_the_workload_is_down()
    {
        ArrangeCamera(origin: null);
        var warnings = new CapturedWarnings();

        await Run(Inputs(), Context(warnings));

        CapturedMedia().Should().BeNull();
        warnings.Messages.Should().ContainMatch("*not running or serves no media*",
            "a down workload and a camera that keeps nothing are otherwise the same silence");
    }

    [Fact]
    public async Task Still_notifies_with_no_media_when_the_plugin_template_will_not_compose()
    {
        ArrangeCamera(Origin(snapshotTemplate: "/api/config"));
        var warnings = new CapturedWarnings();

        await Run(Inputs(), Context(warnings));

        CapturedMedia().Should().BeNull();
        warnings.Messages.Should().ContainMatch("*template*",
            "the plugin's bad template is the fault, not the camera keeping nothing");
    }

    [Fact]
    public async Task Fails_and_sends_nothing_when_the_device_is_not_a_camera_with_an_active_source()
    {
        access.ResolveAsync(ownerId, CameraId, Arg.Any<CancellationToken>())
            .Returns((CameraMediaRoute?)null);

        var act = () => Run(Inputs(), Context());

        await act.Should().ThrowAsync<SendCameraNotificationBlockException>()
            .WithMessage("*is not a camera with an active source*");
        await notifications.DidNotReceive().SendNotificationAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<CameraNotificationMedia?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Title", null)]
    [InlineData("Message", null)]
    [InlineData("Title", "")]
    [InlineData("Message", "   ")]
    public async Task Requires_the_text_fields(string field, string? blank)
    {
        ArrangeCamera(Origin());
        var inputs = Inputs();
        if (blank is null)
        {
            inputs.Remove(field);
        }
        else
        {
            inputs[field] = blank;
        }

        var act = () => Run(inputs, Context());

        await act.Should().ThrowAsync<SendCameraNotificationBlockException>().WithMessage($"*{field} is required*");
    }

    [Fact]
    public async Task Rejects_an_event_id_the_media_route_would_not_accept()
    {
        ArrangeCamera(Origin());

        var act = () => Run(Inputs(("EventId", "../config")), Context());

        await act.Should().ThrowAsync<SendCameraNotificationBlockException>()
            .WithMessage("*accepted character set*");
    }

    [Fact]
    public async Task Rejects_a_device_that_is_not_an_id()
    {
        var act = () => Run(Inputs(("Device", 42)), Context());

        await act.Should().ThrowAsync<SendCameraNotificationBlockException>()
            .WithMessage("Input 'Device' must be a Device.");
    }

    [Theory]
    [InlineData("warning", "warning")]
    [InlineData(null, "info")]
    [InlineData("", "info")]
    [InlineData("  ", "info")]
    public async Task Passes_the_level_through_and_defaults_it(string? configured, string expected)
    {
        ArrangeCamera(Origin());

        await Run(Inputs(("Level", configured)), Context());

        await notifications.Received(1).SendNotificationAsync(
            ownerId, Arg.Any<string>(), Arg.Any<string>(), expected,
            Arg.Any<CameraNotificationMedia?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Every_input_port_is_reachable_from_the_configuration_panel()
    {
        var factory = new SendCameraNotificationBlockFactory();

        factory.ConfigurationSchema.Select(f => f.Name)
            .Should().BeEquivalentTo(factory.Inputs.Select(p => p.Name));
    }

    [Fact]
    public async Task Attaches_a_reference_even_when_the_file_may_already_be_gone()
    {
        ArrangeCamera(Origin());

        await Run(Inputs(("EventId", "1600000000.000000-longexpired")), Context());

        CapturedMedia().Should().NotBeNull(
            "the block never contacts the workload, so an expired file is indistinguishable from a live one");
    }

    [Fact]
    public void The_media_port_offers_the_two_spellings_it_accepts()
    {
        new SendCameraNotificationBlockFactory().Inputs.Single(port => port.Name == "Media")
            .AllowedValues.Should().BeEquivalentTo("snapshot", "clip");
    }
}
