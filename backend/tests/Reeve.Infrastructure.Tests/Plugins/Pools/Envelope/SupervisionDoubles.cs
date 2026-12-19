using System.Collections.Concurrent;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class ScriptedInstanceRuntime : IInstanceRuntime
{
    private readonly object gate = new();
    private readonly List<(string Step, Guid Id)> log = [];
    private readonly List<(string Step, int Count, TaskCompletionSource Signal)> waiting = [];
    private readonly Dictionary<string, TaskCompletionSource> holds = [];
    private readonly Dictionary<string, Exception> failures = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> healthWaiting = [];
    private int healthCalls;

    public byte[]? Captured { get; set; }

    public IReadOnlyList<string> Steps(Guid id)
    {
        lock (gate)
        {
            return [.. log.Where(entry => entry.Id == id).Select(entry => entry.Step)];
        }
    }

    public int Count(string step)
    {
        lock (gate)
        {
            return log.Count(entry => entry.Step == step);
        }
    }

    public Task Reached(string step, int count)
    {
        lock (gate)
        {
            if (log.Count(entry => entry.Step == step) >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((step, count, signal));
            return signal.Task;
        }
    }

    public void Hold(string step)
    {
        lock (gate)
        {
            holds[step] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Let(string step)
    {
        lock (gate)
        {
            holds.Remove(step, out var held);
            held?.TrySetResult();
        }
    }

    public void Fail(string step, Exception exception)
    {
        lock (gate)
        {
            failures[step] = exception;
        }
    }

    public void Heal(string step)
    {
        lock (gate)
        {
            failures.Remove(step);
        }
    }

    public Task<PluginTypeDescriptor?> DescribeAsync(InstanceBuild build, CancellationToken cancellationToken) =>
        Task.FromResult<PluginTypeDescriptor?>(null);

    public Task<InstanceCapabilities> CreateAsync(CreateInstanceRequest spec, CancellationToken cancellationToken) =>
        StepAsync("create", spec.InstanceId, () => new InstanceCapabilities(["input", "drain"], new InstanceFacts(null, null, null, null, null, "1.0.0")));

    public DeviceFeeds? FeedsOf(Guid instanceId) => null;

    public void Feed(Guid instanceId, FeedDelivery delivery)
    {
    }

    public Task<PluginHealthReport> StartAsync(Guid instanceId, CancellationToken cancellationToken) =>
        StepAsync("start", instanceId, () => new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch));

    public Task<byte[]?> CaptureDrainAsync(Guid instanceId, CancellationToken cancellationToken) =>
        StepAsync("capture", instanceId, () => Captured);

    public Task RestoreDrainAsync(Guid instanceId, byte[] state, CancellationToken cancellationToken) =>
        StepAsync($"restore:{Convert.ToHexString(state)}", instanceId, () => 0);

    public Task DisposeAsync(Guid instanceId, CancellationToken cancellationToken) =>
        StepAsync("dispose", instanceId, () => 0);

    public string? HealthMessage { get; set; }

    public int HealthCalls => Volatile.Read(ref healthCalls);

    public Task ReachedHealth(int count)
    {
        lock (gate)
        {
            if (healthCalls >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            healthWaiting.Add((count, signal));
            return signal.Task;
        }
    }

    public Task<PluginHealthReport> HealthAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            healthCalls++;
            foreach (var (count, signal) in healthWaiting.ToList())
            {
                if (healthCalls >= count)
                {
                    healthWaiting.Remove((count, signal));
                    signal.TrySetResult();
                }
            }

            return Task.FromResult(new PluginHealthReport(PluginHealthStatus.Healthy, HealthMessage, DateTimeOffset.UnixEpoch));
        }
    }

    private async Task<T> StepAsync<T>(string step, Guid instanceId, Func<T> result)
    {
        var kind = step.Split(':')[0];
        TaskCompletionSource? hold;
        lock (gate)
        {
            log.Add((step, instanceId));
            foreach (var (waitedStep, count, signal) in waiting.ToList())
            {
                if (log.Count(entry => entry.Step == waitedStep) >= count)
                {
                    waiting.Remove((waitedStep, count, signal));
                    signal.TrySetResult();
                }
            }

            hold = holds.GetValueOrDefault(kind);
        }

        if (hold is not null)
        {
            await hold.Task;
        }

        lock (gate)
        {
            if (failures.TryGetValue(kind, out var failure))
            {
                throw failure;
            }
        }

        return result();
    }
}

internal sealed class ScriptedInstanceSpecs : IInstanceSpecs
{
    public const string Secret = "hunter2-the-secret";

    public string Home { get; set; } = "backend-a";

    private int pulls;
    private int releases;

    public int Pulls => Volatile.Read(ref pulls);

    public int Releases => Volatile.Read(ref releases);

    private TaskCompletionSource? held;
    private readonly TaskCompletionSource pulled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Fault? Refusal { get; set; }

    public void Hold() => held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Let() => held?.TrySetResult();

    public Task WhenPulled => pulled.Task;

    public async Task<InstanceSpecResult> PullAsync(Guid instanceId, InstanceBuild build, long generation, TypeDescription description, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref pulls);
        pulled.TrySetResult();
        if (held is { } gate)
        {
            await gate.Task;
        }

        InstanceSpecResult result = Refusal is { } fault
            ? new InstanceSpecResult.Refused(fault)
            : new InstanceSpecResult.Spec(new CreateInstanceRequest(
                instanceId,
                Guid.NewGuid(),
                new Dictionary<string, string> { ["password"] = Secret },
                new ScopeGrant(build.PluginTypeId, "Plugin.dll", build.AssemblySha256, "replica", [], false, [], 2, [], null, 100, build.FilesDigest)),
                Home);
        return result;
    }

    public Task ReleaseAsync(Guid instanceId, Guid bindingId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref releases);
        return Task.CompletedTask;
    }
}

