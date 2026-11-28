namespace Reeve.Application.Generations;

public interface IConfigView<TState> where TState : class
{
    TState? TryGet();
}
