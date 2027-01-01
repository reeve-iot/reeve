using Reeve.Application.Generations;

namespace Reeve.Tests.Shared;

internal sealed class FakeConfigView<TState>(TState? initial = null) : IConfigView<TState>
    where TState : class
{
    private TState? current = initial;

    public event Action? Changed;

    public TState? TryGet() => Volatile.Read(ref current);

    public void Publish(TState? state)
    {
        Volatile.Write(ref current, state);
        Changed?.Invoke();
    }
}