internal sealed class RecordingGrainStorage(IGrainStorageSerializer serializer, IActivatorProvider activators) : IGrainStorage
{
    private readonly object gate = new();
    private readonly Dictionary<(string State, string Grain), (byte[] Bytes, int Version)> rows = [];
    private readonly List<(Func<IReadOnlyList<(string State, byte[] Bytes)>, bool> Condition, TaskCompletionSource Signal)> waiting = [];

    public IReadOnlyList<byte[]> Stored
    {
        get
        {
            lock (gate)
            {
                return [.. rows.Values.Select(row => row.Bytes)];
            }
        }
    }

    public byte[]? StoredFor(string state)
    {
        lock (gate)
        {
            return rows.FirstOrDefault(row => row.Key.State == state).Value.Bytes;
        }
    }

    public Task WhenWritten(string state, Func<byte[], bool> condition)
    {
        lock (gate)
        {
            if (rows.FirstOrDefault(row => row.Key.State == state).Value.Bytes is { } held && condition(held))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((rowsOf => rowsOf.Any(row => row.State == state && condition(row.Bytes)), signal));
            return signal.Task;
        }
    }

    public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        lock (gate)
        {
            if (rows.TryGetValue((stateName, grainId.ToString()), out var row))
            {
                grainState.State = serializer.Deserialize<T>(BinaryData.FromBytes(row.Bytes));
                grainState.ETag = row.Version.ToString();
                grainState.RecordExists = true;
            }
            else
            {
                grainState.State = activators.GetActivator<T>().Create();
                grainState.RecordExists = false;
            }
        }

        return Task.CompletedTask;
    }

    public Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        lock (gate)
        {
            var key = (stateName, grainId.ToString());
            var version = rows.TryGetValue(key, out var held) ? held.Version + 1 : 1;
            rows[key] = (serializer.Serialize(grainState.State).ToArray(), version);
            grainState.ETag = version.ToString();
            grainState.RecordExists = true;
            Signal();
        }

        return Task.CompletedTask;
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        lock (gate)
        {
            rows.Remove((stateName, grainId.ToString()));
            grainState.RecordExists = false;
            grainState.State = activators.GetActivator<T>().Create();
            Signal();
        }

        return Task.CompletedTask;
    }

    private void Signal()
    {
        var snapshot = rows.Select(row => (row.Key.State, row.Value.Bytes)).ToList();
        foreach (var (condition, signal) in waiting.ToList())
        {
            if (condition(snapshot))
            {
                waiting.Remove((condition, signal));
                signal.TrySetResult();
            }
        }
    }
}

internal static class ScriptedLifecycle
{
    public static PoolLifecycle Idle() => new(new ScriptedInstanceRuntime(), new ScriptedInstanceSpecs(), "build-1");
}
