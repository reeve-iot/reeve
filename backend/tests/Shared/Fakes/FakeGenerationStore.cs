using Reeve.Cluster;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

internal sealed class FakeGenerationStore : IClusterGenerations
{
    private readonly object gate = new();
    private FakeGeneration? current;
    public Action? OnNextCurrentReadOutsideActivation { get; set; }
    public int Activations { get; private set; }

    public IGeneration? Current
    {
        get
        {
            var value = Volatile.Read(ref current);
            Action? hook = null;
            if (!Monitor.IsEntered(gate))
            {
                hook = OnNextCurrentReadOutsideActivation;
                OnNextCurrentReadOutsideActivation = null;
                hook?.Invoke();
            }
            return value;
        }
    }

    public IGeneration? TryPin() => Monitor.IsEntered(gate)
        ? throw new InvalidOperationException("TryPin inside an activation")
        : current;

    public FakeGeneration Publish(params (string Type, object State)[] changes)
    {
        lock (gate)
        {
            var slots = current?.Slots.ToDictionary(pair => pair.Key, pair => pair.Value) ?? new Dictionary<string, Slot>();
            var replaced = new List<Slot>();
            foreach (var (type, state) in changes)
            {
                if (slots.TryGetValue(type, out var previous)) replaced.Add(previous);
                slots[type] = new Slot(state);
            }
            var next = new FakeGeneration(this, slots, (current?.Head ?? 0) + 1);
            Volatile.Write(ref current, next);
            foreach (var slot in replaced) slot.TokenSource.Cancel();
            return next;
        }
    }

    internal bool TryActivate(FakeGeneration generation, string type, Action activate)
    {
        if (Monitor.IsEntered(gate)) throw new InvalidOperationException("TryActivate inside an activation");
        lock (gate)
        {
            if (current is null || !ReferenceEquals(current.Slot(type), generation.Slot(type))) return false;
            activate();
            Activations++;
            return true;
        }
    }

    internal sealed class Slot(object state)
    {
        public object State { get; } = state;
        public CancellationTokenSource TokenSource { get; } = new();
        public CancellationToken Token => TokenSource.Token;
    }
}

internal sealed class FakeGeneration(FakeGenerationStore store, Dictionary<string, FakeGenerationStore.Slot> slots, long head) : IGeneration
{
    internal IReadOnlyDictionary<string, FakeGenerationStore.Slot> Slots => slots;
    internal FakeGenerationStore.Slot Slot(string type) => slots.TryGetValue(type, out var slot) ? slot : throw new KeyNotFoundException(type);
    public long Head => head;
    public Guid? HeadToken => null;
    public object Get(string aggregateType) => Slot(aggregateType).State;
    public CancellationToken Superseded(string aggregateType) => Slot(aggregateType).Token;
    public bool TryActivate(string aggregateType, Action activate) => store.TryActivate(this, aggregateType, activate);
}
