using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed record SpecPull(string Silo, Guid InstanceId, long Generation, string PluginTypeId, string AssemblySha256);

internal sealed class InstanceMoveSilos : IAsyncDisposable
{
    public const string Source = "source";
    public const string Target = "target";
    public const string PluginType = "pool-fixture";
    public const string RestoredDrain = "drain-restore:3:010203";

    private readonly object gate = new();
    private readonly List<SpecPull> pulls = [];
    private readonly List<(string Silo, Guid InstanceId, TaskCompletionSource Signal)> waiting = [];
    private readonly HashSet<string> refusing = [];
    private readonly Dictionary<string, TaskCompletionSource> holds = [];

    private InstanceMoveSilos(ProbeFile probe, SharedGrainStorage storage)
    {
        Probe = probe;
        Storage = storage;
    }

    public ProbeFile Probe { get; }

    public SharedGrainStorage Storage { get; }

    public FlowStepSilo Leaving { get; private set; } = null!;

    public FlowStepSilo Staying { get; private set; } = null!;

    public IReadOnlyList<SpecPull> Pulls
    {
        get
        {
            lock (gate)
            {
                return [.. pulls];
            }
        }
    }

    public static async Task<InstanceMoveSilos> StartAsync(bool unboundedStop = false, (string Staying, string Leaving)? builds = null)
    {
        var silos = new InstanceMoveSilos(new ProbeFile(), new SharedGrainStorage());
        (silos.Staying, silos.Leaving) = await FlowStepSilo.StartPairAsync(
            (rig, _) => silos.ServeSpecs(rig, Source),
            beforeScopeRigStarts: (rig, _) => silos.ServeSpecs(rig, Target),
            storage: silos.Storage,
            unboundedStop: unboundedStop,
            builds: builds);
        return silos;
    }

    public void RefuseSpecsOn(string silo)
    {
        lock (gate)
        {
            refusing.Add(silo);
        }
    }

    public void HoldSpecsOn(string silo)
    {
        lock (gate)
        {
            holds[silo] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void ReleaseSpecsOn(string silo)
    {
        lock (gate)
        {
            if (holds.Remove(silo, out var held))
            {
                held.TrySetResult();
            }
        }
    }

    public Task WhenPulledAsync(string silo, Guid instanceId)
    {
        lock (gate)
        {
            if (pulls.Any(pull => pull.Silo == silo && pull.InstanceId == instanceId))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((silo, instanceId, signal));
            return signal.Task;
        }
    }

    public IPluginInstanceGrain GrainOn(FlowStepSilo silo, Guid instanceId) => silo.Grains.GetGrain<IPluginInstanceGrain>(instanceId);

    public static async Task<T> PlacedAsync<T>(FlowStepSilo silo, Func<Task<T>> call)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, silo.Address);
        try
        {
            return await call();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Staying.DisposeAsync();
        await Leaving.DisposeAsync();
        Probe.Dispose();
    }

    private void ServeSpecs(PoolRig rig, string silo)
    {
        rig.Pair.A.Handle(HostInstanceTargets.Spec, PoolPluginJson.Default.InstanceSpecRequest, PoolPluginJson.Default.InstanceSpecResponse, async (request, _, _) =>
        {
            Record(silo, request);
            if (HoldOf(silo) is { } held)
            {
                await held.Task;
            }

            if (IsRefusing(silo))
            {
                throw new InvalidOperationException("The test refuses this spec.");
            }

            var create = rig.CreateRequest(request.InstanceId, Probe, ("drain", "state"));
            return new InstanceSpecResponse(create with { Grant = rig.Files.Prepared(create.Grant) }, PoolRig.ReplicaId);
        });
        rig.Pair.A.Handle(HostInstanceTargets.Release, PoolPluginJson.Default.InstanceReleaseRequest, PoolProtocolJson.Default.PoolEmpty, (_, _, _) => Task.FromResult(new PoolEmpty()));
    }

    private TaskCompletionSource? HoldOf(string silo)
    {
        lock (gate)
        {
            return holds.GetValueOrDefault(silo);
        }
    }

    private bool IsRefusing(string silo)
    {
        lock (gate)
        {
            return refusing.Contains(silo);
        }
    }

    private void Record(string silo, InstanceSpecRequest request)
    {
        lock (gate)
        {
            pulls.Add(new SpecPull(silo, request.InstanceId, request.Generation, request.PluginTypeId, request.AssemblySha256));
            foreach (var wait in waiting.Where(wait => wait.Silo == silo && wait.InstanceId == request.InstanceId).ToList())
            {
                waiting.Remove(wait);
                wait.Signal.TrySetResult();
            }
        }
    }
}
