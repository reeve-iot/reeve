using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public sealed record FixtureSetting(string Name, int Count, DateTimeOffset At, IReadOnlyList<string> Tags);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(FixtureSetting))]
internal sealed partial class FixtureSettingJson : JsonSerializerContext;

public record FixtureBase(string Name);

public sealed record FixtureDerived(string Name, string Extra) : FixtureBase(Name);

public sealed class DataFacadeActions : IFixtureFacadeActions
{
    private const string IntegrationScope = "integration";
    private static readonly DateTimeOffset Stamp = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    public IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; } = new Dictionary<string, FixtureFacadeAction>
    {
        ["scenes.list"] = async context =>
            await Scenes(context).WithSceneServiceAsync((service, token) => service.GetScenesAsync(token), context.Token),
        ["scenes.activate"] = async context =>
        {
            var sceneId = Guid.Parse(context.Arg);
            await Scenes(context).WithSceneServiceAsync((service, token) => service.ActivateSceneAsync(sceneId, token), context.Token);
            return "activated";
        },
        ["scenes.both"] = async context =>
        {
            var sceneId = Guid.Parse(context.Arg);
            return await Scenes(context).WithSceneServiceAsync(
                async (service, token) =>
                {
                    var scenes = await service.GetScenesAsync(token);
                    await service.ActivateSceneAsync(sceneId, token);
                    return scenes.Count;
                },
                context.Token);
        },
        ["settings.config"] = async context =>
        {
            var target = Guid.Parse(context.Arg);
            return await Settings(context).WithSettingsStoreAsync(
                async (store, token) =>
                {
                    await store.SaveInstanceConfigAsync(
                        target,
                        new Dictionary<string, string> { ["host"] = "hub.example", ["password"] = "p4ss" },
                        ["password", "token"],
                        Stamp,
                        token);
                    var read = await store.GetInstanceConfigAsync(target, token);
                    await store.DeleteInstanceConfigAsync(target, token);
                    return read;
                },
                context.Token);
        },
        ["settings.value"] = async context =>
        {
            var value = new FixtureSetting("lamp", 3, Stamp, ["a", "b"]);
            return await Settings(context).WithSettingsStoreAsync(
                async (store, token) =>
                {
                    await store.SaveValueAsync(IntegrationScope, "reflection", value, Stamp, token);
                    var viaReflection = await store.GetValueAsync<FixtureSetting>(IntegrationScope, "reflection", token);
                    await store.SaveValueAsync(IntegrationScope, "typed", value, FixtureSettingJson.Default.FixtureSetting, Stamp, token);
                    var viaTypeInfo = await store.GetValueAsync(IntegrationScope, "typed", FixtureSettingJson.Default.FixtureSetting, token);
                    return new { viaReflection, viaTypeInfo };
                },
                context.Token);
        },
        ["settings.declared"] = async context =>
            await Settings(context).WithSettingsStoreAsync(
                async (store, token) =>
                {
                    FixtureBase value = new FixtureDerived("lamp", "extra");
                    await store.SaveValueAsync(IntegrationScope, "declared", value, Stamp, token);
                    return "saved";
                },
                context.Token),
        ["settings.missing"] = async context =>
            await Settings(context).WithSettingsStoreAsync(
                async (store, token) =>
                {
                    var reflection = await store.GetValueAsync<FixtureSetting>(IntegrationScope, "absent", token);
                    var typed = await store.GetValueAsync(IntegrationScope, "absent", FixtureSettingJson.Default.FixtureSetting, token);
                    return new { reflection, typed };
                },
                context.Token),
        ["settings.foreign"] = async context =>
            await Settings(context).WithSettingsStoreAsync(
                async (store, token) =>
                {
                    return await store.GetValueAsync<FixtureSetting>(context.Arg, "key", token);
                },
                context.Token),
        ["oauth.tokens"] = async context =>
            await context.Host.TryGet<IOAuthClientTokenAccess>()!.GetAsync(Guid.Parse(context.Arg), context.Token),
        ["oauth.register"] = context =>
        {
            var request = context.ArgJson<RefreshRegistration>();
            OAuthRefreshContextRegistry.Register(request.InstanceId, request.Context);
            return Task.FromResult<object?>("registered");
        },
        ["oauth.register-late"] = context =>
        {
            var request = context.ArgJson<RefreshRegistration>();
            var gate = context.Config["facade-gate"];
            context.Background.Start(token =>
            {
                try
                {
                    FixtureGates.WaitForFile(gate, FixtureGates.Bound, token);
                    OAuthRefreshContextRegistry.Register(request.InstanceId, request.Context);
                    context.Probe("late-registered");
                }
                catch (Exception exception)
                {
                    context.Probe("late-failed:" + exception.GetType().Name);
                }
                finally
                {
                    context.Probe("late-done");
                }

                return Task.CompletedTask;
            });
            return Task.FromResult<object?>("scheduled");
        },
        ["oauth.register-and-remove"] = context =>
        {
            var request = context.ArgJson<RefreshRegistration>();
            OAuthRefreshContextRegistry.Register(request.InstanceId, request.Context);
            OAuthRefreshContextRegistry.Remove(request.InstanceId);
            return Task.FromResult<object?>("removed");
        },
        ["cache.get"] = async context => await Cache(context).GetAsync(context.Arg, context.Token),
        ["cache.set"] = async context =>
        {
            var request = context.ArgJson<CacheRequest>();
            await Cache(context).SetAsync(request.Key, request.Value!, request.TtlSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, context.Token);
            return "set";
        },
        ["cache.try-set"] = async context =>
        {
            var request = context.ArgJson<CacheRequest>();
            return await Cache(context).TrySetAsync(request.Key, request.Value!, request.TtlSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null, context.Token);
        },
        ["cache.get-delete"] = async context => await Cache(context).GetDeleteAsync(context.Arg, context.Token),
        ["cache.remove"] = async context =>
        {
            await Cache(context).RemoveAsync(context.Arg, context.Token);
            return "removed";
        },
        ["push.list"] = async context =>
            await context.Host.TryGet<IPushDeviceAccess>()!.GetPushDevicesAsync(context.User, context.Token),
        ["push.delete"] = async context =>
        {
            await context.Host.TryGet<IPushDeviceAccess>()!.DeletePushDeviceAsync(context.Device, context.Token);
            return "deleted";
        },
    };

    private static ISceneControlAccess Scenes(FacadeContext context) => context.Host.TryGet<ISceneControlAccess>()!;

    private static ISettingsStoreAccess Settings(FacadeContext context) => context.Host.TryGet<ISettingsStoreAccess>()!;

    private static IPluginDistributedCache Cache(FacadeContext context) => context.Host.TryGet<IPluginDistributedCache>()!;

    private sealed record RefreshRegistration(Guid InstanceId, OAuthRefreshContext Context);

    private sealed record CacheRequest(string Key, string? Value, double? TtlSeconds);
}
