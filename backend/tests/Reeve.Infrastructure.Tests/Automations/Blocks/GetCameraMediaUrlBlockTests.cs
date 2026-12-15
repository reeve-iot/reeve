using Reeve.Contracts.Devices;
using AwesomeAssertions;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class GetCameraMediaUrlBlockTests
{
    private static readonly Guid CameraId = Guid.Parse("6f4d2b10-0000-4000-8000-000000000001");
    private const string Detection = "1755940123.456789-abc123";

    private readonly ICameraMediaAccess access = Substitute.For<ICameraMediaAccess>();
    private readonly ICameraMediaOriginResolver origins = Substitute.For<ICameraMediaOriginResolver>();
    private readonly Guid ownerId = Guid.NewGuid();

    private WorkflowBlockContext Context(string? baseUrl = null, ILogger? logger = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(access)
            .AddSingleton(origins)
            .AddSingleton<IOptions<ApplicationOptions>>(
                Options.Create(new ApplicationOptions { BaseUrl = baseUrl }))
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

    private static Dictionary<string, object?> Inputs(object? device, object? eventId) => new()
    {
        ["Device"] = device,
        ["EventId"] = eventId,
    };

    [Fact]
    public async Task Builds_absolute_links_when_the_installation_knows_its_own_address()
    {
        ArrangeCamera(Origin());

        var outputs = await new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), Detection), Context(baseUrl: "https://home.example/"), default);

        outputs["SnapshotUrl"].Should().Be(
            $"https://home.example/api/devices/{CameraId}/camera/events/{Detection}/snapshot.jpg");
        outputs["ClipUrl"].Should().Be(
            $"https://home.example/api/devices/{CameraId}/camera/events/{Detection}/clip.mp4");
    }

    [Fact]
    public async Task Falls_back_to_a_backend_relative_path_when_no_base_url_is_configured()
    {
        ArrangeCamera(Origin());
        var warnings = new CapturedWarnings();

        var outputs = await new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), Detection), Context(logger: warnings), default);

        outputs["SnapshotUrl"].Should().Be(
            $"/api/devices/{CameraId}/camera/events/{Detection}/snapshot.jpg");
        warnings.Messages.Should().ContainMatch("*BaseUrl is not configured*",
            "a relative link is useless in a notification and nothing else says why it happened");
    }

    [Fact]
    public async Task Emits_null_for_a_transport_the_camera_does_not_keep()
    {
        ArrangeCamera(Origin(clipTemplate: null));

        var outputs = await new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), Detection), Context(), default);

        outputs["SnapshotUrl"].Should().NotBeNull();
        outputs["ClipUrl"].Should().BeNull();
    }

    [Fact]
    public async Task Emits_null_rather_than_a_link_the_route_cannot_serve_for_a_broken_template()
    {
        ArrangeCamera(Origin(snapshotTemplate: "/api/config"));
        var warnings = new CapturedWarnings();

        var outputs = await new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), Detection), Context(logger: warnings), default);

        warnings.Messages.Should().ContainMatch("*template*",
            "the null reads as 'keeps none'; only the warning names the plugin as the fault");
        outputs["SnapshotUrl"].Should().BeNull();
        outputs["ClipUrl"].Should().Be(
            $"/api/devices/{CameraId}/camera/events/{Detection}/clip.mp4");
    }

    [Fact]
    public async Task Emits_nulls_when_the_plugin_instance_is_not_running()
    {
        ArrangeCamera(origin: null);
        var warnings = new CapturedWarnings();

        var outputs = await new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), Detection), Context(logger: warnings), default);

        outputs["SnapshotUrl"].Should().BeNull();
        outputs["ClipUrl"].Should().BeNull();
        warnings.Messages.Should().ContainMatch("*not running or serves no media*",
            "a camera workload that is down otherwise produces two nulls and no line anywhere");
    }

    [Fact]
    public async Task Does_not_declare_an_output_required_that_it_emits_null_for()
    {
        ArrangeCamera(Origin(snapshotTemplate: null, clipTemplate: null));

        var outputs = await new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), Detection), Context(), default);

        var nulled = outputs.Where(pair => pair.Value is null).Select(pair => pair.Key).ToList();
        nulled.Should().BeEquivalentTo(new[] { "SnapshotUrl", "ClipUrl" });

        new GetCameraMediaUrlBlockFactory().Outputs
            .Where(port => nulled.Contains(port.Name))
            .Should().NotBeEmpty().And.OnlyContain(port => !port.IsRequired);
    }

    [Fact]
    public async Task Fails_closed_when_the_device_is_not_a_camera()
    {
        access.ResolveAsync(ownerId, CameraId, Arg.Any<CancellationToken>())
            .Returns((CameraMediaRoute?)null);

        var act = () => new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), Detection), Context(), default);

        (await act.Should().ThrowAsync<GetCameraMediaUrlBlockException>())
            .WithMessage("*is not a camera with an active source*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(42)]
    [InlineData("..%2f..%2fapi%2fconfig")]
    [InlineData("a/b")]
    public async Task Fails_closed_on_an_event_id_it_will_not_put_into_a_url(object? eventId)
    {
        ArrangeCamera(Origin());

        var act = () => new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), eventId), Context(), default);

        (await act.Should().ThrowAsync<GetCameraMediaUrlBlockException>())
            .WithMessage("Input 'EventId'*");
    }

    [Fact]
    public async Task Fails_closed_when_the_event_id_is_null()
    {
        ArrangeCamera(Origin());

        var act = () => new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs(new DeviceRef(CameraId), null), Context(), default);

        (await act.Should().ThrowAsync<GetCameraMediaUrlBlockException>())
            .WithMessage("Input 'EventId'*");
    }

    [Fact]
    public async Task Fails_closed_when_the_trigger_payload_carried_no_event_id_at_all()
    {
        ArrangeCamera(Origin());

        var act = () => new GetCameraMediaUrlBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Device"] = new DeviceRef(CameraId) }, Context(), default);

        (await act.Should().ThrowAsync<GetCameraMediaUrlBlockException>())
            .WithMessage("*'EventId' is required*");
    }

    [Fact]
    public async Task Fails_closed_when_the_device_input_is_not_a_device()
    {
        var act = () => new GetCameraMediaUrlBlock().ExecuteAsync(
            Inputs("not-a-guid", Detection), Context(), default);

        (await act.Should().ThrowAsync<GetCameraMediaUrlBlockException>())
            .WithMessage("*'Device' must be a Device.");
    }

    [Fact]
    public void Declares_itself_idempotent_because_the_default_would_break_recovery()
    {
        var factory = new GetCameraMediaUrlBlockFactory();

        factory.BlockTypeId.Should().Be("GetCameraMediaUrl");
        factory.IsIdempotent.Should().BeTrue();
        factory.Inputs.Should().Contain(p => p.Name == "Device" && p.Type == ReevePorts.Device && p.IsRequired);
        factory.Inputs.Should().Contain(p => p.Name == "EventId" && p.Type == PortValueType.String);
        factory.Outputs.Select(p => p.Name).Should().Equal("SnapshotUrl", "ClipUrl");
        factory.Outputs.Should().NotBeEmpty().And.OnlyContain(p => p.Type == PortValueType.Of("String?"));
    }

    [Fact]
    public void Offers_both_of_its_inputs_as_fields_an_operator_can_fill_in()
    {
        new GetCameraMediaUrlBlockFactory().ConfigurationSchema
            .Select(field => field.Name)
            .Should().BeEquivalentTo(new[] { "Device", "EventId" });
    }

    [Fact]
    public void Is_registered_among_the_built_in_blocks()
    {
        var factories = new BuiltInWorkflowBlocks(DeploymentCapabilities.All).GetWorkflowBlockFactories();

        factories.Should().ContainSingle(f => f.BlockTypeId == "GetCameraMediaUrl");
    }
}
