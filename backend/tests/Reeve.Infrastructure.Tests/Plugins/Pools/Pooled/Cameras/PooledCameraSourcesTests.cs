using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;

public sealed class PooledCameraSourcesTests
{
    private static readonly TimeSpan TenSeconds = TimeSpan.FromSeconds(10);

    private static PoolSessionOptions NoHeartbeats => new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };

    private static async Task<PooledRig.RigInstance> StartedAsync(PooledRig rig, params (string Key, string Value)[] config)
    {
        var instance = rig.NewInstance(config);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        return instance;
    }

    private static string GatePath(ProbeFile probe) => Path.Combine(Path.GetDirectoryName(probe.Path)!, "camera.gate");

    [Fact]
    public async Task A_proxy_exists_only_for_a_contract_the_pool_listed()
    {
        await using var rig = await PooledRig.StartAsync();
        var full = await StartedAsync(rig);
        var bare = rig.NewBareInstance();
        await bare.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the bare instance to start");
        var notStarted = rig.NewInstance();

        full.Plugin.TryGetCapability<ICameraMediaSource>().Should().BeOfType<PooledCameraMediaSource>().And.BeSameAs(full.Plugin.TryGetCapability<ICameraMediaSource>());
        full.Plugin.TryGetCapability<ICameraPlaneIngestSource>().Should().BeOfType<PooledPlaneIngestSource>().And.BeSameAs(full.Plugin.TryGetCapability<ICameraPlaneIngestSource>());
        bare.Plugin.TryGetCapability<ICameraMediaSource>().Should().BeNull();
        bare.Plugin.TryGetCapability<ICameraPlaneIngestSource>().Should().BeNull();
        notStarted.Plugin.TryGetCapability<ICameraMediaSource>().Should().BeNull();
        notStarted.Plugin.TryGetCapability<ICameraPlaneIngestSource>().Should().BeNull();
    }

    [Fact]
    public async Task The_origin_the_resolver_gets_resolves_its_paths_as_the_plugin_s_would()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("origin", "full"));
        var source = instance.Plugin.TryGetCapability<ICameraMediaSource>()!;
        var inProcess = new CameraMediaOrigin(
            new Uri("http://user:origin-secret@192.0.2.9:1984/base/"),
            "/snapshot.jpg?src=cam-1",
            "/stream.mp4",
            new Dictionary<string, string> { ["x-token"] = "header-secret", ["accept"] = "image/jpeg" })
        {
            EventSnapshotPathTemplate = "/events/{eventId}/snapshot.jpg",
            EventClipPathTemplate = "/events/{eventId}/clip.mp4",
        };

        var origin = (await source.GetMediaOriginAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the origin"))!;

        origin.BaseUri.Should().Be(inProcess.BaseUri);
        origin.Headers.Should().BeEquivalentTo(inProcess.Headers);
        origin.ResolveSnapshotUri().Should().Be(inProcess.ResolveSnapshotUri());
        origin.ResolveMseUri().Should().Be(inProcess.ResolveMseUri());
        origin.ResolveEventSnapshotUri("evt-1").Should().Be(inProcess.ResolveEventSnapshotUri("evt-1"));
        origin.ResolveEventClipUri("evt-1").Should().Be(inProcess.ResolveEventClipUri("evt-1"));
        rig.Calls.RequestsTo<CameraSourceRequest>(CameraTargets.MediaOrigin).Should().Equal(new CameraSourceRequest(instance.InstanceId, "cam-1"));
    }

    [Fact]
    public async Task A_plugin_without_an_origin_for_the_source_answers_null()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var media = instance.Plugin.TryGetCapability<ICameraMediaSource>()!;
        var ingest = instance.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!;

        var origin = await media.GetMediaOriginAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the origin");
        var plane = await ingest.GetPlaneIngestAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the ingest");

        origin.Should().BeNull();
        plane.Should().BeNull();
    }

    [Fact]
    public async Task An_origin_whose_base_is_not_an_absolute_uri_is_refused()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("origin", "relative"));
        var source = instance.Plugin.TryGetCapability<ICameraMediaSource>()!;

        var read = async () => await source.GetMediaOriginAsync("cam-1", CancellationToken.None);

        var failure = (await read.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the read to fail")).Which;
        failure.Code.Should().Be(PoolCallCodes.MalformedResponse);
        failure.Message.Should().Contain("BaseUri").And.NotContain("not-absolute");
    }

    [Fact]
    public async Task A_pull_ingest_crosses_with_its_credentials_and_a_host_negotiated_one_without()
    {
        await using var rig = await PooledRig.StartAsync();
        var pull = await StartedAsync(rig, ("plane-ingest", "pull"));
        var anonymous = await StartedAsync(rig, ("plane-ingest", "pull-anonymous"));
        var negotiated = await StartedAsync(rig, ("plane-ingest", "host-negotiated"));

        var pulled = (await pull.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!.GetPlaneIngestAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the pull ingest"))!;
        var open = (await anonymous.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!.GetPlaneIngestAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the anonymous ingest"))!;
        var hostNegotiated = (await negotiated.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!.GetPlaneIngestAsync("cam-1", CancellationToken.None).AsTask().GuardedAsync("the host negotiated ingest"))!;

        pulled.Kind.Should().Be(CameraPlaneIngestKind.Pull);
        pulled.Address.Should().Be(new Uri("rtsp://192.0.2.9:554/live"));
        pulled.Username.Should().Be("viewer");
        pulled.Password.Should().Be("fixture-secret");
        open.Address.Should().Be(new Uri("rtsp://192.0.2.9:554/anonymous"));
        open.Username.Should().BeNull();
        open.Password.Should().BeNull();
        hostNegotiated.Should().BeSameAs(CameraPlaneIngest.HostNegotiated);
    }

    [Fact]
    public async Task A_pull_without_an_absolute_address_is_refused_without_the_address_or_a_credential()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("plane-ingest", "pull-relative"));
        var source = instance.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!;

        var read = async () => await source.GetPlaneIngestAsync("cam-1", CancellationToken.None);

        var failure = (await read.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the read to fail")).Which;
        failure.Code.Should().Be(PoolCallCodes.MalformedResponse);
        failure.Message.Should().Contain("Address").And.NotContain("not-absolute");
        var missing = () => PooledCameraReads.ToSdk(new PlaneIngestWire(PlaneIngestKindWire.Pull, null, "viewer", "fixture-secret"));
        var refused = missing.Should().Throw<PooledPluginCallException>().Which;
        refused.Code.Should().Be(PoolCallCodes.MalformedResponse);
        refused.Message.Should().Contain("Address").And.NotContain("fixture-secret").And.NotContain("viewer");
    }

    [Fact]
    public async Task A_read_that_throws_in_the_plugin_throws_the_plugin_failure()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("origin", "throw"), ("plane-ingest", "throw"));
        var media = instance.Plugin.TryGetCapability<ICameraMediaSource>()!;
        var ingest = instance.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!;

        var origin = async () => await media.GetMediaOriginAsync("cam-1", CancellationToken.None);
        var plane = async () => await ingest.GetPlaneIngestAsync("cam-1", CancellationToken.None);

        (await origin.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the origin read to fail")).Which.Code.Should().Be(PluginCallCodes.PluginFailed);
        (await plane.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the ingest read to fail")).Which.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Fact]
    public async Task A_read_that_hangs_ends_after_ten_seconds_as_a_timeout()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("origin", "wait"), ("plane-ingest", "wait"), ("camera-gate", GatePath(probe)), ("probe", probe.Path));
        var media = instance.Plugin.TryGetCapability<ICameraMediaSource>()!;
        var ingest = instance.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!;
        var armed = rig.Time.CreatedCount(TenSeconds);

        var origin = media.GetMediaOriginAsync("cam-1", CancellationToken.None).AsTask();
        await probe.WaitForLineAsync("origin:cam-1").GuardedAsync("the plugin to start the origin read");
        await rig.Time.WaitForTimerAsync(TenSeconds, armed + 1).GuardedAsync("the origin deadline to be armed");
        rig.Time.Advance(TenSeconds - TimeSpan.FromMilliseconds(1));
        origin.IsCompleted.Should().BeFalse("the read must still be waiting for the plugin just before its deadline");
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await origin.Invoking(task => task).Should().ThrowAsync<TimeoutException>().GuardedAsync("the origin read to end at its deadline");
        rig.Calls.OptionsOf(CameraTargets.MediaOrigin).Single().Deadline.Should().Be(TenSeconds);

        armed = rig.Time.CreatedCount(TenSeconds);
        var plane = ingest.GetPlaneIngestAsync("cam-1", CancellationToken.None).AsTask();
        await probe.WaitForLineAsync("plane-ingest:cam-1").GuardedAsync("the plugin to start the ingest read");
        await rig.Time.WaitForTimerAsync(TenSeconds, armed + 1).GuardedAsync("the ingest deadline to be armed");
        rig.Time.Advance(TenSeconds);

        await plane.Invoking(task => task).Should().ThrowAsync<TimeoutException>().GuardedAsync("the ingest read to end at its deadline");
        rig.Calls.OptionsOf(CameraTargets.PlaneIngest).Single().Deadline.Should().Be(TenSeconds);
    }

    [Fact]
    public async Task A_read_cancels_only_with_its_caller_s_token()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("origin", "wait"), ("camera-gate", GatePath(probe)), ("probe", probe.Path));
        var media = instance.Plugin.TryGetCapability<ICameraMediaSource>()!;
        using var cancel = new CancellationTokenSource();

        var origin = media.GetMediaOriginAsync("cam-1", cancel.Token).AsTask();
        await probe.WaitForLineAsync("origin:cam-1").GuardedAsync("the plugin to start the origin read");
        await cancel.CancelAsync();

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => origin).GuardedAsync("the origin read to end with the caller's token");
        failure.Should().BeAssignableTo<OperationCanceledException>().And.NotBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task After_the_pool_is_lost_a_read_fails_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("origin", "full"), ("plane-ingest", "pull"));
        var media = instance.Plugin.TryGetCapability<ICameraMediaSource>()!;
        var ingest = instance.Plugin.TryGetCapability<ICameraPlaneIngestSource>()!;
        await rig.LoseReplica().GuardedAsync("the replica to be lost");
        var before = rig.Calls.Targets.Count;

        var origin = async () => await media.GetMediaOriginAsync("cam-1", CancellationToken.None);
        var plane = async () => await ingest.GetPlaneIngestAsync("cam-1", CancellationToken.None);

        (await origin.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the origin call to fail")).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        (await plane.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the plane call to fail")).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Calls.Targets.Should().HaveCount(before);
    }
}
