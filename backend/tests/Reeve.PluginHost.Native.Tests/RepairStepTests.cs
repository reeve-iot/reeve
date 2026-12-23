using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Feeds;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginNative;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class RepairStepTests
{
    private const string Gateway = """{"resourceId":"gateway"}""";
    private const string StateFeed = """{"feed":"State"}""";

    private static readonly RepairFlowSubmitRequest Submit = new("reconnect", "flow", Guid.Empty, Side.InstanceId, Guid.Empty, "first", new Dictionary<string, JsonElement>(), new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>());

    [Fact]
    public async Task What_a_repair_step_acquires_belongs_to_the_instance()
    {
        var scripted = new ScriptedPlugin([NativeOperations.RepairFlowStart.Name, NativeOperations.RepairFlowSubmit.Name, NativeOperations.FeedEvent.Name]);
        var plugin = scripted.Create();
        await using var step = scripted.ServicesOf(forInstance: false);

        var submitting = plugin.AskAsync(NativeOperations.RepairFlowSubmit, Submit, CancellationToken.None, services: step);
        var asked = await scripted.NextAsync("repair_flow.submit");
        (await HeldAsync(NativeHost.Of(asked.Host), "connection.acquire")).Should().BeTrue();
        await NativeHost.Of(asked.Host).CallAsync("devices.feed.subscribe", StateFeed);
        asked.Answer("""{"kind":"Finish"}""");
        await submitting;

        (await HeldAsync(plugin.Host, "connection.is_owned")).Should().BeTrue();
        Deliver(scripted, "lamp-1");
        (await scripted.NextAsync("feed.event")).Answer();
        await plugin.Host.CallAsync("connection.release", Gateway);
        (await HeldAsync(plugin.Host, "connection.is_owned")).Should().BeFalse();
    }

    [Fact]
    public async Task A_repair_step_ends_the_feed_of_the_instance()
    {
        var scripted = new ScriptedPlugin([NativeOperations.RepairFlowStart.Name, NativeOperations.RepairFlowSubmit.Name, NativeOperations.FeedEvent.Name]);
        var plugin = scripted.Create();
        await using var step = scripted.ServicesOf(forInstance: false);
        await plugin.Host.CallAsync("devices.feed.subscribe", StateFeed);

        var submitting = plugin.AskAsync(NativeOperations.RepairFlowSubmit, Submit, CancellationToken.None, services: step);
        var asked = await scripted.NextAsync("repair_flow.submit");
        await NativeHost.Of(asked.Host).CallAsync("devices.feed.unsubscribe", StateFeed);
        asked.Answer("""{"kind":"Finish"}""");
        await submitting;

        Deliver(scripted, "unheard");
        await plugin.Host.CallAsync("devices.feed.subscribe", StateFeed);
        Deliver(scripted, "heard");
        var first = await scripted.NextAsync("feed.event");
        first.Answer();
        first.Request.GetProperty("state").GetProperty("sourceId").GetString().Should().Be("heard");
    }

    private static void Deliver(ScriptedPlugin scripted, string source) =>
        scripted.Services.TryGet<PoolStateFeeds>()!.Deliver(new FeedFrame(
            PoolFeedChannel.State,
            JsonSerializer.SerializeToUtf8Bytes(new StateSnapshotWire(Guid.NewGuid(), source, "{}", DateTimeOffset.UnixEpoch, null, null), PoolFeedJson.Default.StateSnapshotWire),
            Guid.NewGuid(),
            1));

    private static async Task<bool> HeldAsync(NativeHost host, string operation) =>
        JsonElement.Parse(await host.CallAsync(operation, Gateway)).GetProperty("held").GetBoolean();
}
