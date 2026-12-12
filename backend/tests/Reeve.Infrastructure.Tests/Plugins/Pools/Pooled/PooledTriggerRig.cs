using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal static class InertTriggerServices
{
    public static PooledTriggerServices Create()
    {
        var replicas = Substitute.For<IPoolReplicas>();
        var arms = new PooledTriggerArms(
            () => replicas,
            new AutomationTriggerReloader(),
            new FakeHostLifetime(),
            NullLogger<PooledTriggerArms>.Instance);
        return new PooledTriggerServices(Substitute.For<IPooledScopes>(), new PooledBindings(), replicas, new FixedPoolAssignments(), arms, NullLoggerFactory.Instance, new PoolFailures(TestPoolLaunches.Child()), FixedPoolHostRefusals.Never());
    }
}

internal sealed class PooledTriggerRig : IAsyncDisposable
{
    public const string TriggerTypeId = "scope.fixture.trigger";

    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly List<(string? Key, IReadOnlyDictionary<string, object?>? Payload)> fires = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
    private readonly object gate = new();
    private readonly List<ITriggerPlugin> plugins = [];
    private readonly CancellationTokenSource teardown = new();

    private PooledTriggerRig()
    {
    }

    public ScopeRig Scopes { get; private set; } = null!;

    public ConcurrentQueue<(TriggerArmRequest Request, Guid BindingId)> Armed { get; } = new();

    public ConcurrentQueue<Guid> Stopped { get; } = new();

    public Func<TriggerArmRequest, Guid, CancellationToken, Task>? OnArm { get; set; }

    public Func<Guid, CancellationToken, Task>? OnStop { get; set; }

    public Func<string?, IReadOnlyDictionary<string, object?>?, CancellationToken, Task>? OnFire { get; set; }

    public PooledTriggerServices Services => new(Scopes.Scopes, Scopes.Bindings, Scopes.Replicas, Scopes.Assignments, Scopes.Arms, Scopes.Loggers, Scopes.Failures, Scopes.Refusals);

    public PooledPartsOwner Owner { get; private set; } = null!;

    public IReadOnlyList<(string? Key, IReadOnlyDictionary<string, object?>? Payload)> Fires
    {
        get
        {
            lock (gate)
            {
                return [.. fires];
            }
        }
    }

    public static async Task<PooledTriggerRig> StartAsync(ScopeSource scopeSource = ScopeSource.Connecting)
    {
        var rig = new PooledTriggerRig();
        rig.Scopes = await ScopeRig.StartAsync(scopeSource, rig.RegisterTargets);
        rig.Owner = new PooledPartsOwner(ScopeRig.TypeId, rig.Scopes.NewAssembly([1, 2, 3]), "1.0.0", PluginManifestPermissions.Empty, PooledPartsRig.NoParts);
        return rig;
    }

    public PooledTriggerFactory Factory(string? pluginTypeId = null, IPoolReplicas? replicas = null) =>
        new(
            pluginTypeId is null ? Owner : Owner with { PluginTypeId = pluginTypeId },
            PooledTriggerFactoryTests.Descriptor(TriggerTypeId),
            replicas is null ? Services : Services with { Replicas = replicas });

    public static Dictionary<string, string> Config(Guid triggerId) => new()
    {
        ["__triggerId"] = triggerId.ToString(),
        ["Host"] = "broker.local",
        ["Token"] = "decrypted-token",
    };

    public ITriggerPlugin NewPluginOver(Guid triggerId, IPooledScopes scopes)
    {
        var plugin = new PooledTriggerFactory(Owner, PooledTriggerFactoryTests.Descriptor(TriggerTypeId), Services with { Scopes = scopes }).Create(Config(triggerId));
        lock (gate)
        {
            plugins.Add(plugin);
        }

        return plugin;
    }

    public ITriggerPlugin NewPlugin(Guid triggerId, string? pluginTypeId = null, IPoolReplicas? replicas = null)
    {
        var plugin = Factory(pluginTypeId, replicas).Create(Config(triggerId));
        lock (gate)
        {
            plugins.Add(plugin);
        }

        return plugin;
    }

    public TriggerContext NewContext(Guid? ownerId = null) =>
        new(ownerId ?? Guid.NewGuid(), async (key, payload, token) =>
        {
            lock (gate)
            {
                fires.Add((key, payload));
                foreach (var entry in waiting.Where(entry => fires.Count >= entry.Count).ToList())
                {
                    waiting.Remove(entry);
                    entry.Signal.TrySetResult();
                }
            }

            if (OnFire is { } hook)
            {
                await hook(key, payload, token);
            }
        });

    public Task WaitForFiresAsync(int count)
    {
        lock (gate)
        {
            if (fires.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task.WaitAsync(Guard);
        }
    }

    public Task<JsonElement> FireAsync(Guid bindingId, Guid subjectId, string? key, IReadOnlyDictionary<string, JsonElement>? payload) =>
        Scopes.HostCallAsync(
            TriggerHostTargets.Fire,
            new TriggerFireRequest(subjectId, key, payload),
            PoolPluginJson.Default.TriggerFireRequest,
            bindingId);

    public async ValueTask DisposeAsync()
    {
        await teardown.CancelAsync();
        ITriggerPlugin[] held;
        lock (gate)
        {
            held = [.. plugins];
        }

        foreach (var plugin in held)
        {
            await plugin.DisposeAsync().AsTask().WaitAsync(Guard);
        }

        await Scopes.DisposeAsync().AsTask().WaitAsync(Guard);
        teardown.Dispose();
    }

    private void RegisterTargets(PoolSession session)
    {
        var empty = PoolProtocolJson.Default.PoolEmpty;
        session.Handle(TriggerTargets.Arm, PoolPluginJson.Default.TriggerArmRequest, empty, async (request, context, cancellationToken) =>
        {
            var bindingId = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
            Armed.Enqueue((request, bindingId));
            if (OnArm is { } hook)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, teardown.Token);
                await hook(request, bindingId, linked.Token);
            }

            return new PoolEmpty();
        });
        session.Handle(TriggerTargets.Stop, empty, empty, async (_, context, cancellationToken) =>
        {
            var bindingId = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
            Stopped.Enqueue(bindingId);
            if (OnStop is { } hook)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, teardown.Token);
                await hook(bindingId, linked.Token);
            }

            return new PoolEmpty();
        });
    }
}
