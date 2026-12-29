using Reeve.Application.Generations;

namespace Reeve.Tests.Shared;

internal sealed class ComputedConfigView<TState>(Func<TState?> read) : IConfigView<TState>
    where TState : class
{
    public event Action? Changed;

    public TState? TryGet() => read();

    public void RaiseChanged() => Changed?.Invoke();
}
