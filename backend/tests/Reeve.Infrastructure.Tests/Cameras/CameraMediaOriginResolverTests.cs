using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras;

public class CameraMediaOriginResolverTests
{
    private static readonly Guid Instance = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public interface ICameraPlugin : IReevePlugin, ICameraMediaSource;

    private static CameraMediaOrigin AnOrigin() => new(
        new Uri("http://reeve-wl-camera-go2rtc-camera-a1b2c3d4:1984"),
        "/api/frame.jpeg?src=cam-1", "/api/stream.mp4?src=cam-1");

    [Fact]
    public async Task Asks_the_running_plugin_that_owns_the_device()
    {
        var plugin = Substitute.For<ICameraPlugin>();
        plugin.GetMediaOriginAsync("cam-1", Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<CameraMediaOrigin?>(AnOrigin()));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(plugin);

        var origin = await new CameraMediaOriginResolver(manager)
            .ResolveAsync(Instance, "cam-1", CancellationToken.None);

        origin.Should().NotBeNull();
        await plugin.Received(1).GetMediaOriginAsync("cam-1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Returns_null_when_the_plugin_instance_is_not_running()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns((IReevePlugin?)null);

        var origin = await new CameraMediaOriginResolver(manager)
            .ResolveAsync(Instance, "cam-1", CancellationToken.None);

        origin.Should().BeNull();
    }

    [Fact]
    public async Task Returns_null_when_the_plugin_serves_no_media()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(Substitute.For<IReevePlugin>());

        var origin = await new CameraMediaOriginResolver(manager)
            .ResolveAsync(Instance, "cam-1", CancellationToken.None);

        origin.Should().BeNull();
    }

    [Fact]
    public async Task Returns_null_when_the_plugin_throws()
    {
        var plugin = Substitute.For<ICameraPlugin>();
        plugin.GetMediaOriginAsync("cam-1", Arg.Any<CancellationToken>())
            .Returns<ValueTask<CameraMediaOrigin?>>(_ => throw new InvalidOperationException("boom"));
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(plugin);

        var origin = await new CameraMediaOriginResolver(manager)
            .ResolveAsync(Instance, "cam-1", CancellationToken.None);

        origin.Should().BeNull();
    }

    [Fact]
    public async Task Lets_cancellation_through_rather_than_swallowing_it()
    {
        var plugin = Substitute.For<ICameraPlugin>();
        plugin.GetMediaOriginAsync("cam-1", Arg.Any<CancellationToken>())
            .Returns<ValueTask<CameraMediaOrigin?>>(_ => throw new OperationCanceledException());
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(Instance).Returns(plugin);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await new CameraMediaOriginResolver(manager)
            .ResolveAsync(Instance, "cam-1", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
