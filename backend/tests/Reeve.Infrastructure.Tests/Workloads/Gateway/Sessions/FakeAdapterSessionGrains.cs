using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Sessions;

internal sealed class FakeAdapterSessionGrains : IBackendCluster
{
    private readonly Dictionary<Guid, AdapterSessionGrain> grains = [];
    private readonly IBackendReplicas replicas;
    private readonly IGrainFactory factory = Substitute.For<IGrainFactory>();

    public FakeAdapterSessionGrains(IBackendReplicas replicas)
    {
        this.replicas = replicas;
        factory.GetGrain<IAdapterSessionGrain>(Arg.Any<Guid>(), Arg.Any<string?>()).Returns(call => GrainOf(call.Arg<Guid>()));
    }

    public Exception? Unreachable { get; set; }

    public IGrainFactory Grains => Unreachable is { } fault ? throw fault : factory;

    private AdapterSessionGrain GrainOf(Guid workloadId)
    {
        if (!grains.TryGetValue(workloadId, out var grain))
        {
            grains[workloadId] = grain = new AdapterSessionGrain(new StoredAdapterSession().Load(), replicas);
        }

        return grain;
    }
}

internal sealed class StoredAdapterSession
{
    public HeldAdapterSession? Held { get; private set; }

    public int Writes { get; private set; }

    public WriteFault Fault { get; set; }

    public bool Unreadable { get; set; }

    public IPersistentState<AdapterSessionState> Load() => new Loaded(this);

    public enum WriteFault
    {
        None,
        NotStored,
        AnswerLost,
    }

    private sealed class Loaded(StoredAdapterSession store) : IPersistentState<AdapterSessionState>
    {
        public AdapterSessionState State { get; set; } = new() { Held = store.Held };

        public string? Etag => null;

        public bool RecordExists => store.Writes > 0;

        public Task ClearStateAsync() => throw new NotSupportedException();

        public Task ReadStateAsync()
        {
            if (store.Unreadable)
            {
                return Task.FromException(new TimeoutException("The database does not answer."));
            }

            State = new AdapterSessionState { Held = store.Held };
            return Task.CompletedTask;
        }

        public Task WriteStateAsync()
        {
            if (store.Fault != WriteFault.NotStored)
            {
                store.Held = State.Held;
                store.Writes++;
            }

            return store.Fault == WriteFault.None
                ? Task.CompletedTask
                : Task.FromException(new TimeoutException("The database does not answer."));
        }
    }
}
