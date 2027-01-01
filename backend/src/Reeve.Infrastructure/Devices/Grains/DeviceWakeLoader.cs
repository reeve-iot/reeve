using System.Diagnostics;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed class DeviceWakeLoader(IDeviceWakeQuery query)
{
    private readonly Lock gate = new();
    private State state = new State.Idle();

    internal int WaitingDevices
    {
        get
        {
            lock (gate)
            {
                return state is State.LoadingWithWaiters waiters ? waiters.Next.Asked.Count : 0;
            }
        }
    }

    public Task<DeviceWake> LoadAsync(Guid deviceId, CancellationToken cancellationToken) =>
        AskAsync(deviceId, DeviceWakeParts.Sources | DeviceWakeParts.WaitingRuns | DeviceWakeParts.Commands, cancellationToken);

    public Task<DeviceWake> LoadSourcesAsync(Guid deviceId, CancellationToken cancellationToken) =>
        AskAsync(deviceId, DeviceWakeParts.Sources, cancellationToken);

    public Task<DeviceWake> LoadCommandsAsync(Guid deviceId, CancellationToken cancellationToken) =>
        AskAsync(deviceId, DeviceWakeParts.Commands, cancellationToken);

    private async Task<DeviceWake> AskAsync(Guid deviceId, DeviceWakeParts parts, CancellationToken cancellationToken)
    {
        var batch = Join(deviceId, parts);
        var wakes = await batch.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return wakes[deviceId];
    }

    private Batch Join(Guid deviceId, DeviceWakeParts parts)
    {
        lock (gate)
        {
            switch (state)
            {
                case State.Idle:
                    var first = new Batch().Ask(deviceId, parts);
                    state = new State.Loading();
                    Start(first);
                    return first;
                case State.Loading:
                    var next = new Batch().Ask(deviceId, parts);
                    state = new State.LoadingWithWaiters(next);
                    return next;
                case State.LoadingWithWaiters waiters:
                    return waiters.Next.Ask(deviceId, parts);
                default:
                    throw new UnreachableException();
            }
        }
    }

    private Batch? Finish()
    {
        lock (gate)
        {
            switch (state)
            {
                case State.Loading:
                    state = new State.Idle();
                    return null;
                case State.LoadingWithWaiters waiters:
                    state = new State.Loading();
                    return waiters.Next;
                default:
                    throw new UnreachableException();
            }
        }
    }

    private void Start(Batch first)
    {
        using var flow = ExecutionContext.SuppressFlow();
        _ = Task.Run(() => RunAsync(first));
    }

    private async Task RunAsync(Batch first)
    {
        for (Batch? batch = first; batch is not null;)
        {
            var running = batch;
            var load = QueryAsync(running);
            await ((Task)load).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            batch = Finish();
            running.Completion.SetFromTask(load);
            _ = running.Completion.Task.Exception;
        }
    }

    private async Task<IReadOnlyDictionary<Guid, DeviceWake>> QueryAsync(Batch batch) =>
        await query.LoadAsync(batch.Asked).ConfigureAwait(false);

    private sealed class Batch
    {
        private readonly Dictionary<Guid, DeviceWakeParts> asked = [];

        public IReadOnlyDictionary<Guid, DeviceWakeParts> Asked => asked;

        public TaskCompletionSource<IReadOnlyDictionary<Guid, DeviceWake>> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Batch Ask(Guid deviceId, DeviceWakeParts parts)
        {
            asked[deviceId] = asked.GetValueOrDefault(deviceId) | parts;
            return this;
        }
    }

    private abstract record State
    {
        private State()
        {
        }

        public sealed record Idle : State;

        public sealed record Loading : State;

        public sealed record LoadingWithWaiters(Batch Next) : State;
    }
}
