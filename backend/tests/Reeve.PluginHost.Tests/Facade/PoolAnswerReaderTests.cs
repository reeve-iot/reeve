using System.Text.Json;
using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolAnswerReaderTests
{
    private static readonly Guid InstanceId = Guid.NewGuid();

    private static JsonElement Misfit()
    {
        using var document = JsonDocument.Parse("\"not what was asked for\"");
        return document.RootElement.Clone();
    }

    private static (HostCalls Calls, ScriptedPoolCaller Caller) Rig()
    {
        var caller = new ScriptedPoolCaller();
        return (new HostCalls(InstanceId, Guid.NewGuid(), caller), caller);
    }

    private static async Task AssertInternalFailure(Func<Task> read)
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(read);

        failure.Should().BeOfType<HostCallFailedException>().Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
    }

    [Fact]
    public async Task A_raw_properties_answer_that_does_not_bind_is_the_internal_failure_not_an_argument_exception()
    {
        var (calls, caller) = Rig();
        caller.Script(HostTargets.DevicesRawProperties, _ => new DeviceCommandAnswer(Misfit()));
        var control = new PoolDeviceControlAccess(InstanceId, calls);

        await AssertInternalFailure(() => control.SetRawPropertiesAsync(Guid.NewGuid(), new Dictionary<string, JsonElement>(), CancellationToken.None));
    }

    [Fact]
    public async Task A_device_list_answer_that_does_not_bind_is_the_internal_failure_not_an_argument_exception()
    {
        var (calls, caller) = Rig();
        caller.Script(HostTargets.DevicesVisible, _ => new DeviceListResponse(Misfit()));
        var read = new PoolDeviceReadAccess(InstanceId, calls, () => null);

        await AssertInternalFailure(() => read.GetVisibleDevicesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_scene_list_answer_that_does_not_bind_is_the_internal_failure_not_an_argument_exception()
    {
        var (calls, caller) = Rig();
        caller.Script(HostTargets.ScenesList, _ => new SceneListResponse(Misfit()));
        var scenes = new PoolSceneService(InstanceId, calls);

        await AssertInternalFailure(() => scenes.GetScenesAsync());
    }

    [Fact]
    public async Task An_adapter_answer_that_does_not_bind_is_the_internal_failure_not_an_argument_exception()
    {
        var (calls, caller) = Rig();
        caller.Script(HostTargets.WorkloadsSendAwait, _ => new WorkloadAwaitResponse(WorkloadCommandAwaitOutcome.Completed, Misfit()));
        var sender = new PoolWorkloadCommandSender(InstanceId, calls);

        await AssertInternalFailure(() => sender.SendAdapterCommandAndAwaitAsync("workload", new AdapterCommand("kind", Guid.NewGuid()), TimeSpan.FromSeconds(1)));
    }
}
