using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RemoteCameraReadsTests
{
    private static string OriginAnswer(string baseUri) =>
        "{\"origin\":{\"baseUri\":\"" + baseUri + "\",\"snapshotPath\":\"/snapshot.jpg\",\"mseStreamPath\":\"/stream.mp4\",\"headers\":{\"x-token\":\"t\"},\"eventSnapshotPathTemplate\":null,\"eventClipPathTemplate\":null}}";

    private static ICameraMediaSource MediaOf(RemotePluginRig rig) => rig.Plugin.TryGetCapability<ICameraMediaSource>()!;

    [Fact]
    public void A_remote_object_exposes_the_media_origin_and_plane_ingest_of_the_cameras_its_entry_lists_and_none_for_other_entries()
    {
        var camera = new RemotePluginRig(InstanceContracts.CameraMedia, InstanceContracts.CameraPlaneIngest).Plugin;
        var plain = new RemotePluginRig(InstanceContracts.Input).Plugin;

        camera.TryGetCapability<ICameraMediaSource>().Should().BeOfType<PooledCameraMediaSource>();
        camera.TryGetCapability<ICameraPlaneIngestSource>().Should().BeOfType<PooledPlaneIngestSource>();
        plain.TryGetCapability<ICameraMediaSource>().Should().BeNull();
        plain.TryGetCapability<ICameraPlaneIngestSource>().Should().BeNull();
    }

    [Fact]
    public async Task The_media_origin_of_a_remote_object_is_read_through_the_forward_and_rebuilt_as_the_plugin_gave_it()
    {
        var rig = new RemotePluginRig(InstanceContracts.CameraMedia);
        rig.Forward.PoolAnswers(OriginAnswer("http://192.0.2.9:1984/"));

        var origin = await MediaOf(rig).GetMediaOriginAsync("cam-1", CancellationToken.None);

        origin!.BaseUri.Should().Be(new Uri("http://192.0.2.9:1984/"));
        origin.ResolveSnapshotUri().Should().Be(new Uri("http://192.0.2.9:1984/snapshot.jpg"));
        origin.Headers.Should().ContainKey("x-token");
        rig.Forward.PoolCalls().Single().GetArguments()[0].Should().Be(CameraTargets.MediaOrigin);
    }

    [Fact]
    public async Task A_plugin_without_an_origin_for_the_source_is_still_null_at_a_remote_object()
    {
        var rig = new RemotePluginRig(InstanceContracts.CameraMedia);
        rig.Forward.PoolAnswers("{\"origin\":null}");

        (await MediaOf(rig).GetMediaOriginAsync("cam-1", CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData("http://127.0.0.1:1984/")]
    [InlineData("http://127.9.9.9/")]
    [InlineData("http://localhost:1984/")]
    [InlineData("http://LOCALHOST/")]
    [InlineData("http://camera.localhost/")]
    [InlineData("http://[::1]:1984/")]
    [InlineData("http://169.254.10.20/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://[::ffff:169.254.1.2]/")]
    [InlineData("http://0.0.0.0:1984/")]
    [InlineData("http://[::]/")]
    [InlineData("http://localhost.:1984/")]
    [InlineData("http://LocalHost./")]
    [InlineData("http://CAMERA.LOCALHOST./")]
    public async Task A_remote_object_refuses_a_loopback_or_link_local_origin_with_a_named_failure(string address)
    {
        var rig = new RemotePluginRig(InstanceContracts.CameraMedia);
        rig.Forward.PoolAnswers(OriginAnswer(address));

        var read = async () => await MediaOf(rig).GetMediaOriginAsync("cam-1", CancellationToken.None);

        var failure = (await read.Should().ThrowAsync<PooledPluginCallException>()).Which;
        failure.Code.Should().Be("camera_origin_local");
        failure.Message.Should().Contain("camera's own address").And.NotContain("127.0.0.1").And.NotContain("localhost");
    }

    [Theory]
    [InlineData("http://192.0.2.9:1984/")]
    [InlineData("http://192.168.1.5/")]
    [InlineData("http://10.0.0.4:8080/")]
    [InlineData("http://172.17.0.2:1984/")]
    [InlineData("https://camera.lan/")]
    [InlineData("http://[2001:db8::1]/")]
    public async Task A_remote_object_hands_on_every_other_origin(string address)
    {
        var rig = new RemotePluginRig(InstanceContracts.CameraMedia);
        rig.Forward.PoolAnswers(OriginAnswer(address));

        var origin = await MediaOf(rig).GetMediaOriginAsync("cam-1", CancellationToken.None);

        origin.Should().NotBeNull();
    }

    [Fact]
    public async Task A_read_the_host_never_ran_is_a_failure_with_the_forward_code_and_not_a_missing_origin()
    {
        var rig = new RemotePluginRig(InstanceContracts.CameraMedia);
        rig.Forward.SenderRouter.AskOwnerAsync(
                default!, default!, default!, default!, default)
            .ReturnsForAnyArgs(Task.FromResult<Reeve.Application.Abstractions.OwnerAnswer>(new Reeve.Application.Abstractions.OwnerAnswer.NotRun(Reeve.Application.Abstractions.OwnerNotRunReason.NotTaken)));

        var read = async () => await MediaOf(rig).GetMediaOriginAsync("cam-1", CancellationToken.None);

        (await read.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolForwardCodes.NotTaken);
    }

    [Fact]
    public async Task A_local_pooled_object_hands_on_a_loopback_origin_as_the_plugin_gave_it()
    {
        var owner = Substitute.For<IPooledInstance>();
        owner.CallAsync(
                Arg.Any<string>(), Arg.Any<CameraSourceRequest>(), Arg.Any<JsonTypeInfo<CameraSourceRequest>>(),
                Arg.Any<JsonTypeInfo<MediaOriginAnswer>>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(JsonSerializer.Deserialize(OriginAnswer("http://127.0.0.1:1984/"), PoolPluginJson.Default.MediaOriginAnswer)!));

        var origin = await new PooledCameraMediaSource(owner, remote: false).GetMediaOriginAsync("cam-1", CancellationToken.None);

        origin!.BaseUri.Should().Be(new Uri("http://127.0.0.1:1984/"));
    }

    [Theory]
    [InlineData("{\"ingest\":{\"kind\":\"HostNegotiated\",\"address\":null,\"username\":null,\"password\":null}}")]
    [InlineData("{\"ingest\":{\"kind\":\"Pull\",\"address\":\"rtsp://192.0.2.9/live\",\"username\":\"u\",\"password\":\"p\"}}")]
    public async Task The_plane_ingest_of_a_remote_object_is_read_through_the_forward(string answer)
    {
        var rig = new RemotePluginRig(InstanceContracts.CameraPlaneIngest);
        rig.Forward.PoolAnswers(answer);

        var ingest = await rig.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!.GetPlaneIngestAsync("cam-1", CancellationToken.None);

        ingest.Should().NotBeNull();
        rig.Forward.PoolCalls().Single().GetArguments()[0].Should().Be(CameraTargets.PlaneIngest);
    }
}
