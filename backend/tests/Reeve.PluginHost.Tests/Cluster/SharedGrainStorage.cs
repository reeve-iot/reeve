using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using Reeve.PluginHost.Lifecycle;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed class SharedGrainStorage : IGrainStorage
{
    private readonly object gate = new();
    private readonly Dictionary<(string State, string Grain), (byte[] Bytes, int Version)> rows = [];
    private IGrainStorageSerializer? serializer;
    private IActivatorProvider? activators;
    private readonly TaskCompletionSource drainArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<Task>? beforeDrainIsKept;

    public Task DrainArrived => drainArrived.Task;

    public IReadOnlyList<(string State, string Grain)> Keys
    {
        get
        {
            lock (gate)
            {
                return [.. rows.Keys];
            }
        }
    }

    public SharedGrainStorage Bind(IServiceProvider services)
    {
        lock (gate)
        {
            serializer ??= services.GetRequiredService<IGrainStorageSerializer>();
            activators ??= services.GetRequiredService<IActivatorProvider>();
        }

        return this;
    }

    public Task ReadStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        lock (gate)
        {
            if (rows.TryGetValue((stateName, grainId.ToString()), out var row))
            {
                grainState.State = serializer!.Deserialize<T>(BinaryData.FromBytes(row.Bytes));
                grainState.ETag = row.Version.ToString();
                grainState.RecordExists = true;
            }
            else
            {
                grainState.State = activators!.GetActivator<T>().Create();
                grainState.RecordExists = false;
            }
        }

        return Task.CompletedTask;
    }

    public void KeepTheNextDrainAfter(Func<Task> condition)
    {
        lock (gate)
        {
            beforeDrainIsKept = condition;
        }
    }

    public async Task WriteStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        if (typeof(T) == typeof(InstanceDrainState))
        {
            Func<Task>? condition;
            lock (gate)
            {
                (condition, beforeDrainIsKept) = (beforeDrainIsKept, null);
            }

            drainArrived.TrySetResult();
            if (condition is not null)
            {
                await condition();
            }
        }

        lock (gate)
        {
            var key = (stateName, grainId.ToString());
            var version = rows.TryGetValue(key, out var held) ? held.Version + 1 : 1;
            rows[key] = (serializer!.Serialize(grainState.State).ToArray(), version);
            grainState.ETag = version.ToString();
            grainState.RecordExists = true;
        }
    }

    public Task ClearStateAsync<T>(string stateName, GrainId grainId, IGrainState<T> grainState)
    {
        lock (gate)
        {
            rows.Remove((stateName, grainId.ToString()));
            grainState.RecordExists = false;
            grainState.State = activators!.GetActivator<T>().Create();
        }

        return Task.CompletedTask;
    }
}
