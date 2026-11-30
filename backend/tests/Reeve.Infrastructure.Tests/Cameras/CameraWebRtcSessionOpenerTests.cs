using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras;

public class CameraWebRtcSessionOpenerTests
{
    private static readonly Guid Instance = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public interface IWebRtcPlugin : IReevePlugin, ICameraWebRtcSource;

    private sealed class SilentSink : ICameraSignalSink
    {
        public List<CameraSignal> Signals { get; } = [];

        public ValueTask RaiseAsync(CameraSignal signal, CancellationToken cancellationToken = default)
        {
            Signals.Add(signal);
            return ValueTask.CompletedTask;
        }
    }

    private static CameraWebRtcSessionOptions AnOffer() => new();

    private static IPluginInstanceManager Holding(IReevePlugin? plugin)
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(plugin);
        return manager;
    }

    private static Task<CameraWebRtcOpening> Open(IPluginInstanceManager manager) =>
        new CameraWebRtcSessionOpener(manager)
            .OpenAsync(Instance, "cam-1", AnOffer(), new SilentSink(), CancellationToken.None);

    private static IWebRtcPlugin ANegotiatingPlugin()
    {
        var plugin = Substitute.For<IWebRtcPlugin>();
        plugin.CanNegotiateAsync("cam-1", Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
        return plugin;
    }

    [Fact]
    public async Task A_plugins_own_claim_about_which_hop_answered_does_not_reach_the_viewer()
    {
        var plugin = ANegotiatingPlugin();
        var viewer = new SilentSink();
        ICameraSignalSink? given = null;
        plugin.OpenWebRtcSessionAsync(
                "cam-1",
                Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Do<ICameraSignalSink>(sink => given = sink),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CameraWebRtcOpening.Open(Substitute.For<ICameraWebRtcSession>())));

        await new CameraWebRtcSessionOpener(Holding(plugin))
            .OpenAsync(Instance, "cam-1", AnOffer(), viewer, CancellationToken.None);
        await given!.RaiseAsync(new CameraSignal(CameraSignalKind.Answer, Sdp: "v=0 plugin")
        {
            Via = CameraAnswerVia.MediaPlane,
        });

        viewer.Signals.Should().ContainSingle().Which.Should()
            .BeEquivalentTo(new { Kind = CameraSignalKind.Answer, Sdp = "v=0 plugin", Via = (string?)null });
    }

    [Fact]
    public async Task Everything_else_a_plugin_raises_reaches_the_viewer_untouched()
    {
        var plugin = ANegotiatingPlugin();
        var viewer = new SilentSink();
        ICameraSignalSink? given = null;
        plugin.OpenWebRtcSessionAsync(
                "cam-1",
                Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Do<ICameraSignalSink>(sink => given = sink),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CameraWebRtcOpening.Open(Substitute.For<ICameraWebRtcSession>())));

        var candidate = new CameraSignal(
            CameraSignalKind.Candidate, Candidate: "candidate:1 marker", SdpMid: "0", SdpMLineIndex: 3);
        await new CameraWebRtcSessionOpener(Holding(plugin))
            .OpenAsync(Instance, "cam-1", AnOffer(), viewer, CancellationToken.None);
        await given!.RaiseAsync(candidate);

        viewer.Signals.Should().ContainSingle().Which.Should().Be(candidate);
    }

    [Fact]
    public async Task Opens_the_session_on_the_running_plugin_that_owns_the_device()
    {
        var plugin = ANegotiatingPlugin();
        var session = Substitute.For<ICameraWebRtcSession>();
        plugin.OpenWebRtcSessionAsync(
                "cam-1",
                Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CameraWebRtcOpening.Open(session)));

        (await Open(Holding(plugin))).Session.Should().BeSameAs(session);
    }

    [Fact]
    public async Task Reports_a_stopped_plugin_instance_as_having_no_webrtc()
    {
        var opening = await Open(Holding(null));

        opening.Session.Should().BeNull();
        opening.Reason.Should().Be(CameraEndReason.Unsupported);
    }

    [Fact]
    public async Task Reports_a_plugin_that_negotiates_nothing_as_having_no_webrtc()
    {
        (await Open(Holding(Substitute.For<IReevePlugin>()))).Reason
            .Should().Be(CameraEndReason.Unsupported);
    }

    [Fact]
    public async Task Carries_the_reason_the_camera_gave_for_refusing()
    {
        var plugin = ANegotiatingPlugin();
        plugin.OpenWebRtcSessionAsync(
                Arg.Any<string>(),
                Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(
                CameraWebRtcOpening.Refused(CameraEndReason.Busy, "The camera is already streaming")));

        var opening = await Open(Holding(plugin));

        opening.Session.Should().BeNull();
        opening.Reason.Should().Be(CameraEndReason.Busy);
        opening.Detail.Should().Be("The camera is already streaming");
    }

    [Fact]
    public async Task Refuses_rather_than_faulting_when_the_plugin_throws()
    {
        var plugin = ANegotiatingPlugin();
        plugin.OpenWebRtcSessionAsync(
                Arg.Any<string>(),
                Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the camera said no"));

        var opening = await Open(Holding(plugin));

        opening.Session.Should().BeNull();
        opening.Reason.Should().Be(CameraEndReason.Unknown);
    }

    [Fact]
    public async Task Lets_a_cancellation_through()
    {
        var plugin = ANegotiatingPlugin();
        plugin.OpenWebRtcSessionAsync(
                Arg.Any<string>(),
                Arg.Any<CameraWebRtcSessionOptions>(),
                Arg.Any<ICameraSignalSink>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException());

        await FluentActions.Awaiting(() => Open(Holding(plugin)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Asks_the_plugin_about_this_device_without_opening_a_session()
    {
        var plugin = ANegotiatingPlugin();
        var opener = new CameraWebRtcSessionOpener(Holding(plugin));

        (await opener.CanNegotiateAsync(Instance, "cam-1", CancellationToken.None)).Should().BeTrue();

        await plugin.DidNotReceive().OpenWebRtcSessionAsync(
            Arg.Any<string>(),
            Arg.Any<CameraWebRtcSessionOptions>(),
            Arg.Any<ICameraSignalSink>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Advertises_nothing_for_a_device_the_plugin_says_it_cannot_negotiate()
    {
        var plugin = Substitute.For<IWebRtcPlugin>();
        plugin.CanNegotiateAsync("cam-1", Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(false));

        (await new CameraWebRtcSessionOpener(Holding(plugin))
            .CanNegotiateAsync(Instance, "cam-1", CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task Advertises_nothing_when_the_probe_itself_fails()
    {
        var plugin = Substitute.For<IWebRtcPlugin>();
        plugin.CanNegotiateAsync("cam-1", Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the workload is gone"));

        (await new CameraWebRtcSessionOpener(Holding(plugin))
            .CanNegotiateAsync(Instance, "cam-1", CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task Advertises_nothing_for_a_plugin_that_negotiates_nothing()
    {
        (await new CameraWebRtcSessionOpener(Holding(Substitute.For<IReevePlugin>()))
            .CanNegotiateAsync(Instance, "cam-1", CancellationToken.None)).Should().BeFalse();
    }
}
