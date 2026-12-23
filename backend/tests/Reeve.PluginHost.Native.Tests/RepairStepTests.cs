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
    private static readonly byte[] State = JsonSerializer.SerializeToUtf8Bytes(
        new StateSnapshotWire(Guid.NewGuid(), "lamp-1", "{}", DateTimeOffset.UnixEpoch, null, null), PoolFeedJson.Default.StateSnapshotWire);

    private const string Gateway = """{"resourceId":"gateway"}""";

    [Fact]
    public async Task What_a_repair_step_acquires_belongs_to_the_instance()
    {
        var scripted = new ScriptedPlugin([NativeOperations.RepairFlowStart.Name, NativeOperations.RepairFlowSubmit.Name, NativeOperations.FeedEvent.Name]);
        var plugin = scripted.Create();
        await using var step = scripted.ServicesOf(forInstance: false);
        var request = new RepairFlowSubmitRequest("reconnect", "flow", Guid.Empty, Side.InstanceId, Guid.Empty, "first", new Dictionary<string, JsonElement>(), new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>());

        var submitting = plugin.AskAsync(NativeOperations.RepairFlowSubmit, request, CancellationToken.None, services: step);
        var asked = await scripted.NextAsync("repair_flow.submit");
        (await HeldAsync(NativeHost.Of(asked.Host), "connection.acquire")).Should().BeTrue();
        await NativeHost.Of(asked.Host).CallAsync("devices.feed.subscribe", """{"feed":"State"}""");
        asked.Answer("""{"kind":"Finish"}""");
        await submitting;

        (await HeldAsync(plugin.Host, "connection.is_owned")).Should().BeTrue();
        scripted.Services.TryGet<PoolStateFeeds>()!.Deliver(new FeedFrame(PoolFeedChannel.State, State, Guid.NewGuid(), 1));
        (await scripted.NextAsync("feed.event")).Answer();
        await plugin.Host.CallAsync("connection.release", Gateway);
        (await HeldAsync(plugin.Host, "connection.is_owned")).Should().BeFalse();
    }

    private static async Task<bool> HeldAsync(NativeHost host, string operation) =>
        JsonElement.Parse(await host.CallAsync(operation, Gateway)).GetProperty("held").GetBoolean();
}
