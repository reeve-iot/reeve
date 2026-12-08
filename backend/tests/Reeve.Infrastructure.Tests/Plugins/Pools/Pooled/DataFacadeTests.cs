using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Scenes;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginHost.Facade;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class DataFacadeTests
{
    private const string Secret = "s3cret-value";

    private static readonly Guid SceneId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid TargetId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid UserId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid DeviceId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly DateTimeOffset Stamp = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    [Fact]
    public async Task Scenes_are_listed_and_activated_through_the_scene_facade()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "scenes.list,scenes.activate"), ("facade-arg", SceneId.ToString()));
        var service = GrantScenes(instance, out _);
        IReadOnlyCollection<SceneSummary> scenes = [Scene("Evening"), Scene("Morning")];
        service.GetScenesAsync(Arg.Any<CancellationToken>()).Returns(scenes);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Should().HaveCount(2);
        outcomes[0].Failed.Should().BeFalse();
        outcomes[0].Json.Should().Be(JsonSerializer.Serialize(scenes, JsonSerializerOptions.Web));
        outcomes[1].Json.Should().Be("\"activated\"");
        await service.Received(1).ActivateSceneAsync(SceneId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Each_scene_call_enters_the_facade_once()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "scenes.both"), ("facade-arg", SceneId.ToString()));
        var service = GrantScenes(instance, out var access);
        IReadOnlyCollection<SceneSummary> scenes = [Scene("Evening")];
        service.GetScenesAsync(Arg.Any<CancellationToken>()).Returns(scenes);

        await instance.Plugin.StartAsync(CancellationToken.None);

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Json.Should().Be("1");
        access.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ISceneControlAccess.WithSceneServiceAsync)).Should().Be(2);
        await service.Received(1).ActivateSceneAsync(SceneId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Instance_config_is_saved_read_and_deleted_through_the_settings_facade()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "settings.config"), ("facade-arg", TargetId.ToString()));
        var store = GrantSettings(instance);
        IReadOnlyDictionary<string, string> stored = new Dictionary<string, string> { ["host"] = "hub.example", ["password"] = "p4ss" };
        store.GetInstanceConfigAsync(TargetId, Arg.Any<CancellationToken>()).Returns(stored);
        Dictionary<string, string>? savedConfig = null;
        List<string>? savedSensitive = null;
        DateTimeOffset? savedAt = null;
        store.SaveInstanceConfigAsync(
                TargetId,
                Arg.Do<IReadOnlyDictionary<string, string>>(value => savedConfig = value.ToDictionary(pair => pair.Key, pair => pair.Value)),
                Arg.Do<IEnumerable<string>?>(value => savedSensitive = value?.ToList()),
                Arg.Do<DateTimeOffset>(value => savedAt = value),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await instance.Plugin.StartAsync(CancellationToken.None);

        savedConfig.Should().BeEquivalentTo(new Dictionary<string, string> { ["host"] = "hub.example", ["password"] = "p4ss" });
        savedSensitive.Should().Equal("password", "token");
        savedAt.Should().Be(Stamp);
        await store.Received(1).DeleteInstanceConfigAsync(TargetId, Arg.Any<CancellationToken>());
        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be(JsonSerializer.Serialize(stored, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task A_typed_value_saved_in_the_pool_is_stored_as_the_json_the_store_would_write()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "settings.value"));
        var store = GrantSettings(instance);
        var saved = new Dictionary<string, JsonElement>();
        store.SaveValueAsync<JsonElement>(
                "integration",
                Arg.Any<string>(),
                Arg.Any<JsonElement>(),
                Stamp,
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (saved)
                {
                    saved[call.ArgAt<string>(1)] = call.ArgAt<JsonElement>(2).Clone();
                }

                return Task.CompletedTask;
            });
        store.GetValueAsync<JsonElement>("integration", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (saved)
                {
                    return Task.FromResult(saved.GetValueOrDefault(call.ArgAt<string>(1)));
                }
            });

        await instance.Plugin.StartAsync(CancellationToken.None);

        var expected = JsonSerializer.Serialize(new Sample("lamp", 3, Stamp, ["a", "b"]), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        saved.Keys.Should().BeEquivalentTo("reflection", "typed");
        SameJson(saved["reflection"].GetRawText(), expected);
        SameJson(saved["typed"].GetRawText(), expected);
        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        SameJson(outcome.Json, $"{{\"viaReflection\":{expected},\"viaTypeInfo\":{expected}}}");
    }

    [Fact]
    public async Task A_missing_value_is_default_in_the_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "settings.missing"));
        GrantSettings(instance);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be("{\"reflection\":null,\"typed\":null}");
    }

    [Fact]
    public void A_plugin_shaped_value_round_trips_through_to_element_and_from_element()
    {
        var value = new Sample("lamp", 3, Stamp, ["a", "b"]);

        var read = PluginValues.FromElement<Sample>(PluginValues.ToElement(value));

        read.Should().BeEquivalentTo(value);
    }

    [Fact]
    public async Task A_stored_value_the_plugin_type_cannot_bind_fails_without_the_value_in_the_error()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "settings.missing"));
        var store = GrantSettings(instance);
        var stored = JsonDocument.Parse(JsonSerializer.Serialize(Secret)).RootElement.Clone();
        store.GetValueAsync<JsonElement>("integration", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(stored);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be("ArgumentException");
        outcome.Json.Should().NotContain(Secret);
        BackendLogText(rig).Should().NotContain(text => text.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_settings_key_of_another_plugin_throws_permission_denied_with_the_settings_code()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "settings.foreign"), ("facade-arg", "other-plugin"));
        var store = GrantSettings(instance);
        store.GetValueAsync<JsonElement>("other-plugin", "key", Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginPermissionDeniedException(PluginPermissions.Settings));

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Field("type").Should().Be(nameof(PluginPermissionDeniedException));
        outcome.Field("code").Should().Be(PluginPermissions.Settings);
    }

    [Fact]
    public async Task Tokens_of_the_instance_reach_the_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "oauth.tokens"), ("facade-arg", TargetId.ToString()));
        var tokens = new OAuthClientTokenSet("access-token", "refresh-token", Stamp, "read write");
        Grant<IOAuthClientTokenAccess>(instance).GetAsync(TargetId, Arg.Any<CancellationToken>()).Returns(tokens);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be(JsonSerializer.Serialize(tokens, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task Tokens_of_an_instance_the_type_does_not_own_are_null()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "oauth.tokens"), ("facade-arg", TargetId.ToString()));
        Grant<IOAuthClientTokenAccess>(instance).GetAsync(TargetId, Arg.Any<CancellationToken>()).Returns((OAuthClientTokenSet?)null);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeFalse();
        outcome.Json.Should().Be("null");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(90.0)]
    public async Task Cache_set_and_try_set_reach_the_facade_with_key_value_and_ttl(double? ttlSeconds)
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var arg = JsonSerializer.Serialize(new { key = "k", value = "v", ttlSeconds }, JsonSerializerOptions.Web);
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "cache.set,cache.try-set"), ("facade-arg", arg));
        var cache = Grant<IPluginDistributedCache>(instance);
        cache.TrySetAsync("k", "v", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);
        TimeSpan? expected = ttlSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

        await instance.Plugin.StartAsync(CancellationToken.None);

        await cache.Received(1).SetAsync("k", "v", expected, Arg.Any<CancellationToken>());
        await cache.Received(1).TrySetAsync("k", "v", expected, Arg.Any<CancellationToken>());
        var outcomes = FacadeOutcome.Of(probe);
        outcomes.Select(outcome => outcome.Json).Should().Equal("\"set\"", "true");
    }

    [Fact]
    public async Task A_ttl_below_one_millisecond_arrives_as_one_millisecond_and_never_as_zero()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var arg = JsonSerializer.Serialize(new { key = "k", value = "v", ttlSeconds = 0.0005 }, JsonSerializerOptions.Web);
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "cache.set"), ("facade-arg", arg));
        var cache = Grant<IPluginDistributedCache>(instance);

        await instance.Plugin.StartAsync(CancellationToken.None);

        await cache.Received(1).SetAsync("k", "v", TimeSpan.FromMilliseconds(1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_value_saved_as_a_base_type_is_stored_with_the_properties_of_the_declared_type_only()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "settings.declared"));
        var store = GrantSettings(instance);
        JsonElement? saved = null;
        store.SaveValueAsync<JsonElement>("integration", "declared", Arg.Do<JsonElement>(value => saved = value.Clone()), Stamp, Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await instance.Plugin.StartAsync(CancellationToken.None);

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Failed.Should().BeFalse();
        SameJson(saved!.Value.GetRawText(), "{\"name\":\"lamp\"}");
    }

    [Fact]
    public async Task Cache_get_get_delete_and_remove_reach_the_facade_with_the_key()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "cache.get,cache.get-delete,cache.remove"), ("facade-arg", "k"));
        var cache = Grant<IPluginDistributedCache>(instance);
        cache.GetAsync("k", Arg.Any<CancellationToken>()).Returns("read");
        cache.GetDeleteAsync("k", Arg.Any<CancellationToken>()).Returns("deleted-value");

        await instance.Plugin.StartAsync(CancellationToken.None);

        await cache.Received(1).RemoveAsync("k", Arg.Any<CancellationToken>());
        FacadeOutcome.Of(probe).Select(outcome => outcome.Json).Should().Equal("\"read\"", "\"deleted-value\"", "\"removed\"");
        await cache.Received(1).GetAsync("k", Arg.Any<CancellationToken>());
        await cache.Received(1).GetDeleteAsync("k", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Push_devices_are_listed_and_deleted_through_the_facade()
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(
            ("probe", probe.Path),
            ("facade", "push.list,push.delete"),
            ("facade-user", UserId.ToString()),
            ("facade-device", DeviceId.ToString()));
        var push = Grant<IPushDeviceAccess>(instance);
        IReadOnlyList<PushDeviceInfo> devices = [new PushDeviceInfo { Id = DeviceId, Platform = "android", Token = "push-token" }];
        push.GetPushDevicesAsync(UserId, Arg.Any<CancellationToken>()).Returns(devices);

        await instance.Plugin.StartAsync(CancellationToken.None);

        await push.Received(1).DeletePushDeviceAsync(DeviceId, Arg.Any<CancellationToken>());
        FacadeOutcome.Of(probe).Select(outcome => outcome.Json).Should().Equal(JsonSerializer.Serialize(devices, JsonSerializerOptions.Web), "\"deleted\"");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_facade_call_never_carries_the_value_it_was_given(bool unexpected)
    {
        await using var rig = await PooledRig.StartAsync();
        var probe = rig.NewProbe();
        var arg = JsonSerializer.Serialize(new { key = "k", value = Secret, ttlSeconds = (double?)null }, JsonSerializerOptions.Web);
        var instance = rig.NewInstance(("probe", probe.Path), ("facade", "cache.set"), ("facade-arg", arg));
        Exception failure = unexpected ? new IOException("down") : new InvalidOperationException("down");
        Grant<IPluginDistributedCache>(instance)
            .SetAsync("k", Secret, Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(failure);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var outcome = FacadeOutcome.Of(probe).Should().ContainSingle().Which;
        outcome.Failed.Should().BeTrue();
        outcome.Json.Should().NotContain(Secret);
        BackendLogText(rig).Should().HaveCount(unexpected ? 1 : 0);
        BackendLogText(rig).Should().NotContain(text => text.Contains(Secret, StringComparison.Ordinal));
        instance.Logger.Entries.Should().NotContain(entry => entry.Message.Contains(Secret, StringComparison.Ordinal));
    }

    private static void SameJson(string actual, string expected) =>
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).Should().BeTrue($"the JSON {actual} should carry the same value as {expected}");

    private static IReadOnlyList<string> BackendLogText(PooledRig rig) =>
        rig.BackendLog.Logged.Select(entry => entry.Message + entry.Exception).ToList();

    private static T Grant<T>(PooledRig.RigInstance instance)
        where T : class
    {
        var facade = Substitute.For<T>();
        instance.Host.Has<T>().Returns(true);
        instance.Host.TryGet<T>().Returns(facade);
        return facade;
    }

    private static ISceneService GrantScenes(PooledRig.RigInstance instance, out ISceneControlAccess access)
    {
        access = Grant<ISceneControlAccess>(instance);
        var service = Substitute.For<ISceneService>();
        access.WithSceneServiceAsync(Arg.Any<Func<ISceneService, CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<ISceneService, CancellationToken, Task>>()(service, call.Arg<CancellationToken>()));
        access.WithSceneServiceAsync(Arg.Any<Func<ISceneService, CancellationToken, Task<IReadOnlyCollection<SceneSummary>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<ISceneService, CancellationToken, Task<IReadOnlyCollection<SceneSummary>>>>()(service, call.Arg<CancellationToken>()));
        return service;
    }

    private static IIntegrationSettingsStore GrantSettings(PooledRig.RigInstance instance)
    {
        var access = Grant<ISettingsStoreAccess>(instance);
        var store = Substitute.For<IIntegrationSettingsStore>();
        access.WithSettingsStoreAsync(Arg.Any<Func<IIntegrationSettingsStore, CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IIntegrationSettingsStore, CancellationToken, Task>>()(store, call.Arg<CancellationToken>()));
        access.WithSettingsStoreAsync(Arg.Any<Func<IIntegrationSettingsStore, CancellationToken, Task<IReadOnlyDictionary<string, string>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IIntegrationSettingsStore, CancellationToken, Task<IReadOnlyDictionary<string, string>>>>()(store, call.Arg<CancellationToken>()));
        access.WithSettingsStoreAsync(Arg.Any<Func<IIntegrationSettingsStore, CancellationToken, Task<JsonElement>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IIntegrationSettingsStore, CancellationToken, Task<JsonElement>>>()(store, call.Arg<CancellationToken>()));
        return store;
    }

    private static SceneSummary Scene(string name) =>
        PluginFacadeRecordMapper.ToRecord(
            new SceneSummaryResponse(Guid.NewGuid(), name, null, "icon", null, true, 2, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

    private sealed record Sample(string Name, int Count, DateTimeOffset At, IReadOnlyList<string> Tags);
}
