using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Adapters;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Adapters;

public sealed class PooledAdapterIngestTests
{
    private const string Discovered = "discovered";
    private const string State = "state";
    private const string DataFrame = "data-frame";

    private static readonly DateTimeOffset Moment = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    public static TheoryData<string> Members => new(Discovered, State, DataFrame);

    private static PoolSessionOptions NoHeartbeats => new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };

    private static async Task<PooledRig.RigInstance> StartedAsync(PooledRig rig, params (string Key, string Value)[] config)
    {
        var instance = rig.NewInstance(config);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        return instance;
    }

    private static string GatePath(ProbeFile probe) => Path.Combine(Path.GetDirectoryName(probe.Path)!, "adapter.gate");

    private static string TargetOf(string member) => member switch
    {
        Discovered => AdapterTargets.Discovered,
        State => AdapterTargets.State,
        _ => AdapterTargets.DataFrame,
    };

    private static string FirstLineOf(string member) => member switch
    {
        Discovered => "ingest:discovered:dev-1|Acme|||||none",
        State => "ingest:state:dev-1||||",
        _ => "ingest:data:vendor.frame|{}",
    };

    private static Task IngestAsync(PooledPlugin plugin, string member, CancellationToken cancellationToken) => member switch
    {
        Discovered => plugin.TryGetCapability<IAdapterTelemetryIngestor>()!.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage("dev-1", "Acme"), cancellationToken),
        State => plugin.TryGetCapability<IAdapterTelemetryIngestor>()!.IngestDeviceStateAsync(new DeviceStateMessage("dev-1", new Dictionary<string, object>()), cancellationToken),
        _ => plugin.TryGetCapability<IAdapterDataFrameIngestor>()!.IngestAdapterDataFrameAsync("vendor.frame", "{}", cancellationToken),
    };

    [Fact]
    public async Task A_proxy_exists_only_for_a_contract_the_pool_listed()
    {
        await using var rig = await PooledRig.StartAsync();
        var full = await StartedAsync(rig);
        var bare = rig.NewBareInstance();
        await bare.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the bare instance to start");
        var notStarted = rig.NewInstance();

        full.Plugin.TryGetCapability<IAdapterTelemetryIngestor>().Should().BeOfType<PooledTelemetryIngestor>().And.BeSameAs(full.Plugin.TryGetCapability<IAdapterTelemetryIngestor>());
        full.Plugin.TryGetCapability<IAdapterDataFrameIngestor>().Should().BeOfType<PooledDataFrameIngestor>().And.BeSameAs(full.Plugin.TryGetCapability<IAdapterDataFrameIngestor>());
        bare.Plugin.TryGetCapability<IAdapterTelemetryIngestor>().Should().BeNull();
        bare.Plugin.TryGetCapability<IAdapterDataFrameIngestor>().Should().BeNull();
        notStarted.Plugin.TryGetCapability<IAdapterTelemetryIngestor>().Should().BeNull();
        notStarted.Plugin.TryGetCapability<IAdapterDataFrameIngestor>().Should().BeNull();
    }

    [Fact]
    public async Task A_state_message_reaches_the_plugin_with_json_element_values()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        var telemetry = new Dictionary<string, object>
        {
            ["number"] = 21.5,
            ["label"] = "warm",
            ["nested"] = new Dictionary<string, object> { ["a"] = 1 },
            ["nothing"] = null!,
        };

        await instance.Plugin.TryGetCapability<IAdapterTelemetryIngestor>()!
            .IngestDeviceStateAsync(new DeviceStateMessage("dev-1", telemetry, 87, Moment, 12), CancellationToken.None).GuardedAsync("the state ingest");

        probe.Lines().Should().Contain("ingest:state:dev-1|87|2026-03-04T05:06:07.0000000+00:00|12|label=JsonElement,nested=JsonElement,nothing=null,number=JsonElement");
        rig.Calls.OptionsOf(AdapterTargets.State).Single().Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Fact]
    public async Task A_discovered_message_reaches_the_plugin_member_by_member()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        var ingestor = instance.Plugin.TryGetCapability<IAdapterTelemetryIngestor>()!;
        var full = new DiscoveredDeviceMessage("dev-2", "Acme", "P-1", "M-2", "Lamp", ["on", "dim"], new Dictionary<string, object> { ["fw"] = "1.2", ["count"] = 3 });

        await ingestor.IngestDiscoveredDeviceAsync(full, CancellationToken.None).GuardedAsync("the full discovery ingest");
        await ingestor.IngestDiscoveredDeviceAsync(new DiscoveredDeviceMessage("dev-3", "Acme"), CancellationToken.None).GuardedAsync("the minimal discovery ingest");

        probe.Lines().Should().Contain("ingest:discovered:dev-2|Acme|P-1|M-2|Lamp|on,dim|count=JsonElement,fw=JsonElement");
        probe.Lines().Should().Contain("ingest:discovered:dev-3|Acme|||||none");
        rig.Calls.OptionsOf(AdapterTargets.Discovered).Should().OnlyContain(options => options.Deadline == PoolDeadlines.Call);
    }

    [Fact]
    public async Task A_data_frame_reaches_the_plugin_with_its_kind_and_exact_payload_text()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        const string payload = """{ "a" :  1,"b":[ ],"c":"é" }""";

        await instance.Plugin.TryGetCapability<IAdapterDataFrameIngestor>()!.IngestAdapterDataFrameAsync("vendor.frame", payload, CancellationToken.None).GuardedAsync("the data frame ingest");

        probe.Lines().Should().Contain($"ingest:data:vendor.frame|{payload}");
        rig.Calls.RequestsTo<AdapterDataFrameRequest>(AdapterTargets.DataFrame).Should().Equal(new AdapterDataFrameRequest(instance.InstanceId, "vendor.frame", payload));
        rig.Calls.OptionsOf(AdapterTargets.DataFrame).Single().Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_plugin_that_throws_in_an_ingest_throws_the_plugin_failure(string member)
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("ingest", "throw"));

        var ingest = () => IngestAsync(instance.Plugin, member, CancellationToken.None);

        var failure = (await ingest.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the ingest to fail")).Which;
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_frame_that_hangs_ends_after_the_call_deadline(string member)
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("ingest", "wait"), ("adapter-gate", GatePath(probe)), ("probe", probe.Path));
        var armed = rig.Time.CreatedCount(PoolDeadlines.Call);

        var ingest = IngestAsync(instance.Plugin, member, CancellationToken.None);
        await probe.WaitForLineAsync(FirstLineOf(member)).GuardedAsync("the plugin to start the ingest");
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Call, armed + 1).GuardedAsync("the ingest deadline to be armed");
        rig.Time.Advance(PoolDeadlines.Call - TimeSpan.FromMilliseconds(1));
        ingest.IsCompleted.Should().BeFalse("the ingest must still be waiting for the plugin just before its deadline");
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await ingest.Invoking(task => task).Should().ThrowAsync<TimeoutException>().GuardedAsync("the ingest to end at its deadline");
        rig.Calls.OptionsOf(TargetOf(member)).Single().Deadline.Should().Be(PoolDeadlines.Call);
    }

    [Fact]
    public async Task A_payload_that_does_not_fit_the_frame_once_escaped_is_refused_as_too_large()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("probe", probe.Path));
        var payload = new string('"', 200_000);
        payload.Length.Should().BeLessThan(PoolFrameCodec.MaxFrameBytes, "the payload alone fits a frame, only its escaped form does not");

        var ingest = async () => await instance.Plugin.TryGetCapability<IAdapterDataFrameIngestor>()!.IngestAdapterDataFrameAsync("vendor.frame", payload, CancellationToken.None);

        var failure = (await ingest.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the ingest to be refused")).Which;
        failure.Code.Should().Be(PoolCallCodes.RequestTooLarge);
        failure.Message.Should().NotContain(new string('"', 100));
        probe.Lines().Should().NotContain(line => line.StartsWith("ingest:", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task After_the_pool_is_lost_an_ingest_fails_without_a_call(string member)
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        await rig.LoseReplica().GuardedAsync("the replica to be lost");
        var before = rig.Calls.Targets.Count;

        var ingest = () => IngestAsync(instance.Plugin, member, CancellationToken.None);

        (await ingest.Should().ThrowAsync<PooledPluginCallException>().GuardedAsync("the ingest to fail")).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Calls.Targets.Should().HaveCount(before);
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task An_ingest_cancels_only_with_its_caller_s_token(string member)
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("ingest", "wait"), ("adapter-gate", GatePath(probe)), ("probe", probe.Path));
        using var cancel = new CancellationTokenSource();

        var ingest = IngestAsync(instance.Plugin, member, cancel.Token);
        await probe.WaitForLineAsync(FirstLineOf(member)).GuardedAsync("the plugin to start the ingest");
        await cancel.CancelAsync();

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => ingest).GuardedAsync("the ingest to end with the caller's token");
        failure.Should().BeAssignableTo<OperationCanceledException>().And.NotBeOfType<TimeoutException>();
    }
}
