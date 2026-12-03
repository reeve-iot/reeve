using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolNullArgumentTests
{
    private static readonly Guid InstanceId = Guid.Parse("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");

    [Fact]
    public async Task A_null_key_or_value_of_the_cache_is_refused_before_any_call()
    {
        var caller = new CountingCaller();
        var cache = new PoolDistributedCache(InstanceId, new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), caller));

        await Refused(() => cache.GetAsync(null!, CancellationToken.None));
        await Refused(() => cache.GetDeleteAsync(null!, CancellationToken.None));
        await Refused(() => cache.SetAsync(null!, "value", null, CancellationToken.None));
        await Refused(() => cache.SetAsync("key", null!, null, CancellationToken.None));
        await Refused(() => cache.TrySetAsync(null!, "value", null, CancellationToken.None));
        await Refused(() => cache.TrySetAsync("key", null!, null, CancellationToken.None));
        await Refused(() => cache.RemoveAsync(null!, CancellationToken.None));

        caller.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_null_key_or_config_of_the_settings_store_is_refused_before_any_call()
    {
        var caller = new CountingCaller();
        var store = new PoolSettingsStore(InstanceId, new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), caller));

        await Refused(() => store.SaveInstanceConfigAsync(Guid.NewGuid(), null!, null, DateTimeOffset.UnixEpoch));
        await Refused(() => store.SaveValueAsync(null!, "setting", 1, DateTimeOffset.UnixEpoch, CancellationToken.None));
        await Refused(() => store.SaveValueAsync("integration", null!, 1, DateTimeOffset.UnixEpoch, CancellationToken.None));
        await Refused(() => store.GetValueAsync<int>(null!, "setting", CancellationToken.None));
        await Refused(() => store.GetValueAsync<int>("integration", null!, CancellationToken.None));

        caller.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_null_argument_of_the_device_facades_is_refused_before_any_call()
    {
        var caller = new CountingCaller();
        var calls = new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), caller);
        var control = new PoolDeviceControlAccess(InstanceId, calls);
        var read = new PoolDeviceReadAccess(TestIdentity.Of(InstanceId), calls, () => null);
        var contribution = new PoolDeviceEventContribution(InstanceId, calls);

        await Refused(() => control.SendCanonicalCommandAsync(Guid.NewGuid(), null!, CancellationToken.None));
        await Refused(() => control.SendCanonicalCommandForUserAsync(Guid.NewGuid(), Guid.NewGuid(), null!, CancellationToken.None));
        await Refused(() => control.SetRawPropertiesAsync(Guid.NewGuid(), (IReadOnlyDictionary<string, JsonElement>)null!, CancellationToken.None));
        await Refused(() => read.GetVisibleDevicesForUserAsync(Guid.NewGuid(), null!, CancellationToken.None));
        await Refused(() => contribution.ContributeEventAsync(Guid.NewGuid(), null!, null, CancellationToken.None));

        caller.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_null_action_of_the_scene_and_settings_facades_is_refused_before_any_call()
    {
        var caller = new CountingCaller();
        var calls = new HostCalls(TestIdentity.Of(InstanceId, Guid.NewGuid()), caller);
        var scenes = new PoolSceneControlAccess(InstanceId, calls);
        var settings = new PoolSettingsStoreAccess(InstanceId, calls);

        await Refused(() => scenes.WithSceneServiceAsync((Func<ISceneService, CancellationToken, Task>)null!, CancellationToken.None));
        await Refused(() => scenes.WithSceneServiceAsync((Func<ISceneService, CancellationToken, Task<int>>)null!, CancellationToken.None));
        await Refused(() => settings.WithSettingsStoreAsync((Func<IIntegrationSettingsStore, CancellationToken, Task>)null!, CancellationToken.None));
        await Refused(() => settings.WithSettingsStoreAsync((Func<IIntegrationSettingsStore, CancellationToken, Task<int>>)null!, CancellationToken.None));

        caller.Calls.Should().Be(0);
    }

    private static async Task Refused(Func<Task> call) => await Assert.ThrowsAsync<ArgumentNullException>(call);

    private sealed class CountingCaller : IPoolCaller
    {
        public int Calls { get; private set; }

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("A refused argument reached the pool caller.");
        }
    }
}
