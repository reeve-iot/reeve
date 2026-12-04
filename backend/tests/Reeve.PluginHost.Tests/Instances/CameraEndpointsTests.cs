using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class CameraEndpointsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    public static TheoryData<string> Targets => new(CameraTargets.MediaOrigin, CameraTargets.PlaneIngest);

    private static async Task<Guid> CreatedAsync(PoolRig rig, params (string Key, string Value)[] config)
    {
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, null, config));
        return instance;
    }

    private static Task<MediaOriginAnswer> OriginAsync(PoolRig rig, Guid instance, string source = "cam-1") =>
        rig.CallAsync(CameraTargets.MediaOrigin, new CameraSourceRequest(instance, source), PoolPluginJson.Default.CameraSourceRequest, PoolPluginJson.Default.MediaOriginAnswer, null, CancellationToken.None);

    private static Task<PlaneIngestAnswer> IngestAsync(PoolRig rig, Guid instance, string source = "cam-1") =>
        rig.CallAsync(CameraTargets.PlaneIngest, new CameraSourceRequest(instance, source), PoolPluginJson.Default.CameraSourceRequest, PoolPluginJson.Default.PlaneIngestAnswer, null, CancellationToken.None);

    [Fact]
    public async Task An_origin_crosses_member_by_member()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, ("origin", "full"));

        var answer = await Guarded.For(OriginAsync(rig, instance), "the origin");

        var origin = answer.Origin!;
        origin.BaseUri.Should().Be("http://user:origin-secret@192.0.2.9:1984/base/");
        origin.SnapshotPath.Should().Be("/snapshot.jpg?src=cam-1");
        origin.MseStreamPath.Should().Be("/stream.mp4");
        origin.Headers.Should().BeEquivalentTo(new Dictionary<string, string> { ["x-token"] = "header-secret", ["accept"] = "image/jpeg" });
        origin.EventSnapshotPathTemplate.Should().Be("/events/{eventId}/snapshot.jpg");
        origin.EventClipPathTemplate.Should().Be("/events/{eventId}/clip.mp4");
    }

    [Fact]
    public async Task A_plugin_without_an_origin_for_the_source_answers_null()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig);

        var origin = await Guarded.For(OriginAsync(rig, instance), "the origin");
        var ingest = await Guarded.For(IngestAsync(rig, instance), "the ingest");

        origin.Origin.Should().BeNull();
        ingest.Ingest.Should().BeNull();
    }

    [Fact]
    public async Task A_pull_ingest_crosses_with_its_credentials_and_a_host_negotiated_one_without()
    {
        await using var rig = await PoolRig.StartAsync();
        var pull = await CreatedAsync(rig, ("plane-ingest", "pull"));
        var negotiated = await CreatedAsync(rig, ("plane-ingest", "host-negotiated"));

        var pulled = await Guarded.For(IngestAsync(rig, pull), "the pull ingest");
        var hostNegotiated = await Guarded.For(IngestAsync(rig, negotiated), "the host negotiated ingest");

        pulled.Ingest.Should().Be(new PlaneIngestWire(PlaneIngestKindWire.Pull, "rtsp://192.0.2.9:554/live", "viewer", "fixture-secret"));
        hostNegotiated.Ingest.Should().Be(new PlaneIngestWire(PlaneIngestKindWire.HostNegotiated, null, null, null));
    }

    [Fact]
    public async Task A_read_that_throws_fails_the_call_as_the_plugin_s_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreatedAsync(rig, ("origin", "throw"), ("plane-ingest", "throw"));

        var origin = await Assert.ThrowsAsync<PoolCallException>(() => OriginAsync(rig, instance)).WaitAsync(HangGuard);
        var ingest = await Assert.ThrowsAsync<PoolCallException>(() => IngestAsync(rig, instance)).WaitAsync(HangGuard);

        origin.Code.Should().Be(PluginCallCodes.PluginFailed);
        origin.Message.Should().Contain("origin refused");
        ingest.Code.Should().Be(PluginCallCodes.PluginFailed);
        ingest.Message.Should().Contain("plane ingest refused");
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_of_a_contract_the_instance_lacks_answers_capability_missing(string target)
    {
        await using var rig = await PoolRig.StartAsync();
        var bare = Guid.NewGuid();
        await rig.CreateAsync(rig.BareCreateRequest(bare));

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, bare)).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.CapabilityMissing);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task A_target_naming_an_instance_the_pool_does_not_have_answers_instance_unknown(string target)
    {
        await using var rig = await PoolRig.StartAsync();

        var failure = await Assert.ThrowsAsync<PoolCallException>(() => CallOf(rig, target, Guid.NewGuid())).WaitAsync(HangGuard);

        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    private static Task CallOf(PoolRig rig, string target, Guid instance) =>
        target == CameraTargets.MediaOrigin ? OriginAsync(rig, instance) : IngestAsync(rig, instance);
}
